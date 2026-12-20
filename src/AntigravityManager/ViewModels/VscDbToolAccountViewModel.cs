using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Tools;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Common.Tools.ClaudeCode;

namespace AntigravityManager.App.ViewModels;

public sealed class VscDbAccountRowVm
{
    public VscDbAccountSnapshot Snapshot { get; init; } = null!;
    public string Id => Snapshot.Id;
    public string Label => Snapshot.Label;
    public string EmailText => string.IsNullOrWhiteSpace(Snapshot.Email) ? "本地会话快照（未解析出邮箱）" : Snapshot.Email;
    public string PlanBadge => string.IsNullOrWhiteSpace(Snapshot.PlanTier) ? "ACCOUNT" : Snapshot.PlanTier.ToUpperInvariant();
    public string FingerprintBadge => $"指纹 {VscDbToolAccountService.FormatShortFingerprint(Snapshot.DeviceProfile?.MachineId)}";
    public bool HasDedicatedProxy => !string.IsNullOrWhiteSpace(Snapshot.DedicatedProxyAddress);
    public bool IsActive { get; init; }

    public string ProxyBadge
    {
        get
        {
            if (ClaudeDedicatedProxyParser.TryParse(Snapshot.DedicatedProxyAddress, out var dp, out _) && dp is not null)
                return $"专属 {dp.DisplaySummary}";
            return "全局代理出口";
        }
    }

    public string MetaSummary
    {
        get
        {
            var parts = new List<string>
            {
                $"认证键 {Snapshot.AuthItems.Count} 项",
            };
            if (!string.IsNullOrWhiteSpace(Snapshot.QuotaSummary))
                parts.Add(Snapshot.QuotaSummary);
            parts.Add($"保存于 {Snapshot.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// 通用 VS Code / Electron 系 AI 工具账号管理 ViewModel（统一驱动 Cursor / Devin / Windsurf）：
/// - 捕获 state.vscdb 认证键子集（切号 100% 保留聊天记录、工作区与设置）；
/// - 独立机器指纹隔离（storage.json + telemetry.serviceMachineId）；
/// - 单账号专属静态代理联动；
/// - 切号自动安全关闭并重开运行中的桌面客户端。
/// </summary>
public partial class VscDbToolAccountViewModel : ObservableObject
{
    private readonly string _toolId;
    private readonly Action<string>? _toast;
    private readonly Func<Task>? _startProxyAsync;
    private bool _activated;

    public string ToolId => _toolId;
    public string ToolDisplayName { get; }
    public bool SupportsJsonTokenImport { get; }
    public string HeaderTitle => $"{ToolDisplayName} 当前登录态";
    public string VaultSectionTitle => $"{ToolDisplayName} 多账号快照与机器指纹隔离";
    public string VaultSectionSubtitle =>
        $"切号仅事务级替换 state.vscdb 认证会话键并切换独立机器指纹（storage.json），100% 保留本地聊天历史与编辑器设置；运行中的 {ToolDisplayName} 将自动关闭并重开。";
    public string ImportJsonHint => SupportsJsonTokenImport
        ? $"粘贴 {ToolDisplayName} 令牌 JSON（如 {{\"email\":\"...\",\"accessToken\":\"...\",\"refreshToken\":\"...\"}}、数组）或本软件导出的快照备份 JSON…"
        : $"粘贴本软件导出的 {ToolDisplayName} 快照备份 JSON…";
    public string EmptyAccountsHint =>
        $"暂无已保存的 {ToolDisplayName} 账号快照。请先在客户端登录目标账号后点击「保存当前登录态」捕获快照"
        + (SupportsJsonTokenImport ? "，或点击「导入 JSON」直接批量导入。" : "，后续即可一键无缝切号。");

    public event Action? AccountsChanged;

    [ObservableProperty] private string _currentAccountMode = "检测中…";
    [ObservableProperty] private string _currentAccountIdentity = "正在扫描本地 globalStorage…";
    [ObservableProperty] private string _currentAccountDetail = "";
    [ObservableProperty] private string _currentAccountStatusKind = "muted";
    [ObservableProperty] private bool _hasSavedAccounts;
    [ObservableProperty] private bool _isSwitching;
    [ObservableProperty] private string _captureAccountLabel = "";

    // ---- 内联 JSON 导入面板 ----
    [ObservableProperty] private bool _showImportJsonPanel;
    [ObservableProperty] private string _importJsonText = "";
    [ObservableProperty] private string _importDedicatedProxyInput = "";
    [ObservableProperty] private string _importStatusText = "";
    [ObservableProperty] private bool _importStatusOk;

    // ---- 单账号专属静态代理编辑条 ----
    [ObservableProperty] private bool _showAccountProxyEditor;
    [ObservableProperty] private string _editingAccountProxyId = "";
    [ObservableProperty] private string _editingAccountProxyLabel = "";
    [ObservableProperty] private string _editingAccountProxyAddress = "";

    public ObservableCollection<VscDbAccountRowVm> Accounts { get; } = new();

    public VscDbToolAccountViewModel(string toolId, Action<string>? toast = null, Func<Task>? startProxyAsync = null)
    {
        _toolId = toolId.Trim().ToLowerInvariant();
        _toast = toast;
        _startProxyAsync = startProxyAsync;

        var spec = VscDbToolAccountService.GetSpecForTool(_toolId);
        ToolDisplayName = spec?.DisplayName ?? toolId;
        SupportsJsonTokenImport = spec?.SupportsJsonTokenImport == true;
    }

    public void EnsureActivated(bool refreshIfAlreadyActive = false)
    {
        if (!ToolPluginRegistry.IsInstalled(AppServices.Config, _toolId))
            return;

        if (!_activated)
        {
            _activated = true;
            ReloadAll();
            return;
        }

        if (refreshIfAlreadyActive)
            ReloadAll();
    }

    public void Deactivate() => _activated = false;

    public int GetSavedAccountCount()
    {
        try { return AppServices.GetVscDbAccountService(_toolId)?.LoadSettings().Accounts.Count ?? 0; }
        catch { return 0; }
    }

    public void ReloadAll()
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null) return;

        try
        {
            var exePath = PluginClientSwitchCoordinator.ResolveDesktopExecutablePath(_toolId);
            var info = svc.InspectCurrentAccountState(exePath);
            CurrentAccountMode = info.ModeDisplay;
            CurrentAccountIdentity = info.PrimaryIdentity;
            CurrentAccountDetail = info.DetailSummary;
            CurrentAccountStatusKind = info.StatusKind;

            var cfg = svc.LoadSettings();
            RebuildAccountsList(cfg, info);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{_toolId}] 加载账号状态失败：{ex.Message}");
            CurrentAccountMode = "读取异常";
            CurrentAccountIdentity = $"读取 {ToolDisplayName} 登录态失败";
            CurrentAccountDetail = ex.Message;
            CurrentAccountStatusKind = "warning";
        }
    }

    private void RebuildAccountsList(VscDbToolAccountSettings cfg, VscDbCurrentAccountInfo info)
    {
        Accounts.Clear();
        foreach (var acc in cfg.Accounts.OrderByDescending(a => a.SavedAt))
        {
            bool isActive = false;
            if (info.HasActiveSession)
            {
                if (!string.IsNullOrWhiteSpace(info.Email) && !string.IsNullOrWhiteSpace(acc.Email))
                    isActive = string.Equals(info.Email, acc.Email, StringComparison.OrdinalIgnoreCase);
                else if (!string.IsNullOrWhiteSpace(info.ActiveMachineId) && !string.IsNullOrWhiteSpace(acc.DeviceProfile?.MachineId))
                    isActive = string.Equals(info.ActiveMachineId, acc.DeviceProfile.MachineId, StringComparison.OrdinalIgnoreCase);
                else if (!string.IsNullOrWhiteSpace(cfg.ActiveAccountId))
                    isActive = string.Equals(cfg.ActiveAccountId, acc.Id, StringComparison.OrdinalIgnoreCase);
            }

            Accounts.Add(new VscDbAccountRowVm
            {
                Snapshot = acc,
                IsActive = isActive,
            });
        }

        HasSavedAccounts = Accounts.Count > 0;
        AccountsChanged?.Invoke();
    }

    [RelayCommand]
    private void RefreshAccountState()
    {
        ReloadAll();
        _toast?.Invoke($"已刷新 {ToolDisplayName} 当前登录态");
    }

    [RelayCommand]
    private void OpenGlobalStorageDirectory()
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null) return;
        try
        {
            var exePath = PluginClientSwitchCoordinator.ResolveDesktopExecutablePath(_toolId);
            var dir = svc.ResolveGlobalStorageDirectory(exePath);
            if (string.IsNullOrWhiteSpace(dir))
            {
                _toast?.Invoke($"未找到 {ToolDisplayName} 数据目录");
                return;
            }
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"打开数据目录失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task LaunchClientAsync()
    {
        var exePath = PluginClientSwitchCoordinator.ResolveDesktopExecutablePath(_toolId);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            _toast?.Invoke($"本机未检测到 {ToolDisplayName} 安装路径，请先安装或在「进程代理」页手动指定路径");
            return;
        }

        var startProxy = _startProxyAsync ?? (() => Task.CompletedTask);
        await ClientLauncherService.LaunchClientAsync(
            displayName: ToolDisplayName,
            exePath: exePath,
            isCli: false,
            requireProxyGuard: true,
            startProxyAsync: startProxy,
            toast: _toast).ConfigureAwait(true);
    }

    [RelayCommand]
    private void CaptureCurrentAccount()
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null) return;
        var exePath = PluginClientSwitchCoordinator.ResolveDesktopExecutablePath(_toolId);
        var (ok, msg, _) = svc.CaptureCurrentAccount(CaptureAccountLabel, executablePath: exePath);
        _toast?.Invoke(msg);
        if (ok)
        {
            CaptureAccountLabel = "";
            ReloadAll();
        }
    }

    [RelayCommand]
    private void ToggleImportJsonPanel()
    {
        ShowImportJsonPanel = !ShowImportJsonPanel;
        ImportStatusText = "";
    }

    [RelayCommand]
    private void ImportJsonFiles()
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"选择 {ToolDisplayName} JSON 凭据或快照备份文件（可多选）",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true || dlg.FileNames.Length == 0) return;

        int impTotal = 0, updTotal = 0, failFiles = 0;
        string? lastErr = null;
        foreach (var file in dlg.FileNames)
        {
            try
            {
                var text = File.ReadAllText(file, Encoding.UTF8);
                var (ok, imp, upd, msg) = svc.ImportFromJsonText(text);
                if (ok) { impTotal += imp; updTotal += upd; }
                else { failFiles++; lastErr = msg; }
            }
            catch (Exception ex)
            {
                failFiles++;
                lastErr = ex.Message;
            }
        }

        ReloadAll();
        if (impTotal > 0 || updTotal > 0)
            _toast?.Invoke($"导入完成：新增 {impTotal} 个，更新 {updTotal} 个 {ToolDisplayName} 账号");
        else
            _toast?.Invoke($"未能导入：{lastErr ?? "JSON 格式不匹配"}");
    }

    [RelayCommand]
    private void SubmitPasteJsonImport()
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null) return;
        var (ok, _, _, msg) = svc.ImportFromJsonText(ImportJsonText, ImportDedicatedProxyInput);
        ImportStatusOk = ok;
        ImportStatusText = msg;
        _toast?.Invoke(msg);
        if (ok)
        {
            ImportJsonText = "";
            ImportDedicatedProxyInput = "";
            ShowImportJsonPanel = false;
            ReloadAll();
        }
    }

    [RelayCommand]
    private void ExportBackupJson()
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null) return;
        var count = GetSavedAccountCount();
        if (count == 0)
        {
            _toast?.Invoke($"当前暂无可导出的 {ToolDisplayName} 账号快照");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"导出 {ToolDisplayName} 账号快照备份",
            Filter = "JSON 备份文件 (*.json)|*.json",
            FileName = $"{_toolId}-accounts-{DateTime.Now:yyyyMMdd-HHmm}.json",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, svc.ExportBackupJson(), Encoding.UTF8);
            _toast?.Invoke($"已导出 {count} 个 {ToolDisplayName} 账号快照");
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"导出失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task SwitchAccountAsync(VscDbAccountRowVm? row)
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null || row is null || IsSwitching) return;

        IsSwitching = true;
        try
        {
            var (upstreamSwitched, upstreamSummary) = AppServices.ApplyAccountDedicatedUpstreamIfNeeded(
                row.Snapshot.DedicatedProxyAddress, _toolId);
            var exePath = PluginClientSwitchCoordinator.ResolveDesktopExecutablePath(_toolId);

            var outcome = await PluginClientSwitchCoordinator.ExecuteWithDesktopLifecycleAsync(
                _toolId,
                () => svc.SwitchAccount(row.Id, exePath)).ConfigureAwait(true);

            var finalMsg = upstreamSwitched
                ? $"{outcome.Message} · 出口已切至 {upstreamSummary}"
                : outcome.Message;
            _toast?.Invoke(finalMsg);

            if (outcome.Success)
                ReloadAll();
        }
        finally
        {
            IsSwitching = false;
        }
    }

    [RelayCommand]
    private void BeginEditAccountProxy(VscDbAccountRowVm? row)
    {
        if (row is null) return;
        EditingAccountProxyId = row.Id;
        EditingAccountProxyLabel = row.Label;
        EditingAccountProxyAddress = row.Snapshot.DedicatedProxyAddress ?? "";
        ShowAccountProxyEditor = true;
    }

    [RelayCommand]
    private void CancelAccountProxy()
    {
        ShowAccountProxyEditor = false;
        EditingAccountProxyId = "";
        EditingAccountProxyLabel = "";
        EditingAccountProxyAddress = "";
    }

    [RelayCommand]
    private void SaveAccountProxy()
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null || string.IsNullOrWhiteSpace(EditingAccountProxyId)) return;

        var (ok, msg) = svc.UpdateAccountDedicatedProxy(EditingAccountProxyId, EditingAccountProxyAddress);
        _toast?.Invoke(msg);
        if (!ok) return;

        var cfg = svc.LoadSettings();
        if (string.Equals(cfg.ActiveAccountId, EditingAccountProxyId, StringComparison.OrdinalIgnoreCase))
        {
            var (switched, summary) = AppServices.ApplyAccountDedicatedUpstreamIfNeeded(EditingAccountProxyAddress, _toolId);
            if (switched)
                _toast?.Invoke($"{msg}（当前激活账号，已热切至 {summary}）");
        }

        ShowAccountProxyEditor = false;
        ReloadAll();
    }

    [RelayCommand]
    private void RegenerateAccountFingerprint(VscDbAccountRowVm? row)
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null || row is null) return;
        var exePath = PluginClientSwitchCoordinator.ResolveDesktopExecutablePath(_toolId);
        var (ok, msg, _) = svc.RegenerateAccountFingerprint(row.Id, exePath);
        _toast?.Invoke(msg);
        if (ok) ReloadAll();
    }

    [RelayCommand]
    private void DeleteAccount(VscDbAccountRowVm? row)
    {
        var svc = AppServices.GetVscDbAccountService(_toolId);
        if (svc is null || row is null) return;
        var confirm = MessageBox.Show(
            $"确定删除已保存的 {ToolDisplayName} 账号快照「{row.Label}」吗？\n不会删除客户端本地数据库或聊天记录。",
            $"删除 {ToolDisplayName} 账号快照",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        if (svc.DeleteAccount(row.Id))
        {
            ReloadAll();
            _toast?.Invoke($"已删除 {ToolDisplayName} 账号快照「{row.Label}」");
        }
    }
}
