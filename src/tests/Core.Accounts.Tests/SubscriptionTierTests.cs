using Core.Accounts.Models;
using Xunit;

namespace Core.Accounts.Tests;

public class SubscriptionTierTests
{
    [Theory]
    [InlineData("free-tier", false, "FREE")]
    [InlineData("g1-pro-tier", false, "PRO")]
    [InlineData("g1-ultra-tier", false, "ULTRA")]
    [InlineData("standard-tier", false, "FREE")]
    [InlineData("standard-tier", true, "ENTERPRISE")]
    [InlineData("GCP_ENTERPRISE_TIER", false, "ENTERPRISE")]
    [InlineData("helium", false, "ULTRA")]
    [InlineData("Antigravity Starter Quota", false, "FREE")]
    [InlineData("Google AI Pro", false, "PRO")]
    [InlineData("", false, "")]
    public void Normalize_MapsUpstreamTiers(string input, bool isGcpEnterprise, string expected)
    {
        Assert.Equal(expected, SubscriptionTier.Normalize(input, isGcpEnterprise));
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

    [Fact]
    public void SaveEntityOnly_And_ExportBackupJson_WorkCleanly()
    {
        var store = new Core.Accounts.Storage.AccountStore(_dir);
        var a1 = store.Upsert("one@gmail.com", "One", new TokenData { RefreshToken = "1//token_one", Email = "one@gmail.com" });
        var a2 = store.Upsert("two@gmail.com", "Two", new TokenData { RefreshToken = "1//token_two", Email = "two@gmail.com" });

        int changedCalls = 0;
        store.Changed += () => changedCalls++;

        a1.CustomLabel = "主力 Ultra";
        a1.Priority = 10;
        a1.SubscriptionTier = "ULTRA";
        store.SaveEntityOnly(a1);
        store.SaveEntityOnly(a2);
        Assert.Equal(0, changedCalls);

        store.CommitIndexAndNotify();
        Assert.Equal(1, changedCalls);

        var backupJson = store.ExportBackupJson();
        Assert.Contains("1//token_one", backupJson);
        Assert.Contains("1//token_two", backupJson);
        Assert.Contains("主力 Ultra", backupJson);

        // 删除后索引中 CurrentIdeAccountId 同步清理
        store.SetCurrentAccount(null, a1.Id, null);
        Assert.True(store.Delete(a1.Id));
        var idx = store.LoadIndex();
        Assert.Null(idx.CurrentIdeAccountId);
        Assert.Single(idx.Accounts);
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
        Assert.True(Core.Accounts.Switching.ProcessKiller.IsLanguageServerOrAgySubprocess("language_server_windows_x64"));
        Assert.True(Core.Accounts.Switching.ProcessKiller.IsLanguageServerOrAgySubprocess("agy"));
        Assert.False(Core.Accounts.Switching.ProcessKiller.IsLanguageServerOrAgySubprocess("Antigravity"));
    }

    [Fact]
    public void ProcessKiller_FindTargetLanguageServerSubprocesses_IsolatesIdeClassicAndStandaloneCli()
    {
        var snap = new List<Core.Accounts.Switching.ProcessKiller.ProcessNode>
        {
            new(100, 1, "AntigravityManager", @"D:\Tools\AntigravityManager.exe"),
            // IDE 主进程 -> 中间 helper -> language_server + agy 子进程
            new(200, 1, "Antigravity IDE", @"C:\Apps\Antigravity IDE\Antigravity IDE.exe"),
            new(201, 200, "Antigravity IDE", @"C:\Apps\Antigravity IDE\Antigravity IDE.exe"), // renderer
            new(202, 200, "language_server_windows_x64", @"C:\Apps\Antigravity IDE\resources\language_server_windows_x64.exe"),
            new(203, 201, "agy", @"C:\Apps\Antigravity IDE\resources\agy.exe"),
            // 经典款主进程 -> 经典款 language_server
            new(300, 1, "Antigravity", @"C:\Apps\Antigravity\Antigravity.exe"),
            new(301, 300, "language_server", @"C:\Apps\Antigravity\language_server.exe"),
            // 终端独立启动的 agy CLI（父进程为 pwsh）
            new(400, 1, "pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe"),
            new(401, 400, "agy", @"C:\Users\me\.local\bin\agy.exe"),
        };

        var ideChildren = Core.Accounts.Switching.ProcessKiller.FindTargetLanguageServerSubprocesses(snap, ideTarget: true, selfPid: 100);
        Assert.Equal(new[] { 202, 203 }, ideChildren.OrderBy(x => x).ToArray());

        var classicChildren = Core.Accounts.Switching.ProcessKiller.FindTargetLanguageServerSubprocesses(snap, ideTarget: false, selfPid: 100);
        Assert.Equal(new[] { 301 }, classicChildren.ToArray());

        // 绝不命中终端独立 agy(401) 与自身 Manager(100)
        Assert.DoesNotContain(401, ideChildren);
        Assert.DoesNotContain(401, classicChildren);
        var ideRoots = Core.Accounts.Switching.ProcessKiller.FindTargetClientPids(snap, ideTarget: true, selfPid: 100);
        Assert.DoesNotContain(100, ideRoots);
        Assert.DoesNotContain(300, ideRoots);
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

public class OutboundProxyTests
{
    [Fact]
    public void OutboundProxyOptions_FromConfig_SupportsSystemUpstreamDirectAndIpv6()
    {
        var cfg = new Core.Common.Config.ProxySectionConfig();
        cfg.Upstream.Host = "::1";
        cfg.Upstream.Port = 10808;

        // 默认 system（不强制走代理）
        var sys = Core.Accounts.GoogleApi.OutboundProxyOptions.FromConfig(cfg);
        Assert.Equal(Core.Accounts.GoogleApi.OutboundProxyMode.System, sys.Mode);

        // 切换 upstream（兼容 IPv6）
        cfg.SetSelfProxyMode(Core.Common.Config.SelfProxyModes.Upstream);
        var up = Core.Accounts.GoogleApi.OutboundProxyOptions.FromConfig(cfg);
        Assert.Equal(Core.Accounts.GoogleApi.OutboundProxyMode.Upstream, up.Mode);
        Assert.True(up.TryBuildProxyUri(out var uri));
        Assert.Equal("socks5://[::1]:10808/", uri!.AbsoluteUri);

        // 切换 direct
        cfg.SetSelfProxyMode(Core.Common.Config.SelfProxyModes.Direct);
        var direct = Core.Accounts.GoogleApi.OutboundProxyOptions.FromConfig(cfg);
        Assert.Equal(Core.Accounts.GoogleApi.OutboundProxyMode.Direct, direct.Mode);
        Assert.Equal("强制直连", direct.DescribeEffectiveRoute().BadgeText);
    }

    [Theory]
    [InlineData("127.0.0.1:7890", "https", "http://127.0.0.1:7890/")]
    [InlineData("http=127.0.0.1:7890;https=127.0.0.1:7891", "https", "http://127.0.0.1:7891/")]
    [InlineData("http=127.0.0.1:7890;https=127.0.0.1:7891", "http", "http://127.0.0.1:7890/")]
    [InlineData("socks=127.0.0.1:1080", "https", "socks5://127.0.0.1:1080/")]
    [InlineData("socks5h://127.0.0.1:10808", "https", "socks5://127.0.0.1:10808/")]
    public void SystemProxyResolver_ParsesWindowsProxyStrings(string raw, string scheme, string expected)
    {
        var uri = Core.Accounts.GoogleApi.SystemProxyResolver.ParseWindowsProxyServer(raw, scheme);
        Assert.NotNull(uri);
        Assert.Equal(expected, uri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("localhost", "<local>", true)]
    [InlineData("oauth2.googleapis.com", "<local>;*.local", false)]
    [InlineData("oauth2.googleapis.com", "*.googleapis.com", true)]
    [InlineData("oauth2.googleapis.com", "*", true)]
    public void SystemProxyResolver_EvaluatesBypassRules(string host, string bypass, bool expected)
    {
        Assert.Equal(expected, Core.Accounts.GoogleApi.SystemProxyResolver.IsHostBypassed(host, bypass));
    }

    [Fact]
    public async Task GoogleApiClientFactory_UpstreamSocks5_UsesAuthAndRemoteDomainDns()
    {
        // 本地回环模拟 SOCKS5 服务器：验证 .NET 8 HttpClient 真实走账密握手与远端域名解析（ATYP=0x03，防 DNS 污染）
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        byte capturedAtyp = 0;
        string capturedDomain = "";
        string capturedUser = "";
        string capturedPass = "";

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            // 1. Greeting
            var hdr = new byte[2];
            await stream.ReadExactlyAsync(hdr);
            var methods = new byte[hdr[1]];
            await stream.ReadExactlyAsync(methods);
            // 选择用户名/密码认证 0x02
            await stream.WriteAsync(new byte[] { 0x05, 0x02 });

            // 2. Username/Password Auth
            var authHdr = new byte[2];
            await stream.ReadExactlyAsync(authHdr);
            var uBytes = new byte[authHdr[1]];
            await stream.ReadExactlyAsync(uBytes);
            capturedUser = System.Text.Encoding.UTF8.GetString(uBytes);

            var pLen = new byte[1];
            await stream.ReadExactlyAsync(pLen);
            var pBytes = new byte[pLen[0]];
            await stream.ReadExactlyAsync(pBytes);
            capturedPass = System.Text.Encoding.UTF8.GetString(pBytes);
            await stream.WriteAsync(new byte[] { 0x01, 0x00 }); // auth OK

            // 3. CONNECT Request
            var reqHdr = new byte[4];
            await stream.ReadExactlyAsync(reqHdr);
            capturedAtyp = reqHdr[3];
            if (capturedAtyp == 0x03)
            {
                var dLen = new byte[1];
                await stream.ReadExactlyAsync(dLen);
                var dBytes = new byte[dLen[0]];
                await stream.ReadExactlyAsync(dBytes);
                capturedDomain = System.Text.Encoding.UTF8.GetString(dBytes);
                var portBytes = new byte[2];
                await stream.ReadExactlyAsync(portBytes);
            }
            // Reply succeeded
            await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 80 });

            // 4. Read HTTP request & write simple HTTP 200 response
            var buf = new byte[2048];
            _ = await stream.ReadAsync(buf);
            var httpResp = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(httpResp));
            await stream.FlushAsync();
        });

        try
        {
            var opts = new Core.Accounts.GoogleApi.OutboundProxyOptions(
                Core.Accounts.GoogleApi.OutboundProxyMode.Upstream,
                "127.0.0.1", port, "user1", "pass2", "socks5");
            var http = Core.Accounts.GoogleApi.GoogleApiClientFactory.GetClient(opts);
            var body = await http.GetStringAsync("http://mock-google.invalid/ping");

            await serverTask;
            Assert.Equal("pong", body);
            Assert.Equal("user1", capturedUser);
            Assert.Equal("pass2", capturedPass);
            Assert.Equal((byte)0x03, capturedAtyp); // 确认走远端域名解析，不在本地触发 DNS 污染
            Assert.Equal("mock-google.invalid", capturedDomain);
        }
        finally
        {
            listener.Stop();
            Core.Accounts.GoogleApi.GoogleApiClientFactory.Shutdown();
        }
    }

    [Fact]
    public void AccountImportParser_PreservesEmailAndMetadataAcrossJsonFormats()
    {
        // 格式 1：数组 [{ email, refresh_token }]（与外部导出完全一致）
        var arrJson = """
        [
          { "email": "alice@gmail.com", "refresh_token": "1//06token_alice_123" },
          { "email": "bob@gmail.com", "refresh_token": "1//06token_bob_456" }
        ]
        """;
        var arrEntries = Core.Accounts.OAuth.AccountImportParser.ExtractEntries(arrJson);
        Assert.Equal(2, arrEntries.Count);
        Assert.Equal("alice@gmail.com", arrEntries[0].Email);
        Assert.Equal("1//06token_alice_123", arrEntries[0].RefreshToken);
        Assert.Equal("bob@gmail.com", arrEntries[1].Email);

        // 格式 2：本软件备份 { accounts: [...] }（含 customLabel / priority / oauthClientKey）
        var backupJson = """
        {
          "count": 1,
          "accounts": [
            {
              "email": "pro@corp.com",
              "name": "Pro User",
              "customLabel": "主力号",
              "priority": 12,
              "oauthClientKey": "antigravity_gcp",
              "refreshToken": "1//09token_corp_789"
            }
          ]
        }
        """;
        var backupEntries = Core.Accounts.OAuth.AccountImportParser.ExtractEntries(backupJson);
        var single = Assert.Single(backupEntries);
        Assert.Equal("pro@corp.com", single.Email);
        Assert.Equal("Pro User", single.Name);
        Assert.Equal("主力号", single.CustomLabel);
        Assert.Equal(12, single.Priority);
        Assert.Equal("antigravity_gcp", single.OauthClientKey);

        // 格式 3：纯文本去重
        var mixed = "line1 1//01abc-def_123\nline2 1//01abc-def_123\nline3 1//02xyz";
        var plain = Core.Accounts.OAuth.AccountImportParser.ExtractEntries(mixed);
        Assert.Equal(2, plain.Count);
    }

    [Fact]
    public void OAuthService_TryExtractUserInfoFromIdToken_DecodesBase64UrlJwt()
    {
        static string B64Url(string s) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var jwt = $"{B64Url("{\"alg\":\"RS256\"}")}.{B64Url("{\"email\":\"jwt@gmail.com\",\"name\":\"JWT User\"}")}.sig";
        var (email, name) = Core.Accounts.OAuth.OAuthService.TryExtractUserInfoFromIdToken(jwt);
        Assert.Equal("jwt@gmail.com", email);
        Assert.Equal("JWT User", name);

        var (badEmail, badName) = Core.Accounts.OAuth.OAuthService.TryExtractUserInfoFromIdToken("not-a-jwt");
        Assert.Null(badEmail);
        Assert.Null(badName);
    }

    [Fact]
    public void HubFingerprint_BaselineUserAgent_AcceptedWithoutValidation()
    {
        var ua = Core.Accounts.GoogleApi.HubFingerprint.Baseline();
        Assert.True(Core.Accounts.GoogleApi.HubFingerprint.IsValidPair(ua));

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist");
        // ParseAdd 会因双斜杠抛 FormatException；TryAddWithoutValidation 必须能完整写入原始 UA
        Assert.True(req.Headers.TryAddWithoutValidation("User-Agent", ua));
        Assert.Equal(ua, string.Join(" ", req.Headers.GetValues("User-Agent")));
    }
}
