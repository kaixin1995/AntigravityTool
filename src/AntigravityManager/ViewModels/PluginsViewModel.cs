using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common.Tools;

namespace AntigravityManager.App.ViewModels;

public sealed class ToolPluginCardVm
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Description { get; init; } = "";
    public string Category { get; init; } = "";
    public Brush AccentBrush { get; init; } = Brushes.MediumSlateBlue;
    public Brush AccentSoftBrush { get; init; } = Brushes.Transparent;
    public Geometry IconGeometry { get; init; } = Geometry.Empty;
    public bool IsInstalled { get; init; }
    public bool IsDefaultCore { get; init; }
    public bool IsCustom { get; init; }
    public bool HasLocalData { get; init; }
    public IReadOnlyList<string> CapabilityBadges { get; init; } = Array.Empty<string>();
    public string StatusSummary { get; init; } = "";
}

public partial class PluginsViewModel : ObservableObject, IDisposable
{
    private readonly Action? _pluginsChangedHandler;
    private int _disposed;

    [ObservableProperty] private string _searchKeyword = "";
    [ObservableProperty] private int _installedCount;
    [ObservableProperty] private int _catalogCount;
    [ObservableProperty] private bool _showCustomToolForm;
    [ObservableProperty] private bool _hasInstalledPlugins;
    [ObservableProperty] private bool _hasAvailablePlugins;

    // 自定义工具表单
    [ObservableProperty] private string _customName = "";
    [ObservableProperty] private string _customExePath = "";
    [ObservableProperty] private bool _customIsCli;
    [ObservableProperty] private string _customProbeDomain = "";
    [ObservableProperty] private string _customApiDomains = "";

    public ObservableCollection<ToolPluginCardVm> InstalledPlugins { get; } = new();
    public ObservableCollection<ToolPluginCardVm> AvailablePlugins { get; } = new();

    public event Action<string>? Toast;

    public PluginsViewModel()
    {
        _pluginsChangedHandler = () => Application.Current?.Dispatcher.BeginInvoke(Refresh);
        AppServices.PluginsChanged += _pluginsChangedHandler;
        Refresh();
    }

    partial void OnSearchKeywordChanged(string value) => Refresh();

    [RelayCommand]
    public void Refresh()
    {
        var all = ToolPluginRegistry.GetAllAvailableManifests(AppServices.Config);
        var installedSet = new HashSet<string>(
            AppServices.GetInstalledTools().Select(m => m.Id),
            StringComparer.OrdinalIgnoreCase);

        var query = (SearchKeyword ?? "").Trim();

        InstalledPlugins.Clear();
        AvailablePlugins.Clear();

        foreach (var m in all)
        {
            bool isInstalled = installedSet.Contains(m.Id);
            if (!string.IsNullOrEmpty(query))
            {
                bool hit = m.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || m.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || m.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || m.Category.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }

            var card = BuildCard(m, isInstalled);
            if (isInstalled)
                InstalledPlugins.Add(card);
            else
                AvailablePlugins.Add(card);
        }

        InstalledCount = installedSet.Count;
        CatalogCount = all.Count;
        HasInstalledPlugins = InstalledPlugins.Count > 0;
        HasAvailablePlugins = AvailablePlugins.Count > 0;
    }

    [RelayCommand]
    private void InstallPlugin(ToolPluginCardVm? card)
    {
        if (card is null) return;
        if (AppServices.InstallToolPlugin(card.Id))
        {
            Refresh();
            Toast?.Invoke($"已安装「{card.Name}」插件，代理规则、快速启动与连接监控已自动挂载");
        }
    }

    [RelayCommand]
    private void UninstallPlugin(ToolPluginCardVm? card)
    {
        if (card is null) return;

        var res = MessageBox.Show(
            $"确定要卸载「{card.Name}」插件吗？\n\n" +
            $"· 点击「是」：卸载插件并保留其独立配置目录（下次重新安装可直接恢复）\n" +
            $"· 点击「否」：彻底卸载并删除 data/tools/{card.Id}/ 本地配置数据\n" +
            $"· 点击「取消」：暂不卸载",
            $"卸载 {card.Name} 插件",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Cancel) return;
        bool deleteData = res == MessageBoxResult.No;

        if (AppServices.UninstallToolPlugin(card.Id, deleteData))
        {
            Refresh();
            Toast?.Invoke(deleteData
                ? $"已彻底卸载「{card.Name}」并清理独立配置目录"
                : $"已卸载「{card.Name}」（已保留独立配置，随时可一键重装）");
        }
    }

    [RelayCommand]
    private void OpenPluginDataFolder(ToolPluginCardVm? card)
    {
        if (card is null || AppServices.ToolPlugins is null) return;
        try
        {
            var dir = AppServices.ToolPlugins.GetToolDirectory(card.Id);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"打开插件目录失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void ToggleCustomToolForm()
    {
        ShowCustomToolForm = !ShowCustomToolForm;
    }

    [RelayCommand]
    private void BrowseCustomExe()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择自定义 AI 工具可执行文件",
            Filter = "可执行文件 (*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        CustomExePath = dlg.FileName;
        if (string.IsNullOrWhiteSpace(CustomName))
            CustomName = Path.GetFileNameWithoutExtension(dlg.FileName);
    }

    [RelayCommand]
    private void AddCustomTool()
    {
        var name = (CustomName ?? "").Trim();
        var exe = (CustomExePath ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(name))
        {
            Toast?.Invoke("请填写工具名称");
            return;
        }
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            Toast?.Invoke("请选择一个真实存在的可执行文件路径");
            return;
        }

        var domains = (CustomApiDomains ?? "")
            .Split(new[] { ',', '，', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var custom = new CustomToolPluginConfig
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            ExecutablePath = exe,
            IsCli = CustomIsCli,
            ProbeDomain = string.IsNullOrWhiteSpace(CustomProbeDomain) ? null : CustomProbeDomain.Trim(),
            ApiDomainSuffixes = domains,
            ProxyEnabled = true,
        };

        AppServices.AddCustomToolPlugin(custom);
        CustomName = "";
        CustomExePath = "";
        CustomIsCli = false;
        CustomProbeDomain = "";
        CustomApiDomains = "";
        ShowCustomToolForm = false;
        Refresh();
        Toast?.Invoke($"已添加并激活自定义插件「{name}」");
    }

    [RelayCommand]
    private void RestoreDefaultPlugins()
    {
        var confirm = MessageBox.Show(
            "恢复默认插件组合（仅保留 Antigravity 与 Claude Code，并卸载其余可选插件）？\n保留各插件的本地配置目录，不会丢失已保存数据。",
            "恢复默认插件组合",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        foreach (var installed in AppServices.GetInstalledTools().ToList())
        {
            if (!ToolPluginRegistry.DefaultInstalledIds.Contains(installed.Id, StringComparer.OrdinalIgnoreCase))
                AppServices.UninstallToolPlugin(installed.Id, deleteLocalData: false);
        }
        foreach (var defId in ToolPluginRegistry.DefaultInstalledIds)
        {
            if (!ToolPluginRegistry.IsInstalled(AppServices.Config, defId))
                AppServices.InstallToolPlugin(defId);
        }
        Refresh();
        Toast?.Invoke("已恢复默认双主力插件组合（Antigravity + Claude Code）");
    }

    private static ToolPluginCardVm BuildCard(ToolManifest m, bool isInstalled)
    {
        var badges = new List<string>();
        if (m.HasCapability(ToolCapabilities.TransparentProxy)) badges.Add("进程代理");
        if (m.HasCapability(ToolCapabilities.ConnectionMonitor)) badges.Add("连接监控");
        if (m.ExitProbe is not null) badges.Add("出口探测");
        if (m.HasCapability(ToolCapabilities.AccountManagement)) badges.Add("账号/配置");
        if (m.HasCapability(ToolCapabilities.Enhancement)) badges.Add("功能增强");
        if (m.HasCapability(ToolCapabilities.UsageStats)) badges.Add("用量统计");

        var accent = ParseFrozenBrush(m.AccentColor, "#7C6CFF");
        var softHex = m.AccentColor.StartsWith('#') && m.AccentColor.Length == 7 ? "#22" + m.AccentColor[1..] : "#227C6CFF";
        var soft = ParseFrozenBrush(softHex, "#227C6CFF");
        var geo = ParseFrozenGeometry(m.IconGeometryData);

        var summary = isInstalled
            ? $"已挂载 · {m.Targets.Count} 个客户端目标 · 配置目录 data/tools/{m.Id}/"
            : $"{m.Category} · 包含 {m.Targets.Count} 个客户端目标（安装后即生效）";

        return new ToolPluginCardVm
        {
            Id = m.Id,
            Name = m.Name,
            Subtitle = m.Subtitle,
            Description = m.Description,
            Category = m.Category,
            AccentBrush = accent,
            AccentSoftBrush = soft,
            IconGeometry = geo,
            IsInstalled = isInstalled,
            IsDefaultCore = m.DefaultInstalled,
            IsCustom = m.IsCustom,
            HasLocalData = AppServices.ToolPlugins?.HasLocalData(m.Id) == true,
            CapabilityBadges = badges,
            StatusSummary = summary,
        };
    }

    private static Brush ParseFrozenBrush(string hex, string fallbackHex)
    {
        try
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex)!;
            b.Freeze();
            return b;
        }
        catch
        {
            var f = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(fallbackHex)!;
            f.Freeze();
            return f;
        }
    }

    private static Geometry ParseFrozenGeometry(string data)
    {
        try
        {
            var g = Geometry.Parse(data);
            if (g.CanFreeze) g.Freeze();
            return g;
        }
        catch
        {
            return Geometry.Empty;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_pluginsChangedHandler is not null)
            AppServices.PluginsChanged -= _pluginsChangedHandler;
    }
}
