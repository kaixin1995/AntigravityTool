using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.ViewModels;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Switching;
using Core.Common.Utils;

namespace AntigravityManager.App.Views.Dialogs;

public partial class AccountDetailDialog : Window
{
    private readonly Account _account;
    private readonly bool _isCurrentAccount;
    private DeviceProfile? _pendingProfile;
    private List<QuotaWindowCardVm> _allWindowCards = new();
    private List<QuotaPoolTabVm> _poolTabs = new();
    private string? _selectedPoolKey;
    private bool _isRefreshingQuota;
    private int _windowLoadVersion;

    public bool Saved { get; private set; }
    public bool QuotaRefreshed { get; private set; }

    public AccountDetailDialog(Account account, bool isCurrentAccount = false)
    {
        _account = account;
        _isCurrentAccount = isCurrentAccount;
        _pendingProfile = account.DeviceProfile;
        InitializeComponent();
        ClampInitialWindowSize();
        LoadAccountView();
        _ = LoadQuotaWindowsAsync();
    }

    private void ClampInitialWindowSize()
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 0 && workArea.Height > 0)
        {
            Width = Math.Max(MinWidth, Math.Min(Width, workArea.Width - 40));
            Height = Math.Max(MinHeight, Math.Min(Height, workArea.Height - 40));
        }
    }

    private void LoadAccountView()
    {
        EmailTitle.Text = _account.Email;
        EmailTitle.ToolTip = _account.Email;
        var caps = AccountCapabilityExtractor.Analyze(_account);
        TierText.Text = string.IsNullOrEmpty(caps.PlanGenerationLabel)
            ? caps.EffectiveTier
            : $"{caps.EffectiveTier} · {caps.PlanGenerationLabel}";
        TierBadge.ToolTip = caps.PlanGenerationTooltip;

        var clientLabel = OAuthClients.Get(_account.Token.OauthClientKey).Label;
        var projectPart = string.IsNullOrWhiteSpace(_account.Token.ProjectId) ? "未分配" : _account.Token.ProjectId;
        var reasonPart = _account.DisabledReason ?? _account.ForbiddenReason ?? _account.ValidationReason;
        MetaSubtitle.Text = string.IsNullOrEmpty(reasonPart)
            ? $"客户端：{clientLabel}  ·  Project：{projectPart}"
            : $"客户端：{clientLabel}  ·  Project：{projectPart}\n状态说明：{reasonPart}";

        LabelBox.Text = _account.CustomLabel ?? "";
        PriorityBox.Text = _account.Priority.ToString();

        var rows = _account.Models
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => new ModelRowItem(
                string.IsNullOrWhiteSpace(m.DisplayName) ? m.Name : $"{m.DisplayName} ({m.Name})",
                m.Percentage,
                $"{m.Percentage}%",
                m.Percentage <= 15 ? "#ef4444" : m.Percentage <= 45 ? "#f59e0b" : "#6366f1",
                string.IsNullOrWhiteSpace(m.ResetTime) ? "—" : AccountRowVm.FormatResetCountdown(m.ResetTime)))
            .ToList();

        ModelsCountText.Text = rows.Count > 0 ? $"共 {rows.Count} 个模型" : "暂无";
        EmptyModelsHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelsList.ItemsSource = rows;

        RefreshFingerprintText();
    }

    /// <summary>两阶段加载当前账号的 5 小时 / 7 天配额窗口卡片（同步瞬显骨架 + 后台聚合本机会话用量与费用）。</summary>
    internal async Task LoadQuotaWindowsAsync(bool forceRefreshTelemetry = false)
    {
        int version = Interlocked.Increment(ref _windowLoadVersion);
        var inputs = QuotaWindowCardVm.ExtractBucketInputs(_account);
        if (inputs.Count == 0)
        {
            ApplyWindowCards(new List<QuotaWindowCardVm>());
            return;
        }

        double nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool hasRpc = AppServices.EnhancementRpc is not null;
        string initialText = hasRpc ? "正在统计本地窗口数据…" : "本地会话统计引擎未就绪";
        ApplyWindowCards(QuotaWindowCardVm.BuildSkeletonCards(inputs, nowMs, initialText));

        if (!hasRpc) return;

        try
        {
            var data = await AppServices.EnhancementRpc!
                .GetAccountQuotaWindowsAsync(_account.Email, inputs, _isCurrentAccount, forceRefreshTelemetry)
                .ConfigureAwait(true);

            if (version != Volatile.Read(ref _windowLoadVersion)) return;
            ApplyWindowCards(QuotaWindowCardVm.BuildFromAnalytics(data));
        }
        catch (Exception ex)
        {
            if (version != Volatile.Read(ref _windowLoadVersion)) return;
            StatusHint.Text = $"窗口用量统计失败：{ex.Message}";
            ApplyWindowCards(QuotaWindowCardVm.BuildSkeletonCards(inputs, nowMs, "本地会话统计暂不可用"));
        }
    }

    private void ApplyWindowCards(List<QuotaWindowCardVm> cards)
    {
        _allWindowCards = cards;
        if (cards.Count == 0)
        {
            _poolTabs = new List<QuotaPoolTabVm>();
            _selectedPoolKey = null;
            PoolTabsBar.Visibility = Visibility.Collapsed;
            PoolTabsControl.ItemsSource = null;
            EmptyWindowsCard.Visibility = Visibility.Visible;
            WindowCardsList.ItemsSource = null;
            return;
        }

        EmptyWindowsCard.Visibility = Visibility.Collapsed;
        _poolTabs = QuotaWindowCardVm.BuildPoolTabs(cards, _selectedPoolKey);
        _selectedPoolKey = _poolTabs.FirstOrDefault(t => t.IsSelected)?.PoolKey ?? _poolTabs[0].PoolKey;

        PoolTabsControl.ItemsSource = _poolTabs;
        PoolTabsBar.Visibility = _poolTabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FilterVisibleWindowCards();
    }

    private void FilterVisibleWindowCards()
    {
        var visible = string.IsNullOrWhiteSpace(_selectedPoolKey)
            ? _allWindowCards
            : _allWindowCards.Where(c => string.Equals(c.PoolKey, _selectedPoolKey, StringComparison.OrdinalIgnoreCase)).ToList();
        WindowCardsList.ItemsSource = visible;
    }

    internal void SelectPool(string poolKey)
    {
        if (string.IsNullOrWhiteSpace(poolKey)) return;
        _selectedPoolKey = poolKey;
        foreach (var tab in _poolTabs)
            tab.IsSelected = string.Equals(tab.PoolKey, poolKey, StringComparison.OrdinalIgnoreCase);
        FilterVisibleWindowCards();
    }

    internal void SwitchSectionTab(bool showModelsTab)
    {
        TabModelsAndDevice.IsChecked = showModelsTab;
        TabQuotaWindows.IsChecked = !showModelsTab;
        UpdateSectionVisibility();
    }

    private void UpdateSectionVisibility()
    {
        bool showModels = TabModelsAndDevice.IsChecked == true;
        QuotaWindowsPanel.Visibility = showModels ? Visibility.Collapsed : Visibility.Visible;
        ModelsAndDevicePanel.Visibility = showModels ? Visibility.Visible : Visibility.Collapsed;
        TelemetryScopeHint.Visibility = showModels ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSectionTabChanged(object sender, RoutedEventArgs e) => UpdateSectionVisibility();

    private void OnPoolTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string poolKey })
            SelectPool(poolKey);
    }

    private async void OnRefreshQuotaClick(object sender, RoutedEventArgs e)
    {
        if (_isRefreshingQuota) return;
        if (AppServices.QuotaRefresher is null || AppServices.AccountStore is null)
        {
            StatusHint.Text = "配额服务未初始化，暂时无法刷新";
            return;
        }

        _isRefreshingQuota = true;
        RefreshQuotaBtn.IsEnabled = false;
        RefreshQuotaBtn.Content = "刷新中…";
        StatusHint.Text = $"正在主动拉取 {_account.Email} 的最新配额…";
        try
        {
            var outcome = await Task.Run(() => AppServices.QuotaRefresher.RefreshWithAutoRetryAsync(
                _account, acc => Task.Run(() => AppServices.AccountStore.Save(acc))));

            QuotaRefreshed = true;
            LoadAccountView();
            await LoadQuotaWindowsAsync(forceRefreshTelemetry: true);
            StatusHint.Text = string.IsNullOrEmpty(outcome.Error)
                ? $"配额已刷新（{DateTime.Now:HH:mm:ss}）"
                : $"刷新完成（提示：{outcome.Error}）";
        }
        catch (Exception ex)
        {
            StatusHint.Text = $"配额刷新失败：{ex.Message}";
        }
        finally
        {
            _isRefreshingQuota = false;
            RefreshQuotaBtn.IsEnabled = true;
            RefreshQuotaBtn.Content = "刷新配额";
        }
    }

    private void RefreshFingerprintText()
    {
        if (_pendingProfile is null)
        {
            FingerprintText.Text = "未绑定独立指纹（切号时保持客户端当前设备指纹）";
            return;
        }
        FingerprintText.Text =
            $"machineId:    {_pendingProfile.MachineId}\n" +
            $"devDeviceId:  {_pendingProfile.DevDeviceId}\n" +
            $"sqmId:        {_pendingProfile.SqmId}";
    }

    private void OnCaptureFingerprint(object sender, RoutedEventArgs e)
    {
        var svc = new DeviceFingerprintService(AppPaths.DataDirectory);
        var captured = svc.Capture();
        if (captured is null)
        {
            StatusHint.Text = "未在本地 Antigravity storage.json 中读取到现有设备指纹";
            return;
        }
        _pendingProfile = captured;
        RefreshFingerprintText();
        StatusHint.Text = "已捕获当前客户端设备指纹，点击「保存修改」后生效";
    }

    private void OnGenerateFingerprint(object sender, RoutedEventArgs e)
    {
        _pendingProfile = DeviceFingerprintService.Generate();
        RefreshFingerprintText();
        StatusHint.Text = "已生成新的独立设备指纹，点击「保存修改」后生效";
    }

    private void OnClearFingerprint(object sender, RoutedEventArgs e)
    {
        _pendingProfile = null;
        RefreshFingerprintText();
        StatusHint.Text = "已清除设备指纹绑定，点击「保存修改」后生效";
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _account.CustomLabel = string.IsNullOrWhiteSpace(LabelBox.Text) ? null : LabelBox.Text.Trim();
        _account.Priority = int.TryParse(PriorityBox.Text.Trim(), out var p) ? Math.Clamp(p, 1, 100) : 50;
        _account.DeviceProfile = _pendingProfile;

        AppServices.AccountStore.Save(_account);
        Saved = true;
        try { DialogResult = true; } catch (InvalidOperationException) { Close(); }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        try { DialogResult = false; } catch (InvalidOperationException) { Close(); }
    }

    private void OnTitleDrag(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { /* ignore */ }
    }

    private sealed record ModelRowItem(string Name, int Percentage, string PctText, string BarColor, string ResetText);
}
