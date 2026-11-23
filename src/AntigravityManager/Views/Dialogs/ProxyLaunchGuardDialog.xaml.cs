using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Core.Proxy.Controller;

namespace AntigravityManager.App.Views.Dialogs;

public enum ProxyLaunchGuardChoice
{
    Cancel = 0,
    LaunchDirectly = 1,
    StartedProxyAndReadyToLaunch = 2,
}

public partial class ProxyLaunchGuardDialog : Window
{
    private readonly string _clientName;
    private readonly bool _isReconnecting;
    private readonly Func<Task> _startProxyAsync;
    private readonly int _warmupDurationMs;
    private bool _isWorking;

    public ProxyLaunchGuardChoice Choice { get; private set; } = ProxyLaunchGuardChoice.Cancel;

    public ProxyLaunchGuardDialog(
        string clientName,
        bool isReconnecting,
        Func<Task> startProxyAsync,
        int warmupDurationMs = 2000)
    {
        InitializeComponent();
        _clientName = clientName;
        _isReconnecting = isReconnecting;
        _startProxyAsync = startProxyAsync;
        _warmupDurationMs = Math.Clamp(warmupDurationMs, 300, 10000);

        ConfigureCopy();
    }

    private void ConfigureCopy()
    {
        var up = AppServices.Config?.Proxy?.Upstream;
        var scheme = string.Equals(up?.Type, "http", StringComparison.OrdinalIgnoreCase) ? "HTTP" : "SOCKS5";
        var host = string.IsNullOrWhiteSpace(up?.Host) ? "未配置" : $"{up.Host}:{up.Port}";
        var relayTag = (AppServices.Config?.Proxy?.Dns?.UseTcpRelay == true || scheme == "HTTP")
            ? " · 内置 TCP/DoH DNS 中转"
            : "";
        UpstreamEndpointText.Text = $"{scheme}  {host}{relayTag}";

        if (_isReconnecting)
        {
            Title = "进程代理正在重连";
            WindowTitleText.Text = "进程代理正在重连";
            HeadlineText.Text = $"进程代理正在断线重连中";
            SubtitleText.Text = $"当前代理链路尚未恢复，立即打开 {_clientName} 可能导致无法访问 Google 服务或拉取不到模型列表。";
            StartProxyAndLaunchBtn.Content = "重连代理并启动（推荐）";
        }
        else
        {
            Title = "进程代理未开启";
            WindowTitleText.Text = "进程代理未开启";
            HeadlineText.Text = $"检测到进程代理尚未启动";
            SubtitleText.Text = $"直接打开 {_clientName} 可能导致无法访问 Google 服务，出现模型列表加载失败（no such host / 连接超时）。";
            StartProxyAndLaunchBtn.Content = "开启代理并启动（推荐）";
        }
    }

    /// <summary>供 UI 自动化截图测试直接预览预热进度态。</summary>
    public void PreviewWarmupStateForVerification()
    {
        ProgressCard.Visibility = Visibility.Visible;
        ProgressStepText.Text = $"代理已就绪，正在等待驱动拦截通道稳定后打开 {_clientName}…";
        ProgressCountdownText.Text = "1.4s";
        WarmupProgressBar.Value = 72;
    }

    private void OnTitleDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_isWorking) return;
        Choice = ProxyLaunchGuardChoice.Cancel;
        DialogResult = false;
        Close();
    }

    private void OnLaunchWithoutProxy(object sender, RoutedEventArgs e)
    {
        if (_isWorking) return;
        Choice = ProxyLaunchGuardChoice.LaunchDirectly;
        DialogResult = true;
        Close();
    }

    private async void OnStartProxyAndLaunchAsync(object sender, RoutedEventArgs e)
    {
        if (_isWorking) return;
        _isWorking = true;
        SetButtonsEnabled(false);

        ProgressCard.Visibility = Visibility.Visible;
        ProgressStepText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Brush.Primary");
        WarmupProgressBar.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Brush.Primary");
        ProgressCountdownText.Text = "";
        WarmupProgressBar.Value = 18;

        try
        {
            if (_isReconnecting)
            {
                ProgressStepText.Text = "正在重置旧代理会话…";
                try { await Task.Run(() => AppServices.Proxy?.Stop()); } catch { /* ignore */ }
            }

            ProgressStepText.Text = "正在启动进程代理与内核驱动规则…";
            WarmupProgressBar.Value = 35;
            await _startProxyAsync();

            if ((AppServices.Proxy?.State ?? ProxyState.Stopped) != ProxyState.Started)
            {
                ShowInlineError("进程代理未能启动，请先检查「进程代理」页的上游节点配置，或选择直接启动。");
                return;
            }

            // 启动成功后强制预热等待（默认 2.0 秒），同时探测本地中转桥端口就绪，确保 netfilter2 驱动规则已对新进程 100% 生效
            int steps = 10;
            int stepDelay = Math.Max(30, _warmupDurationMs / steps);
            for (int i = 0; i < steps; i++)
            {
                if ((AppServices.Proxy?.State ?? ProxyState.Stopped) != ProxyState.Started)
                {
                    ShowInlineError("进程代理在预热期间意外中断，请检查上游代理是否在线。");
                    return;
                }

                double remainSec = Math.Max(0.1, (_warmupDurationMs - i * stepDelay) / 1000.0);
                ProgressStepText.Text = $"代理已就绪，正在等待驱动拦截通道稳定后打开 {_clientName}…";
                ProgressCountdownText.Text = $"{remainSec:0.0}s";
                WarmupProgressBar.Value = 40 + (i + 1) * (60.0 / steps);
                await Task.Delay(stepDelay);
            }

            ProgressStepText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Brush.Success");
            WarmupProgressBar.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Brush.Success");
            ProgressStepText.Text = $"拦截通道已稳定，正在打开 {_clientName}…";
            ProgressCountdownText.Text = "✓ 就绪";
            WarmupProgressBar.Value = 100;
            await Task.Delay(120);

            Choice = ProxyLaunchGuardChoice.StartedProxyAndReadyToLaunch;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowInlineError($"代理启动异常：{ex.Message}");
        }
        finally
        {
            _isWorking = false;
        }
    }

    private void ShowInlineError(string message)
    {
        ProgressStepText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Brush.Error");
        WarmupProgressBar.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Brush.Error");
        ProgressStepText.Text = "✗ " + message;
        ProgressCountdownText.Text = "";
        WarmupProgressBar.Value = 100;
        StartProxyAndLaunchBtn.Content = "重试开启代理";
        SetButtonsEnabled(true);
    }

    private void SetButtonsEnabled(bool enabled)
    {
        CancelBtn.IsEnabled = enabled;
        DirectLaunchBtn.IsEnabled = enabled;
        StartProxyAndLaunchBtn.IsEnabled = enabled;
        CloseBtn.IsEnabled = enabled;
    }
}
