using System.Windows;
using AntigravityManager.App.ViewModels;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Switching;
using Core.Common.Utils;

namespace AntigravityManager.App.Views.Dialogs;

public partial class AccountDetailDialog : Window
{
    private readonly Account _account;
    private DeviceProfile? _pendingProfile;

    public bool Saved { get; private set; }

    public AccountDetailDialog(Account account)
    {
        _account = account;
        _pendingProfile = account.DeviceProfile;
        InitializeComponent();
        LoadAccountView();
    }

    private void LoadAccountView()
    {
        EmailTitle.Text = _account.Email;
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
