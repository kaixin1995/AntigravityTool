using Core.Accounts.Models;

namespace Core.Accounts.Tools;

/// <summary>VS Code / Electron 系 AI IDE 的 state.vscdb 认证键匹配与目录规格蓝图。</summary>
public sealed record VscDbToolAccountSpec(
    string ToolId,
    string DisplayName,
    string[] AppDataFolderNames,
    string[] AuthKeyExactMatches,
    string[] AuthKeyPrefixes,
    string[] AuthKeySubstrings,
    bool SupportsJsonTokenImport);

/// <summary>保存在 data/tools/&lt;tool-id&gt;/vscdb-accounts.json 中的工具多账号快照配置。</summary>
public sealed class VscDbToolAccountSettings
{
    public string ToolId { get; set; } = "";
    public string? ActiveAccountId { get; set; }
    public List<VscDbAccountSnapshot> Accounts { get; set; } = new();

    public void EnsureDefaults(string toolId)
    {
        ToolId = toolId;
        Accounts ??= new List<VscDbAccountSnapshot>();

        var usedMachineIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var acc in Accounts)
        {
            if (string.IsNullOrWhiteSpace(acc.Id))
                acc.Id = $"{toolId}-" + Guid.NewGuid().ToString("N")[..8];
            acc.AuthItems ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(acc.PlanTier))
                acc.PlanTier = "ACCOUNT";

            if (acc.DeviceProfile is null
                || string.IsNullOrWhiteSpace(acc.DeviceProfile.MachineId)
                || string.IsNullOrWhiteSpace(acc.DeviceProfile.DevDeviceId)
                || !usedMachineIds.Add(acc.DeviceProfile.MachineId))
            {
                DeviceProfile fresh;
                do
                {
                    fresh = Core.Accounts.Switching.DeviceFingerprintService.Generate();
                } while (!usedMachineIds.Add(fresh.MachineId));
                acc.DeviceProfile = fresh;
            }
        }
    }
}

/// <summary>单个 VS Code / Electron 系工具账号认证快照（仅存 ItemTable 认证键子集 + 独立机器指纹，保留聊天记录）。</summary>
public sealed class VscDbAccountSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Label { get; set; } = "账号快照";
    public string Email { get; set; } = "";
    public string PlanTier { get; set; } = "ACCOUNT";
    public string QuotaSummary { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>摘录自 state.vscdb ItemTable 的认证相关键值集合。</summary>
    public Dictionary<string, string> AuthItems { get; set; } = new(StringComparer.Ordinal);

    /// <summary>该账号专属的机器设备指纹（切号时写入 storage.json 与 state.vscdb telemetry.serviceMachineId）。</summary>
    public DeviceProfile? DeviceProfile { get; set; }

    /// <summary>该账号绑定的专属静态出口代理地址（可选，切号时自动零空窗热切）。</summary>
    public string? DedicatedProxyAddress { get; set; }
}

/// <summary>本机 VS Code / Electron 系工具当前登录态探测结果。</summary>
public sealed record VscDbCurrentAccountInfo(
    bool IsDatabaseFound,
    bool HasActiveSession,
    string ModeDisplay,
    string PrimaryIdentity,
    string DetailSummary,
    string StatusKind,
    string? Email,
    string? PlanTier,
    string? QuotaSummary,
    string? ActiveMachineId,
    string? GlobalStorageDirectory);
