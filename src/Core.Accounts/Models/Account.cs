using System.Text.Json.Serialization;

namespace Core.Accounts.Models;

public class TokenData
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public long ExpiresIn { get; set; }
    /// <summary>过期时刻（unix 秒）。</summary>
    public long ExpiryTimestamp { get; set; }
    public string TokenType { get; set; } = "Bearer";
    public string Email { get; set; } = "";
    public string? ProjectId { get; set; }
    public string OauthClientKey { get; set; } = "antigravity_personal";
    public bool IsGcpTos { get; set; }
    public string? IdToken { get; set; }
}

public class QuotaBucket
{
    public string BucketId { get; set; } = "";
    /// <summary>"weekly" | "5h"</summary>
    public string Window { get; set; } = "";
    public double RemainingFraction { get; set; }
    public string ResetTime { get; set; } = "";
    public long? ObservedAt { get; set; }
    [JsonIgnore] public int Percentage => (int)Math.Round(RemainingFraction * 100.0);
}

public class QuotaGroup
{
    public string DisplayName { get; set; } = "";
    public string? Description { get; set; }
    public List<QuotaBucket> Buckets { get; set; } = new();
}

public class ModelQuota
{
    public string Name { get; set; } = "";
    public int Percentage { get; set; } = 100;
    public string ResetTime { get; set; } = "";
    public string? DisplayName { get; set; }
    public bool? SupportsImages { get; set; }
    public bool? SupportsThinking { get; set; }
    public int? ThinkingBudget { get; set; }
    public bool? Recommended { get; set; }
    public int? MaxTokens { get; set; }
    public int? MaxOutputTokens { get; set; }
}

public record DeviceProfile(string MachineId, string MacMachineId, string DevDeviceId, string SqmId);

public enum AccountLockKind { None, Banned, Forbidden, Validation, Disabled }

public class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>1~100，数字小者优先（调度语义，本软件用于最优推荐排序）。</summary>
    public int Priority { get; set; } = 50;
    public TokenData Token { get; set; } = new();
    public DeviceProfile? DeviceProfile { get; set; }
    public List<QuotaGroup> QuotaGroups { get; set; } = new();
    public List<ModelQuota> Models { get; set; } = new();
    public string? SubscriptionTier { get; set; }
    public string? RawTier { get; set; }
    public bool Disabled { get; set; }
    public string? DisabledReason { get; set; }
    public long? DisabledAt { get; set; }
    public bool Forbidden { get; set; }
    public string? ForbiddenReason { get; set; }
    public HashSet<string> ForbiddenModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long? ValidationBlockedUntil { get; set; }
    public string? ValidationReason { get; set; }
    public string? CustomLabel { get; set; }
    public long LastUsed { get; set; }
    public long CreatedAt { get; set; }

    // ---------- 计算属性 ----------

    [JsonIgnore] public bool IsValidationBlocked => ValidationBlockedUntil is > 0 && ValidationBlockedUntil > NowSec();
    [JsonIgnore] public bool IsBanned => Disabled && DisabledReason?.StartsWith("banned:", StringComparison.OrdinalIgnoreCase) == true;
    [JsonIgnore] public bool IsOauthInvalid => Disabled && DisabledReason?.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase) == true;
    [JsonIgnore] public bool HasSystemLock => IsBanned || Forbidden || IsValidationBlocked;

    [JsonIgnore] public AccountLockKind LockKind
    {
        get
        {
            if (IsBanned) return AccountLockKind.Banned;
            if (Forbidden) return AccountLockKind.Forbidden;
            if (IsValidationBlocked) return AccountLockKind.Validation;
            if (Disabled) return AccountLockKind.Disabled;
            return AccountLockKind.None;
        }
    }

    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(CustomLabel) ? (string.IsNullOrWhiteSpace(Name) ? Email : Name) : CustomLabel;

    public static long NowSec() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>指定模型是否被模型级 403 冻结。</summary>
    public bool IsModelForbidden(string modelName) =>
        ForbiddenModels.Any(f => modelName.Contains(f, StringComparison.OrdinalIgnoreCase) || f.Contains(modelName, StringComparison.OrdinalIgnoreCase));

    /// <summary>无反射深拷贝（供 AccountStore 写穿内存缓存返回隔离副本，防止调用方未落盘修改污染缓存）。</summary>
    public Account DeepClone() => new()
    {
        Id = Id,
        Email = Email,
        Name = Name,
        Priority = Priority,
        Token = new TokenData
        {
            AccessToken = Token.AccessToken,
            RefreshToken = Token.RefreshToken,
            ExpiresIn = Token.ExpiresIn,
            ExpiryTimestamp = Token.ExpiryTimestamp,
            TokenType = Token.TokenType,
            Email = Token.Email,
            ProjectId = Token.ProjectId,
            OauthClientKey = Token.OauthClientKey,
            IsGcpTos = Token.IsGcpTos,
            IdToken = Token.IdToken,
        },
        DeviceProfile = DeviceProfile is null ? null : DeviceProfile with { },
        QuotaGroups = QuotaGroups.Select(g => new QuotaGroup
        {
            DisplayName = g.DisplayName,
            Description = g.Description,
            Buckets = g.Buckets.Select(b => new QuotaBucket
            {
                BucketId = b.BucketId,
                Window = b.Window,
                RemainingFraction = b.RemainingFraction,
                ResetTime = b.ResetTime,
                ObservedAt = b.ObservedAt,
            }).ToList(),
        }).ToList(),
        Models = Models.Select(m => new ModelQuota
        {
            Name = m.Name,
            Percentage = m.Percentage,
            ResetTime = m.ResetTime,
            DisplayName = m.DisplayName,
            SupportsImages = m.SupportsImages,
            SupportsThinking = m.SupportsThinking,
            ThinkingBudget = m.ThinkingBudget,
            Recommended = m.Recommended,
            MaxTokens = m.MaxTokens,
            MaxOutputTokens = m.MaxOutputTokens,
        }).ToList(),
        SubscriptionTier = SubscriptionTier,
        RawTier = RawTier,
        Disabled = Disabled,
        DisabledReason = DisabledReason,
        DisabledAt = DisabledAt,
        Forbidden = Forbidden,
        ForbiddenReason = ForbiddenReason,
        ForbiddenModels = new HashSet<string>(ForbiddenModels, StringComparer.OrdinalIgnoreCase),
        ValidationBlockedUntil = ValidationBlockedUntil,
        ValidationReason = ValidationReason,
        CustomLabel = CustomLabel,
        LastUsed = LastUsed,
        CreatedAt = CreatedAt,
    };
}

public class AccountSummary
{
    public string Id { get; set; } = "";
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public string? SubscriptionTier { get; set; }
    public bool Disabled { get; set; }
    public string? DisabledReason { get; set; }
    public bool Forbidden { get; set; }
    public long? ValidationBlockedUntil { get; set; }
    public long LastUsed { get; set; }
    public string? CustomLabel { get; set; }

    public static AccountSummary From(Account a) => new()
    {
        Id = a.Id,
        Email = a.Email,
        Name = a.Name,
        SubscriptionTier = a.SubscriptionTier,
        Disabled = a.Disabled,
        DisabledReason = a.DisabledReason,
        Forbidden = a.Forbidden,
        ValidationBlockedUntil = a.ValidationBlockedUntil,
        LastUsed = a.LastUsed,
        CustomLabel = a.CustomLabel,
    };
}

public class AccountIndex
{
    public int Version { get; set; } = 2;
    public List<AccountSummary> Accounts { get; set; } = new();
    public string? CurrentAccountId { get; set; }
    public string? CurrentClassicAccountId { get; set; }
    public string? CurrentIdeAccountId { get; set; }
    public string? CurrentAgyAccountId { get; set; }
}

/// <summary>订阅等级归一化（照搬 AM models/quota.rs 的 normalize_subscription_tier）。</summary>
public static class SubscriptionTier
{
    public const string Ultra = "ULTRA";
    public const string Pro = "PRO";
    public const string Free = "FREE";
    public const string Enterprise = "ENTERPRISE";

    public static string Normalize(string? tier, bool isGcpEnterprise = false)
    {
        if (string.IsNullOrWhiteSpace(tier)) return "";
        var lower = tier.Trim().ToLowerInvariant();
        if (lower.Contains("ultra") || lower.Contains("helium")) return Ultra;
        if (lower.Contains("free") || lower.Contains("starter")) return Free;
        if (lower.Contains("pro") || lower.Contains("premium") || lower.Contains("advanced")) return Pro;
        if (lower.Contains("enterprise") || lower.Contains("business")
            || lower.StartsWith("gcp_") || lower.Contains("vertex")) return Enterprise;
        // Google loadCodeAssist 对普通个人免费号也会返回 standard-tier；仅 GCP 企业端才归为 ENTERPRISE
        if (lower.Contains("standard")) return isGcpEnterprise ? Enterprise : Free;
        return tier.Trim();
    }

    /// <summary>识别不了就返回 FREE（绝不用模型列表反推——AM 血泪教训）。</summary>
    public static string Resolve(string? rawTier, bool isGcpEnterprise = false)
    {
        if (!string.IsNullOrWhiteSpace(rawTier))
        {
            var n = Normalize(rawTier, isGcpEnterprise);
            if (IsKnown(n)) return n;
        }
        return Free;
    }

    public static bool IsKnown(string normalized) =>
        normalized is Ultra or Pro or Free or Enterprise;

    /// <summary>调度优先级：ULTRA=0 &lt; PRO/ENTERPRISE=1 &lt; FREE=2。</summary>
    public static int PriorityOf(string? tier) => Normalize(tier) switch
    {
        Ultra => 0,
        Pro or Enterprise => 1,
        _ => 2,
    };
}
