using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Core.Common.Utils;
using WinForms = System.Windows.Forms;

namespace AntigravityManager.App.Services;

/// <summary>系统托盘（WinForms NotifyIcon）：显示/快速启停代理/快速切号/退出。</summary>
public sealed class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly Window _mainWindow;
    private readonly Func<List<(string Email, string Label)>> _accountProvider;
    private readonly Func<int, Task> _quickSwitch;

    public TrayService(Window mainWindow,
        Func<bool> isProxyRunning,
        Action toggleProxy,
        Func<List<(string Email, string Label)>> accountProvider,
        Func<int, Task> quickSwitch)
    {
        _mainWindow = mainWindow;
        _accountProvider = accountProvider;
        _quickSwitch = quickSwitch;

        _icon = new WinForms.NotifyIcon
        {
            Text = "Antigravity Account Manager",
            Visible = true,
        };
        _icon.Icon = TryExtractIcon();
        _icon.DoubleClick += (_, _) => ShowMain();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowMain());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        var proxyItem = new WinForms.ToolStripMenuItem("启动 / 停止进程代理");
        proxyItem.Click += (_, _) => toggleProxy();
        menu.Items.Add(proxyItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        var accountsMenu = new WinForms.ToolStripMenuItem("快速切号（agy CLI）");
        accountsMenu.DropDownItems.Add("（启动后自动加载账号）", null, (_, _) => { });
        menu.Items.Add(accountsMenu);
        _accountsMenu = accountsMenu;
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());

        _icon.ContextMenuStrip = menu;
        _proxyItem = proxyItem;
    }

    private readonly WinForms.ToolStripMenuItem _accountsMenu;
    private readonly WinForms.ToolStripMenuItem _proxyItem;
    public event Action? ExitRequested;

    public void RefreshAccounts(List<(string Email, string Label)> accounts)
    {
        _accountsMenu.DropDownItems.Clear();
        int idx = 1;
        foreach (var (email, label) in accounts.Take(9))
        {
            var captured = idx;
            var text = $"{idx}. {label} ({email})";
            _accountsMenu.DropDownItems.Add(text, null, async (_, _) => await _quickSwitch(captured - 1));
            idx++;
        }
        if (idx == 1)
            _accountsMenu.DropDownItems.Add("（暂无账号）", null, (_, _) => { });
    }

    public void UpdateProxyText(bool running)
        => _proxyItem.Text = running ? "停止进程代理" : "启动进程代理";

    private void ShowMain()
    {
        _mainWindow.Show();
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private static System.Drawing.Icon? TryExtractIcon()
    {
        try
        {
            var exe = System.Reflection.Assembly.GetEntryAssembly()?.Location;
            return exe is null ? null : System.Drawing.Icon.ExtractAssociatedIcon(exe);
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
