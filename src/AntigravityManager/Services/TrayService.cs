using System.Windows;
using Core.Common.Logging;
using Core.Enhancement;
using WinForms = System.Windows.Forms;

namespace AntigravityManager.App.Services;

/// <summary>
/// 系统托盘（WinForms NotifyIcon）：
/// 使用嵌入资源 app.ico（多尺寸官方图标），退出时完整释放 NotifyIcon / ContextMenuStrip / GDI Icon 句柄，绝不留残留。
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly System.Drawing.Icon? _ownedIcon;
    private readonly Window _mainWindow;
    private readonly Func<string, Task> _quickSwitchById;
    private readonly WinForms.ToolStripMenuItem _accountsMenu;
    private readonly WinForms.ToolStripMenuItem _proxyItem;
    private readonly WinForms.ToolStripMenuItem _enhancementItem;
    private int _disposed;
    private int _balloonShown;
    private int _lastBalloonMode; // 0 = 最小化提示；1 = 增强端口丢失恢复提示

    public event Action? ExitRequested;
    public event Action? EnhancementRecoveryRequested;

    public TrayService(
        Window mainWindow,
        Action toggleProxy,
        Action refreshAllQuotas,
        Func<string, Task> quickSwitchById,
        Action? reinjectEnhancement = null)
    {
        _mainWindow = mainWindow;
        _quickSwitchById = quickSwitchById;

        _ownedIcon = LoadTrayIcon();
        _icon = new WinForms.NotifyIcon
        {
            Text = "Antigravity Account Manager",
            Icon = _ownedIcon ?? System.Drawing.SystemIcons.Application,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowMain();
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            ShowMain();
            if (Volatile.Read(ref _lastBalloonMode) == 1)
                _mainWindow.Dispatcher.BeginInvoke(() => EnhancementRecoveryRequested?.Invoke());
        };

        _menu = new WinForms.ContextMenuStrip();
        _menu.Items.Add("显示主窗口", null, (_, _) => ShowMain());
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _proxyItem = new WinForms.ToolStripMenuItem("启动进程代理");
        _proxyItem.Click += (_, _) =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { toggleProxy(); }
            catch (Exception ex) { AppLog.Error($"托盘切换代理异常：{ex.Message}", ex); }
        };
        _menu.Items.Add(_proxyItem);

        _enhancementItem = new WinForms.ToolStripMenuItem("Antigravity 增强：等待连接（点击重注入）");
        _enhancementItem.Click += (_, _) =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                if (reinjectEnhancement is not null) reinjectEnhancement();
                else ShowMain();
            }
            catch (Exception ex) { AppLog.Error($"托盘重注入增强异常：{ex.Message}", ex); }
        };
        _menu.Items.Add(_enhancementItem);

        var refreshItem = new WinForms.ToolStripMenuItem("立即刷新全部配额");
        refreshItem.Click += (_, _) =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { refreshAllQuotas(); }
            catch (Exception ex) { AppLog.Error($"托盘刷新配额异常：{ex.Message}", ex); }
        };
        _menu.Items.Add(refreshItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _accountsMenu = new WinForms.ToolStripMenuItem("快速切号（全端同步）");
        _accountsMenu.DropDownItems.Add("（暂无账号）", null, (_, _) => { });
        _menu.Items.Add(_accountsMenu);
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _menu.Items.Add("退出", null, (_, _) =>
        {
            // 先让菜单闭合再通过 Dispatcher 异步触发退出，避免在 Click 回调内直接 Dispose 菜单引发假死
            try { _menu.Close(); } catch { }
            _mainWindow.Dispatcher.BeginInvoke(() => ExitRequested?.Invoke());
        });

        _icon.ContextMenuStrip = _menu;
    }

    /// <summary>首次点击关闭按钮最小化到托盘时弹出一次轻量提示，避免用户误以为程序已退出。</summary>
    public void ShowMinimizedHintOnce()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _balloonShown, 1) != 0) return;
        Interlocked.Exchange(ref _lastBalloonMode, 0);
        try
        {
            _icon.ShowBalloonTip(
                2200,
                "Antigravity Account Manager",
                "已最小化到系统托盘，后台自动刷新与进程代理继续运行；双击图标恢复窗口，右键可彻底退出。",
                WinForms.ToolTipIcon.Info);
        }
        catch { /* ignore */ }
    }

    /// <summary>客户端在运行中自更新重启丢失调试端口时弹出托盘提示，点击气泡可直接打开功能增强页。</summary>
    public void ShowEnhancementPortLostHint()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Interlocked.Exchange(ref _lastBalloonMode, 1);
        try
        {
            _icon.ShowBalloonTip(
                4500,
                "Antigravity 增强已暂停（客户端刚更新或重启）",
                "客户端自重启后未带调试端口。点击此通知或侧栏「桌面版」可一键重挂恢复。",
                WinForms.ToolTipIcon.Warning);
        }
        catch { /* ignore */ }
    }

    public void RefreshAccounts(IReadOnlyList<(string Id, string Email, string Label)> accounts)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _accountsMenu.DropDownItems.Clear();
            int idx = 1;
            foreach (var (id, email, label) in accounts.Take(9))
            {
                var capturedId = id;
                var text = $"{idx}. {label} ({email})";
                _accountsMenu.DropDownItems.Add(text, null, async (_, _) =>
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    try { await _quickSwitchById(capturedId); }
                    catch (Exception ex) { AppLog.Error($"托盘快速切号异常：{ex.Message}", ex); }
                });
                idx++;
            }
            if (idx == 1)
                _accountsMenu.DropDownItems.Add("（暂无账号）", null, (_, _) => { });
        }
        catch (ObjectDisposedException) { /* 退出竞态忽略 */ }
    }

    public void UpdateProxyState(Core.Proxy.Controller.ProxyState state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _proxyItem.Text = state switch
            {
                Core.Proxy.Controller.ProxyState.Started => "停止进程代理",
                Core.Proxy.Controller.ProxyState.Reconnecting => "停止进程代理（重连中…）",
                _ => "启动进程代理",
            };
            _icon.Text = state switch
            {
                Core.Proxy.Controller.ProxyState.Started => "Antigravity Manager · 代理运行中",
                Core.Proxy.Controller.ProxyState.Reconnecting => "Antigravity Manager · 代理重连中…",
                _ => "Antigravity Manager",
            };
        }
        catch (ObjectDisposedException) { }
    }

    public void UpdateProxyText(bool running)
        => UpdateProxyState(running ? Core.Proxy.Controller.ProxyState.Started : Core.Proxy.Controller.ProxyState.Stopped);

    public void UpdateEnhancementState(EnhancementStatus status)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _enhancementItem.Text = status.State switch
            {
                EnhancementConnectionState.Connected => $"Antigravity 增强：已连接 {status.ConnectedWindows} 窗口（点此重注入）",
                EnhancementConnectionState.Incompatible => "Antigravity 增强：不兼容（点此查看/重试）",
                EnhancementConnectionState.WaitingForClient => "Antigravity 增强：等待主窗口",
                EnhancementConnectionState.MissingDebugPort => "Antigravity 增强：等待带调试端口启动",
                _ => "Antigravity 增强：已关闭",
            };
        }
        catch (ObjectDisposedException) { }
    }

    private void ShowMain()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _mainWindow.Dispatcher.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            // 短暂 Topmost 脉冲确保窗口从托盘还原时可靠置顶
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
            _mainWindow.Activate();
        });
    }

    /// <summary>
    /// 优先直接从嵌入的 WPF 资源 pack://application:,,,/AntigravityManager;component/app.ico 加载 32x32 清晰托盘图标，
    /// 单文件发布下 100% 稳定，回退到 ExtractAssociatedIcon。
    /// </summary>
    private static System.Drawing.Icon? LoadTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/AntigravityManager;component/app.ico", UriKind.Absolute);
            var res = Application.GetResourceStream(uri);
            if (res?.Stream is not null)
            {
                using var stream = res.Stream;
                return new System.Drawing.Icon(stream, new System.Drawing.Size(32, 32));
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"从资源流加载托盘图标失败，尝试回退：{ex.Message}");
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return System.Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch { /* ignore */ }

        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ExitRequested = null;
        EnhancementRecoveryRequested = null;
        try { _icon.Visible = false; } catch { }
        try { _icon.ContextMenuStrip = null; } catch { }
        try { _menu.Close(); } catch { }
        try { _menu.Dispose(); } catch { }
        try { _icon.Dispose(); } catch { }
        try { _ownedIcon?.Dispose(); } catch { }
    }
}
