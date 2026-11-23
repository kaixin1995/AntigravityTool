using Core.Accounts.Models;
using Xunit;

namespace Core.Accounts.Tests;

public class SubscriptionTierTests
{
    [Theory]
    [InlineData("free-tier", "FREE")]
    [InlineData("g1-pro-tier", "PRO")]
    [InlineData("g1-ultra-tier", "ULTRA")]
    [InlineData("standard-tier", "ENTERPRISE")]
    [InlineData("GCP_ENTERPRISE_TIER", "ENTERPRISE")]
    [InlineData("helium", "ULTRA")]
    [InlineData("Antigravity Starter Quota", "FREE")]
    [InlineData("Google AI Pro", "PRO")]
    [InlineData("", "")]
    public void Normalize_MapsUpstreamTiers(string input, string expected)
    {
        Assert.Equal(expected, SubscriptionTier.Normalize(input));
    }

    [Fact]
    public void Resolve_UnknownTier_FallsBackToFree()
    {
        // 严禁用模型列表反推 tier（AM 血泪教训）
        Assert.Equal("FREE", SubscriptionTier.Resolve("weird-unknown-tier"));
        Assert.Equal("FREE", SubscriptionTier.Resolve(null));
        Assert.Equal("ULTRA", SubscriptionTier.Resolve("g1-ultra-tier"));
    }

    [Fact]
    public void PriorityOf_OrdersUltraFirst()
    {
        Assert.True(SubscriptionTier.PriorityOf("ULTRA") < SubscriptionTier.PriorityOf("PRO"));
        Assert.True(SubscriptionTier.PriorityOf("PRO") < SubscriptionTier.PriorityOf("FREE"));
    }
}

public class AccountLockTests
{
    private static Account NewAccount() => new()
    {
        Id = Guid.NewGuid().ToString(),
        Email = "t@test.com",
        Token = new TokenData { RefreshToken = "1//abc" },
    };

    [Fact]
    public void BannedDetection_ByDisabledReasonPrefix()
    {
        var a = NewAccount();
        a.Disabled = true;
        a.DisabledReason = "banned: TOS_VIOLATION";
        Assert.True(a.IsBanned);
        Assert.Equal(AccountLockKind.Banned, a.LockKind);
        Assert.True(a.HasSystemLock);
    }

    [Fact]
    public void OauthInvalidDetection()
    {
        var a = NewAccount();
        a.Disabled = true;
        a.DisabledReason = "invalid_grant: refresh_token 已失效";
        Assert.True(a.IsOauthInvalid);
        Assert.False(a.IsBanned);
    }

    [Fact]
    public void ValidationBlock_Expires()
    {
        var a = NewAccount();
        a.ValidationBlockedUntil = Account.NowSec() - 1; // 已过期
        Assert.False(a.IsValidationBlocked);
        a.ValidationBlockedUntil = Account.NowSec() + 600;
        Assert.True(a.IsValidationBlocked);
        Assert.Equal(AccountLockKind.Validation, a.LockKind);
    }

    [Fact]
    public void ForbiddenModel_Match()
    {
        var a = NewAccount();
        a.ForbiddenModels.Add("gemini-3-pro");
        Assert.True(a.IsModelForbidden("gemini-3-pro-high"));
        Assert.False(a.IsModelForbidden("claude-sonnet-4-6"));
    }
}

public class AccountStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "agm-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Upsert_ThenReload_PreservesFields()
    {
        var store = new Core.Accounts.Storage.AccountStore(_dir);
        var account = store.Upsert("User@Gmail.com", "Tester", new TokenData
        {
            AccessToken = "at",
            RefreshToken = "1//xyz",
            ExpiryTimestamp = Account.NowSec() + 3600,
            Email = "User@Gmail.com",
        });
        account.SubscriptionTier = "ULTRA";
        account.QuotaGroups.Add(new QuotaGroup
        {
            DisplayName = "Gemini Models",
            Buckets = { new QuotaBucket { BucketId = "g-weekly", Window = "weekly", RemainingFraction = 0.76 } },
        });
        store.Save(account);

        var store2 = new Core.Accounts.Storage.AccountStore(_dir);
        var all = store2.ListAll();
        Assert.Single(all);
        Assert.Equal("User@Gmail.com", all[0].Email);
        Assert.Equal("ULTRA", all[0].SubscriptionTier);
        Assert.Equal(0.76, all[0].QuotaGroups[0].Buckets[0].RemainingFraction);
        Assert.Equal("1//xyz", all[0].Token.RefreshToken);
    }

    [Fact]
    public void Upsert_SameEmailDifferentCase_ReusesId()
    {
        var store = new Core.Accounts.Storage.AccountStore(_dir);
        var a1 = store.Upsert("a@gmail.com", null, new TokenData { RefreshToken = "1//a", Email = "a@gmail.com" });
        var a2 = store.Upsert("A@GMAIL.COM", null, new TokenData { RefreshToken = "1//b", Email = "A@GMAIL.COM" });
        Assert.Equal(a1.Id, a2.Id);
        Assert.Equal("1//b", a2.Token.RefreshToken);
    }

    [Fact]
    public void Upsert_InvalidGrantDisabled_RevivesOnNewCredential()
    {
        var store = new Core.Accounts.Storage.AccountStore(_dir);
        var a = store.Upsert("dead@gmail.com", null, new TokenData { RefreshToken = "1//old", Email = "dead@gmail.com" });
        a.Disabled = true;
        a.DisabledReason = "invalid_grant: x";
        store.Save(a);

        var revived = store.Upsert("dead@gmail.com", null, new TokenData { RefreshToken = "1//new", Email = "dead@gmail.com" });
        Assert.False(revived.Disabled);
    }

    [Fact]
    public void Delete_RemovesEntityAndIndex()
    {
        var store = new Core.Accounts.Storage.AccountStore(_dir);
        var a = store.Upsert("del@gmail.com", null, new TokenData { RefreshToken = "1//d", Email = "del@gmail.com" });
        Assert.True(store.Delete(a.Id));
        Assert.Empty(store.ListAll());
        Assert.Null(store.GetById(a.Id));
    }

    [Fact]
    public void SetCurrentAccount_PreservedAcrossListAllAndSave_AndChangedDoesNotDeadlock()
    {
        var store = new Core.Accounts.Storage.AccountStore(_dir);
        int callbackCount = 0;
        store.Changed += () =>
        {
            // 若在锁内触发 Changed 会在此处死锁
            _ = store.ListAll();
            callbackCount++;
        };

        var a = store.Upsert("keep@gmail.com", null, new TokenData { RefreshToken = "1//k", Email = "keep@gmail.com" });
        store.SetCurrentAccount(classic: null, ide: a.Id, agy: a.Id);

        _ = store.ListAll();
        a.CustomLabel = "主力";
        store.Save(a);

        var idx = store.LoadIndex();
        Assert.Equal(a.Id, idx.CurrentIdeAccountId);
        Assert.Equal(a.Id, idx.CurrentAgyAccountId);
        Assert.True(callbackCount >= 2);
    }
}

public class QuotaAndSwitchingRegressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "agm-reg", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void ResolveModelQuotaPercentage_OmittedZeroWithResetTime_ReturnsZeroNot100()
    {
        var exhausted = new Core.Accounts.Quota.OfficialQuotaInfo { RemainingFraction = null, ResetTime = "2026-11-23T12:00:00Z" };
        Assert.Equal(0, Core.Accounts.Quota.QuotaRefresher.ResolveModelQuotaPercentage(exhausted));

        var unknown = new Core.Accounts.Quota.OfficialQuotaInfo { RemainingFraction = null, ResetTime = "" };
        Assert.Null(Core.Accounts.Quota.QuotaRefresher.ResolveModelQuotaPercentage(unknown));

        var partial = new Core.Accounts.Quota.OfficialQuotaInfo { RemainingFraction = 0.42, ResetTime = "2026-11-23T12:00:00Z" };
        Assert.Equal(42, Core.Accounts.Quota.QuotaRefresher.ResolveModelQuotaPercentage(partial));
    }

    [Fact]
    public void ApplyModels_MergesGroupsAndIsolates3P()
    {
        var account = new Account
        {
            Email = "u@test.com",
            QuotaGroups = new List<QuotaGroup>
            {
                new() { DisplayName = "Gemini Models", Buckets = { new QuotaBucket { Window = "weekly", RemainingFraction = 0.30 } } },
                new() { DisplayName = "Claude 3P", Buckets = { new QuotaBucket { Window = "weekly", RemainingFraction = 0.80 } } },
            },
        };
        var resp = new Core.Accounts.Quota.QuotaApiResponse
        {
            Models = new Dictionary<string, Core.Accounts.Quota.OfficialModelInfo>
            {
                ["gemini-3-pro"] = new() { Model = "gemini-3-pro", QuotaInfo = new() { RemainingFraction = 0.90 } },
            },
        };

        Core.Accounts.Quota.QuotaRefresher.ApplyModels(account, resp);

        // Gemini 取 model(90%) 与 group(30%) 的较严格值 30%
        Assert.Single(account.Models);
        Assert.Equal(30, account.Models[0].Percentage);
        // 无 Claude/GPT 模型时，3P 分组被剔除
        Assert.Single(account.QuotaGroups);
        Assert.Equal("Gemini Models", account.QuotaGroups[0].DisplayName);
    }

    [Fact]
    public void DeviceFingerprint_FlatStorageJson_ReadAndWriteBothFormats()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "storage.json");
        File.WriteAllText(path, """
        {
          "telemetry.machineId": "m1",
          "telemetry.macMachineId": "mac1",
          "telemetry.devDeviceId": "dev1",
          "telemetry.sqmId": "{SQM1}"
        }
        """);

        var captured = Core.Accounts.Switching.DeviceFingerprintService.ReadFrom(path);
        Assert.NotNull(captured);
        Assert.Equal("m1", captured!.MachineId);
        Assert.Equal("dev1", captured.DevDeviceId);

        var next = Core.Accounts.Switching.DeviceFingerprintService.Generate();
        Assert.True(Core.Accounts.Switching.DeviceFingerprintService.WriteTo(path, next));

        var json = File.ReadAllText(path);
        Assert.Contains("\"telemetry.machineId\"", json);
        Assert.Contains("\"storage.serviceMachineId\"", json);
        var reread = Core.Accounts.Switching.DeviceFingerprintService.ReadFrom(path);
        Assert.Equal(next.DevDeviceId, reread?.DevDeviceId);
    }

    [Fact]
    public void ProcessKiller_ExcludesManagerItself()
    {
        Assert.True(Core.Accounts.Switching.ProcessKiller.IsManagerProcess("AntigravityManager"));
        Assert.True(Core.Accounts.Switching.ProcessKiller.IsManagerProcess("antigravity-tools"));
        Assert.False(Core.Accounts.Switching.ProcessKiller.IsManagerProcess("Antigravity"));
        Assert.False(Core.Accounts.Switching.ProcessKiller.IsManagerProcess("Antigravity IDE"));
        Assert.True(Core.Accounts.Switching.ProcessKiller.IsIdeProcess("Antigravity IDE"));
    }

    [Fact]
    public void VscDbInjector_PersonalEmail_ConsistentGcpFlagAndNoFileLock()
    {
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "state.vscdb");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = new Microsoft.Data.Sqlite.SqliteCommand(
                "CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value TEXT)", conn);
            cmd.ExecuteNonQuery();
        }

        var injector = new Core.Accounts.Switching.VscDbInjector();
        injector.InjectToken(dbPath, new TokenData
        {
            AccessToken = "at-1",
            RefreshToken = "1//rt-1",
            ExpiryTimestamp = Account.NowSec() + 3600,
            Email = "user@gmail.com",
            OauthClientKey = "antigravity_gcp",
            IsGcpTos = true,
        }, projectId: "proj-123");

        // 个人 gmail 邮箱即使使用 gcp client，onboarding 标志与 Protobuf 也一致纠正为 false
        Assert.Equal("false", Core.Accounts.Switching.VscDbInjector.ReadKey(dbPath, "agy.onboarding.lastLoginIsGcpTos"));
        Assert.Equal("user@gmail.com", Core.Accounts.Switching.VscDbInjector.ReadKey(dbPath, "agy.onboarding.lastLoginUsername"));
        Assert.NotNull(Core.Accounts.Switching.VscDbInjector.ReadKey(dbPath, "antigravityUnifiedStateSync.enterprisePreferences"));

        // Pooling=False 保证可立即删除文件，无句柄残留
        File.Delete(dbPath);
        Assert.False(File.Exists(dbPath));
    }
}
