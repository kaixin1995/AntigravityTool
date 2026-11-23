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
}
