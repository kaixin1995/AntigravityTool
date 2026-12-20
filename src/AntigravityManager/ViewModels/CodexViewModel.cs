using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.GoogleApi;
using Core.Common.Discovery;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Common.Tools.ClaudeCode;
using Core.Common.Tools.Codex;

namespace AntigravityManager.App.ViewModels;

public sealed partial class CodexAccountRowVm : ObservableObject
{
    public CodexOfficialAccountSnapshot Snapshot { get; init; } = null!;
    public string Id => Snapshot.Id;
    public string Label => Snapshot.Label;
    public string EmailText => string.IsNullOrWhiteSpace(Snapshot.Email)
        ? (string.IsNullOrWhiteSpace(Snapshot.AccountId) ? "未记录邮箱" : $"Account ID: {Snapshot.AccountId}")
        : Snapshot.Email;
    public string PlanBadge => string.IsNullOrWhiteSpace(Snapshot.PlanType) ? "OFFICIAL" : Snapshot.PlanType.ToUpperInvariant();
    public string FingerprintBadge => $"指纹 {CodexPluginService.FormatShortFingerprint(Snapshot.DeviceInstallationId)}";
    public bool HasDedicatedProxy => !string.IsNullOrWhiteSpace(Snapshot.DedicatedProxyAddress);
    public bool CanRefreshToken => !string.IsNullOrWhiteSpace(Snapshot.RefreshToken);
    public bool IsActive { get; init; }

    [ObservableProperty] private bool _isRefreshing;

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
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Snapshot.OrganizationName))
                parts.Add($"组织：{Snapshot.OrganizationName}");
            if (!string.IsNullOrWhiteSpace(Snapshot.AccountId))
                parts.Add($"Acc: {Snapshot.AccountId[..Math.Min(10, Snapshot.AccountId.Length)]}");
            if (Snapshot.AccessTokenExpiresAt.HasValue)
            {
                var expLocal = Snapshot.AccessTokenExpiresAt.Value.ToLocalTime();
                var tag = expLocal <= DateTimeOffset.Now ? "令牌已过期（可点刷新）" : $"令牌至 {expLocal:MM-dd HH:mm}";
                parts.Add(tag);
            }
            parts.Add($"保存于 {Snapshot.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            return string.Join(" · ", parts);
        }
    }
}

public partial class CodexViewModel : ObservableObject
{
    private readonly Action<string>? _toast;
    private readonly Func<Task>? _startProxyAsync;
    private bool _loading;
    private bool _activated;

    public bool IsActivated => _activated;
    public event Action? AccountsChanged;

    // ---- 当前本机登录态 ----
    [ObservableProperty] private string _currentAccountMode = "检测中…";
    [ObservableProperty] private string _currentAccountIdentity = "正在扫描 ~/.codex/auth.json…";
    [ObservableProperty] private string _currentAccountDetail = "";
    [ObservableProperty] private string _currentAccountStatusKind = "muted";
    [ObservableProperty] private string _readOnlyConfigRouteSummary = "";
    [ObservableProperty] private bool _hasOfficialAccounts;
    [ObservableProperty] private bool _isSwitching;
    [ObservableProperty] private string _captureAccountLabel = "";

    // ---- 防裸奔代理锁开关 ----
    [ObservableProperty] private bool _lockOfficialProxyEnv = true;

    // ---- 内联 CPA / JSON 粘贴导入面板 ----
    [ObservableProperty] private bool _showPasteJsonPanel;
    [ObservableProperty] private string _pasteJsonText = "";
    [ObservableProperty] private string _importDedicatedProxyInput = "";
    [ObservableProperty] private string _importStatusText = "";
    [ObservableProperty] private bool _importStatusOk;

    // ---- 单账号专属静态代理内联编辑器 ----
    [ObservableProperty] private bool _showAccountProxyEditor;
    [ObservableProperty] private string _editingAccountProxyId = "";
    [ObservableProperty] private string _editingAccountProxyLabel = "";
    [ObservableProperty] private string _editingAccountProxyAddress = "";

    public ObservableCollection<CodexAccountRowVm> OfficialAccounts { get; } = new();

    public CodexViewModel(Action<string>? toast = null, Func<Task>? startProxyAsync = null)
    {
        _toast = toast;
        _startProxyAsync = startProxyAsync;
    }

    /// <summary>仅当 codex 插件已安装且用户切到 Codex 账号页签时按需懒加载。</summary>
    public void EnsureActivated(bool refreshIfAlreadyActive = false)
    {
        if (!ToolPluginRegistry.IsInstalled(AppServices.Config, ToolPluginRegistry.CodexId))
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

    public void Deactivate()
    {
        _activated = false;
    }

    public int GetSavedAccountCount()
    {
        try { return AppServices.CodexPlugin?.LoadSettings().OfficialAccounts.Count ?? 0; }
        catch { return 0; }
    }

    public void ReloadAll()
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;

        _loading = true;
        try
        {
            var cfg = svc.LoadSettings();
            LockOfficialProxyEnv = cfg.LockOfficialProxyEnv;
            RefreshCurrentAccountState(cfg);
            RebuildAccountsList(cfg);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[codex] 加载账号状态异常：{ex.Message}");
            CurrentAccountMode = "读取异常";
            CurrentAccountIdentity = "读取 Codex 配置遇到异常";
            CurrentAccountDetail = ex.Message;
            CurrentAccountStatusKind = "warning";
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnLockOfficialProxyEnvChanged(bool value)
    {
        if (_loading || !_activated) return;
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;
        try
        {
            var cfg = svc.LoadSettings();
            cfg.LockOfficialProxyEnv = value;
            svc.SaveSettings(cfg);

            var activeAcc = cfg.OfficialAccounts.FirstOrDefault(a =>
                string.Equals(a.Id, cfg.ActiveAccountId, StringComparison.OrdinalIgnoreCase));
            var managedUrl = value ? AppServices.ResolveManagedProxyEnvUrl(activeAcc?.DedicatedProxyAddress) : null;
            svc.SyncOfficialProxyEnv(managedUrl);

            _toast?.Invoke(value
                ? (string.IsNullOrWhiteSpace(managedUrl)
                    ? "已开启 ~/.codex/.env 代理出口锁定（启动进程代理或绑定专属代理后自动写入）"
                    : $"已在 ~/.codex/.env 锁定代理出口：{managedUrl}（保留其他业务变量）")
                : "已关闭代理出口锁定并无痕还原 ~/.codex/.env 原始代理变量");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[codex] 切换代理出口锁定失败：{ex.Message}");
            _toast?.Invoke($"切换代理锁定失败：{ex.Message}");
        }
    }

    private void RefreshCurrentAccountState(CodexAccountSettings? cachedSettings = null)
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;
        var info = svc.InspectCurrentAccountState();
        CurrentAccountMode = info.ModeDisplay;
        CurrentAccountIdentity = info.PrimaryIdentity;
        CurrentAccountDetail = info.DetailSummary;
        CurrentAccountStatusKind = info.StatusKind;
        ReadOnlyConfigRouteSummary = info.ReadOnlyConfigRouteSummary ?? "";

        if (cachedSettings is null)
            RebuildAccountsList(svc.LoadSettings(), info);
    }

    private void RebuildAccountsList(CodexAccountSettings cfg, CodexCurrentAccountInfo? currentInfo = null)
    {
        var info = currentInfo ?? AppServices.CodexPlugin?.InspectCurrentAccountState();
        OfficialAccounts.Clear();

        foreach (var acc in cfg.OfficialAccounts.OrderByDescending(a => a.SavedAt))
        {
            bool isActive = false;
            if (info is { HasOfficialCredentials: true })
            {
                if (!string.IsNullOrWhiteSpace(info.Email) && !string.IsNullOrWhiteSpace(acc.Email))
                    isActive = string.Equals(info.Email, acc.Email, StringComparison.OrdinalIgnoreCase);
                else if (!string.IsNullOrWhiteSpace(info.AccountId) && !string.IsNullOrWhiteSpace(acc.AccountId))
                    isActive = string.Equals(info.AccountId, acc.AccountId, StringComparison.OrdinalIgnoreCase);
                else if (!string.IsNullOrWhiteSpace(cfg.ActiveAccountId))
                    isActive = string.Equals(cfg.ActiveAccountId, acc.Id, StringComparison.OrdinalIgnoreCase);
            }

            OfficialAccounts.Add(new CodexAccountRowVm
            {
                Snapshot = acc,
                IsActive = isActive,
            });
        }

        HasOfficialAccounts = OfficialAccounts.Count > 0;
        AccountsChanged?.Invoke();
    }

    [RelayCommand]
    private void RefreshAccountState()
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;
        RefreshCurrentAccountState();
        _toast?.Invoke("已刷新本机 Codex 官方登录态");
    }

    [RelayCommand]
    private void OpenCodexDirectory()
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;
        try
        {
            Directory.CreateDirectory(svc.CodexUserDirectory);
            Process.Start(new ProcessStartInfo { FileName = svc.CodexUserDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"打开 ~/.codex 目录失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task LaunchCodexCliLoginAsync()
    {
        try
        {
            var disc = await Task.Run(() => ClientDiscoveryService.Discover(AppServices.Config)).ConfigureAwait(true);
            var cliPath = disc.EffectiveCodexCli.PrimaryPath;
            if (string.IsNullOrWhiteSpace(cliPath) || !File.Exists(cliPath))
            {
                _toast?.Invoke("本机未检测到 codex.exe CLI，请先安装或在「进程代理」页手动指定 Codex CLI 路径");
                return;
            }

            var startProxy = _startProxyAsync ?? (() => Task.CompletedTask);
            await ClientLauncherService.LaunchClientAsync(
                displayName: "Codex CLI 官方登录",
                exePath: cliPath,
                isCli: true,
                requireProxyGuard: true,
                startProxyAsync: startProxy,
                toast: _toast,
                customExtraArguments: "login").ConfigureAwait(true);

            _toast?.Invoke("已拉起 Codex CLI 官方登录终端；完成后请点击「刷新」并「保存当前登录态」");
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"启动 Codex CLI 登录失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void CaptureCurrentAccount()
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;
        var (ok, msg, _) = svc.CaptureCurrentOfficialAccount(CaptureAccountLabel);
        _toast?.Invoke(msg);
        if (ok)
        {
            CaptureAccountLabel = "";
            ReloadAll();
        }
    }

    [RelayCommand]
    private void TogglePasteJsonPanel()
    {
        ShowPasteJsonPanel = !ShowPasteJsonPanel;
        ImportStatusText = "";
    }

    [RelayCommand]
    private void ImportCpaJsonFiles()
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 Codex / CPA (CLIProxyAPI) JSON 凭据文件（可多选）",
            Filter = "JSON 凭据文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true || dlg.FileNames.Length == 0) return;

        int totalImported = 0;
        int totalUpdated = 0;
        int failedFiles = 0;
        string? lastError = null;

        foreach (var file in dlg.FileNames)
        {
            try
            {
                var content = File.ReadAllText(file, Encoding.UTF8);
                var (ok, imp, upd, msg) = svc.ImportFromJsonText(content);
                if (ok)
                {
                    totalImported += imp;
                    totalUpdated += upd;
                }
                else
                {
                    failedFiles++;
                    lastError = $"{Path.GetFileName(file)}：{msg}";
                }
            }
            catch (Exception ex)
            {
                failedFiles++;
                lastError = $"{Path.GetFileName(file)}：{ex.Message}";
            }
        }

        ReloadAll();
        if (totalImported > 0 || totalUpdated > 0)
        {
            var summary = $"批量文件导入完成：新增 {totalImported} 个，更新 {totalUpdated} 个"
                + (failedFiles > 0 ? $"（{failedFiles} 个文件未识别：{lastError}）" : "");
            _toast?.Invoke(summary);
        }
        else
        {
            _toast?.Invoke($"未导入任何 Codex 官方账号：{lastError ?? "文件内容无效"}");
        }
    }

    [RelayCommand]
    private void SubmitPasteJsonImport()
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;
        if (string.IsNullOrWhiteSpace(PasteJsonText))
        {
            ImportStatusOk = false;
            ImportStatusText = "请粘贴 CPA (CLIProxyAPI) 导出的 JSON、官方 auth.json 或 JSON 数组。";
            return;
        }

        var (ok, _, _, msg) = svc.ImportFromJsonText(PasteJsonText, ImportDedicatedProxyInput);
        ImportStatusOk = ok;
        ImportStatusText = msg;
        _toast?.Invoke(msg);

        if (ok)
        {
            PasteJsonText = "";
            ImportDedicatedProxyInput = "";
            ShowPasteJsonPanel = false;
            ReloadAll();
        }
    }

    [RelayCommand]
    private async Task SwitchAccountAsync(CodexAccountRowVm? row)
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null || row is null || IsSwitching) return;

        IsSwitching = true;
        try
        {
            // 先按账号专属静态出口热切进程代理上游（零内核空窗）
            var (upstreamSwitched, upstreamSummary) = AppServices.ApplyAccountDedicatedUpstreamIfNeeded(
                row.Snapshot.DedicatedProxyAddress, "codex");
            var managedEnvUrl = AppServices.ResolveManagedProxyEnvUrl(row.Snapshot.DedicatedProxyAddress);

            var outcome = await PluginClientSwitchCoordinator.ExecuteWithDesktopLifecycleAsync(
                ToolPluginRegistry.CodexId,
                () => svc.SwitchOfficialAccount(row.Id, managedEnvUrl)).ConfigureAwait(true);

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
    private async Task RefreshAccountTokenAsync(CodexAccountRowVm? row)
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null || row is null || row.IsRefreshing) return;

        row.IsRefreshing = true;
        try
        {
            var proxyOpts = AppServices.GetManagedOutboundProxyOptions(row.Snapshot.DedicatedProxyAddress);
            var http = GoogleApiClientFactory.GetClient(proxyOpts);
            var result = await CodexNetworkService.RefreshOfficialTokenAsync(row.Snapshot, http).ConfigureAwait(true);

            if (result.Success && result.UpdatedSnapshot is not null)
            {
                svc.SaveRefreshedSnapshot(result.UpdatedSnapshot);
                ReloadAll();
            }

            _toast?.Invoke(result.Message);
        }
        finally
        {
            row.IsRefreshing = false;
        }
    }

    [RelayCommand]
    private void ExportAllAsCpaJson()
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null) return;
        var count = GetSavedAccountCount();
        if (count == 0)
        {
            _toast?.Invoke("当前暂无可导出的 Codex 账号");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 Codex CPA 兼容 JSON 备份",
            Filter = "JSON 文件 (*.json)|*.json",
            FileName = $"codex-cpa-accounts-{DateTime.Now:yyyyMMdd-HHmm}.json",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, svc.ExportAsCpaJson(), Encoding.UTF8);
            _toast?.Invoke($"已导出 {count} 个 Codex 账号为 CPA 兼容 JSON");
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"导出失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void ExportSingleAsCpaJson(CodexAccountRowVm? row)
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null || row is null) return;
        try
        {
            var json = svc.ExportAsCpaJson(row.Id);
            Clipboard.SetText(json);
            _toast?.Invoke($"已复制「{row.Label}」的 CPA 兼容 JSON 到剪贴板");
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"复制 CPA JSON 失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void BeginEditAccountProxy(CodexAccountRowVm? row)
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
        var svc = AppServices.CodexPlugin;
        if (svc is null || string.IsNullOrWhiteSpace(EditingAccountProxyId)) return;

        var (ok, msg) = svc.UpdateAccountDedicatedProxy(EditingAccountProxyId, EditingAccountProxyAddress);
        _toast?.Invoke(msg);
        if (!ok) return;

        var cfg = svc.LoadSettings();
        if (string.Equals(cfg.ActiveAccountId, EditingAccountProxyId, StringComparison.OrdinalIgnoreCase))
        {
            var (switched, summary) = AppServices.ApplyAccountDedicatedUpstreamIfNeeded(EditingAccountProxyAddress, "codex");
            if (switched)
                _toast?.Invoke($"{msg}（当前激活账号，已热切至 {summary}）");
            if (cfg.LockOfficialProxyEnv)
                svc.SyncOfficialProxyEnv(AppServices.ResolveManagedProxyEnvUrl(EditingAccountProxyAddress));
        }

        ShowAccountProxyEditor = false;
        ReloadAll();
    }

    [RelayCommand]
    private void RegenerateAccountFingerprint(CodexAccountRowVm? row)
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null || row is null) return;
        var (ok, msg, _) = svc.RegenerateAccountFingerprint(row.Id);
        _toast?.Invoke(msg);
        if (ok) ReloadAll();
    }

    [RelayCommand]
    private void DeleteAccount(CodexAccountRowVm? row)
    {
        var svc = AppServices.CodexPlugin;
        if (svc is null || row is null) return;
        var confirm = MessageBox.Show(
            $"确定删除已保存的 Codex 官方账号「{row.Label}」吗？\n不会删除当前本机 ~/.codex/auth.json 文件。",
            "删除 Codex 账号",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        if (svc.DeleteOfficialAccount(row.Id))
        {
            ReloadAll();
            _toast?.Invoke($"已删除 Codex 账号「{row.Label}」");
        }
    }
}
