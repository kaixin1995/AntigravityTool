using System.Windows;
using Core.Common.Logging;
using WinForms = System.Windows.Forms;

namespace AntigravityManager.App.Services;

/// <summary>系统托盘（WinForms NotifyIcon）：显示/快速启停代理/按账号 ID 快速切号/退出。</summary>
public sealed class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly Window _mainWindow;
    private readonly Func<string, Task> _quickSwitchById;
    private readonly WinForms.ToolStripMenuItem _accountsMenu;
    private readonly WinForms.ToolStripMenuItem _proxyItem;

    public event Action? ExitRequested;

    public TrayService(
        Window mainWindow,
        Action toggleProxy,
        Func<string, Task> quickSwitchById)
    {
        _mainWindow = mainWindow;
        _quickSwitchById = quickSwitchById;

        _icon = new WinForms.NotifyIcon
        {
            Text = "Antigravity Account Manager",
            Icon = TryExtractIcon() ?? System.Drawing.SystemIcons.Application,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowMain();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowMain());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        var proxyItem = new WinForms.ToolStripMenuItem("启动进程代理");
        proxyItem.Click += (_, _) =>
        {
            try { toggleProxy(); }
            catch (Exception ex) { AppLog.Error($"托盘切换代理异常：{ex.Message}", ex); }
        };
        menu.Items.Add(proxyItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        var accountsMenu = new WinForms.ToolStripMenuItem("快速切号（agy CLI）");
        accountsMenu.DropDownItems.Add("（暂无账号）", null, (_, _) => { });
        menu.Items.Add(accountsMenu);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());

        _icon.ContextMenuStrip = menu;
        _accountsMenu = accountsMenu;
        _proxyItem = proxyItem;
    }

    public void RefreshAccounts(IReadOnlyList<(string Id, string Email, string Label)> accounts)
    {
        _accountsMenu.DropDownItems.Clear();
        int idx = 1;
        foreach (var (id, email, label) in accounts.Take(9))
        {
            var capturedId = id;
            var text = $"{idx}. {label} ({email})";
            _accountsMenu.DropDownItems.Add(text, null, async (_, _) =>
            {
                try { await _quickSwitchById(capturedId); }
                catch (Exception ex) { AppLog.Error($"托盘快速切号异常：{ex.Message}", ex); }
            });
            idx++;
        }
        if (idx == 1)
            _accountsMenu.DropDownItems.Add("（暂无账号）", null, (_, _) => { });
    }

    public void UpdateProxyText(bool running)
    {
        _proxyItem.Text = running ? "停止进程代理" : "启动进程代理";
        _icon.Text = running ? "Antigravity Manager · 代理运行中" : "Antigravity Manager";
    }

    private void ShowMain()
    {
        _mainWindow.Dispatcher.BeginInvoke(() =>
        {
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        });
    }

    private static System.Drawing.Icon? TryExtractIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return System.Drawing.Icon.ExtractAssociatedIcon(exe);
            return null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
