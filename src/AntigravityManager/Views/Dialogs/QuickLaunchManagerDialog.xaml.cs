using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Core.Common.Config;
using Core.Common.Discovery;
using Microsoft.Win32;

namespace AntigravityManager.App.Views.Dialogs;

public partial class QuickLaunchManagerDialog : Window
{
    private static readonly string[] PresetPalette =
    {
        "#38BDF8", "#60A5FA", "#2DD4BF", "#F472B6", "#A78BFA", "#F59E0B", "#FB7185", "#10A37F",
    };

    private sealed class EditableBrandVm : INotifyPropertyChanged
    {
        private string _name = "";
        private string _accentColor = "#38BDF8";
        private bool _visible = true;

        public string Id { get; set; } = "";
        public bool IsBuiltin { get; set; }
        public ObservableCollection<EditableItemVm> Items { get; } = new();

        public string Name
        {
            get => _name;
            set { if (_name != value) { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(SummaryText)); } }
        }

        public string AccentColor
        {
            get => _accentColor;
            set { if (_accentColor != value) { _accentColor = value; OnPropertyChanged(); OnPropertyChanged(nameof(AccentBrush)); } }
        }

        public bool Visible
        {
            get => _visible;
            set { if (_visible != value) { _visible = value; OnPropertyChanged(); OnPropertyChanged(nameof(SummaryText)); } }
        }

        public Brush AccentBrush => CreateBrushSafe(AccentColor);
        public string SummaryText => $"{Items.Count} 个启动项 · {(Visible ? "侧栏显示" : "已隐藏")}{(IsBuiltin ? " · 内置" : "")}";

        public void NotifySummary() => OnPropertyChanged(nameof(SummaryText));

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? prop = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    private sealed class EditableItemVm : INotifyPropertyChanged
    {
        private string _label = "桌面版";
        private string _executablePath = "";
        private bool _isCli;
        private bool _enableProxyGuard = true;
        private bool _autoAddProxyRule = true;

        public string Id { get; set; } = "";
        public string? BuiltinTargetKey { get; set; }
        public string? ExtraArguments { get; set; }
        public bool IsCustomItem => string.IsNullOrWhiteSpace(BuiltinTargetKey);
        public string PathPlaceholder => IsCustomItem
            ? "点击右侧浏览选择 .exe / .cmd 路径…"
            : "留空自动探测本机路径（也可手动指定覆写）";

        public string Label
        {
            get => _label;
            set { if (_label != value) { _label = value; OnPropertyChanged(); } }
        }

        public string ExecutablePath
        {
            get => _executablePath;
            set { if (_executablePath != value) { _executablePath = value; OnPropertyChanged(); } }
        }

        public bool IsCli
        {
            get => _isCli;
            set { if (_isCli != value) { _isCli = value; OnPropertyChanged(); } }
        }

        public bool EnableProxyGuard
        {
            get => _enableProxyGuard;
            set { if (_enableProxyGuard != value) { _enableProxyGuard = value; OnPropertyChanged(); } }
        }

        public bool AutoAddProxyRule
        {
            get => _autoAddProxyRule;
            set { if (_autoAddProxyRule != value) { _autoAddProxyRule = value; OnPropertyChanged(); } }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? prop = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    private sealed class DiscoveredCandidateVm : INotifyPropertyChanged
    {
        private bool _isSelected;
        public required DiscoveredBrandCandidate Candidate { get; init; }
        public Brush AccentBrush => CreateBrushSafe(Candidate.AccentColor);
        public string DisplayText => $"{Candidate.Name}（{string.Join(" / ", Candidate.Items.Select(i => i.Label))} · {Candidate.SourceHint}）";

        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); } }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<EditableBrandVm> _brands = new();
    private readonly ObservableCollection<DiscoveredCandidateVm> _discovered = new();
    private EditableBrandVm? _selectedBrand;
    private bool _syncingEditor;

    public QuickLaunchConfig? ResultConfig { get; private set; }

    public QuickLaunchManagerDialog(QuickLaunchConfig initial)
    {
        InitializeComponent();
        LoadFromConfig(initial);
        BrandsListBox.ItemsSource = _brands;
        DiscoveredItemsList.ItemsSource = _discovered;
        if (_brands.Count > 0)
            BrandsListBox.SelectedIndex = 0;
    }

    private void LoadFromConfig(QuickLaunchConfig cfg)
    {
        _brands.Clear();
        var list = cfg.Brands is { Count: > 0 } ? cfg.Brands : QuickLaunchConfig.BuildDefaultBrands();
        foreach (var b in list)
        {
            var bvm = new EditableBrandVm
            {
                Id = string.IsNullOrWhiteSpace(b.Id) ? Guid.NewGuid().ToString("N")[..10] : b.Id,
                Name = b.Name,
                AccentColor = string.IsNullOrWhiteSpace(b.AccentColor) ? "#38BDF8" : b.AccentColor,
                Visible = b.Visible,
                IsBuiltin = b.IsBuiltin,
            };
            if (b.Items is not null)
            {
                foreach (var it in b.Items)
                {
                    bvm.Items.Add(new EditableItemVm
                    {
                        Id = string.IsNullOrWhiteSpace(it.Id) ? Guid.NewGuid().ToString("N")[..10] : it.Id,
                        Label = it.Label,
                        ExecutablePath = it.ExecutablePath ?? "",
                        IsCli = it.IsCli,
                        EnableProxyGuard = it.EnableProxyGuard,
                        AutoAddProxyRule = it.AutoAddProxyRule,
                        ExtraArguments = it.ExtraArguments,
                        BuiltinTargetKey = it.BuiltinTargetKey,
                    });
                }
            }
            _brands.Add(bvm);
        }
    }

    private QuickLaunchConfig BuildConfigSnapshot()
    {
        var result = new QuickLaunchConfig();
        foreach (var b in _brands)
        {
            var bc = new QuickLaunchBrandConfig
            {
                Id = string.IsNullOrWhiteSpace(b.Id) ? Guid.NewGuid().ToString("N")[..10] : b.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(b.Name) ? "未命名品牌" : b.Name.Trim(),
                AccentColor = string.IsNullOrWhiteSpace(b.AccentColor) ? "#38BDF8" : b.AccentColor.Trim(),
                Visible = b.Visible,
                IsBuiltin = b.IsBuiltin,
                Items = new List<QuickLaunchItemConfig>(),
            };
            foreach (var it in b.Items)
            {
                bc.Items.Add(new QuickLaunchItemConfig
                {
                    Id = string.IsNullOrWhiteSpace(it.Id) ? Guid.NewGuid().ToString("N")[..10] : it.Id.Trim(),
                    Label = string.IsNullOrWhiteSpace(it.Label) ? "启动" : it.Label.Trim(),
                    ExecutablePath = string.IsNullOrWhiteSpace(it.ExecutablePath) ? null : it.ExecutablePath.Trim(),
                    IsCli = it.IsCli,
                    EnableProxyGuard = it.EnableProxyGuard,
                    AutoAddProxyRule = it.AutoAddProxyRule,
                    ExtraArguments = it.ExtraArguments,
                    BuiltinTargetKey = it.BuiltinTargetKey,
                });
            }
            result.Brands.Add(bc);
        }
        return result;
    }

    private void OnBrandSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedBrand = BrandsListBox.SelectedItem as EditableBrandVm;
        _syncingEditor = true;
        try
        {
            EditorHost.IsEnabled = _selectedBrand is not null;
            if (_selectedBrand is not null)
            {
                BrandNameBox.Text = _selectedBrand.Name;
                BrandColorBox.Text = _selectedBrand.AccentColor;
                BrandVisibleCheck.IsChecked = _selectedBrand.Visible;
                ItemsListControl.ItemsSource = _selectedBrand.Items;
            }
            else
            {
                BrandNameBox.Text = "";
                BrandColorBox.Text = "";
                BrandVisibleCheck.IsChecked = false;
                ItemsListControl.ItemsSource = null;
            }
        }
        finally
        {
            _syncingEditor = false;
        }
    }

    private void OnBrandFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingEditor || _selectedBrand is null) return;
        _selectedBrand.Name = BrandNameBox.Text;
        _selectedBrand.AccentColor = BrandColorBox.Text;
        _selectedBrand.Visible = BrandVisibleCheck.IsChecked == true;
    }

    private void OnAddBrandClick(object sender, RoutedEventArgs e)
    {
        var color = PresetPalette[_brands.Count % PresetPalette.Length];
        var created = new EditableBrandVm
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
            Name = $"自定义品牌 {_brands.Count + 1}",
            AccentColor = color,
            Visible = true,
            IsBuiltin = false,
        };
        created.Items.Add(new EditableItemVm
        {
            Id = "item-" + Guid.NewGuid().ToString("N")[..8],
            Label = "桌面版",
            ExecutablePath = "",
            IsCli = false,
            EnableProxyGuard = true,
            AutoAddProxyRule = true,
        });
        _brands.Add(created);
        BrandsListBox.SelectedItem = created;
        BrandNameBox.Focus();
        BrandNameBox.SelectAll();
    }

    private void OnMoveBrandUpClick(object sender, RoutedEventArgs e)
    {
        int idx = BrandsListBox.SelectedIndex;
        if (idx <= 0) return;
        _brands.Move(idx, idx - 1);
        BrandsListBox.SelectedIndex = idx - 1;
    }

    private void OnMoveBrandDownClick(object sender, RoutedEventArgs e)
    {
        int idx = BrandsListBox.SelectedIndex;
        if (idx < 0 || idx >= _brands.Count - 1) return;
        _brands.Move(idx, idx + 1);
        BrandsListBox.SelectedIndex = idx + 1;
    }

    private void OnDeleteBrandClick(object sender, RoutedEventArgs e)
    {
        if (_selectedBrand is null) return;
        if (_selectedBrand.IsBuiltin)
        {
            MessageBox.Show("内置品牌卡片不可删除，您可以直接取消勾选「在侧栏显示」将其隐藏。",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int idx = BrandsListBox.SelectedIndex;
        _brands.Remove(_selectedBrand);
        if (_brands.Count > 0)
            BrandsListBox.SelectedIndex = Math.Clamp(idx, 0, _brands.Count - 1);
    }

    private void OnAddItemClick(object sender, RoutedEventArgs e)
    {
        if (_selectedBrand is null) return;
        _selectedBrand.Items.Add(new EditableItemVm
        {
            Id = "item-" + Guid.NewGuid().ToString("N")[..8],
            Label = _selectedBrand.Items.Count == 0 ? "桌面版" : "CLI",
            ExecutablePath = "",
            IsCli = _selectedBrand.Items.Count > 0,
            EnableProxyGuard = true,
            AutoAddProxyRule = true,
        });
        _selectedBrand.NotifySummary();
    }

    private void OnBrowseItemPathClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EditableItemVm item }) return;
        var dlg = new OpenFileDialog
        {
            Title = $"选择「{item.Label}」可执行文件",
            Filter = "可执行文件 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true)
            item.ExecutablePath = dlg.FileName;
    }

    private void OnDeleteItemClick(object sender, RoutedEventArgs e)
    {
        if (_selectedBrand is null || sender is not Button { Tag: EditableItemVm item }) return;
        _selectedBrand.Items.Remove(item);
        _selectedBrand.NotifySummary();
    }

    private async void OnAutoScanClick(object sender, RoutedEventArgs e)
    {
        AutoScanBtn.IsEnabled = false;
        AutoScanBtn.Content = "正在扫描…";
        try
        {
            var snapshotCfg = new AppConfig { QuickLaunch = BuildConfigSnapshot() };
            var found = await Task.Run(() => AiBrandCatalogService.ScanDiscoverableBrands(snapshotCfg));

            _discovered.Clear();
            foreach (var c in found.Where(x => !x.AlreadyConfigured))
                _discovered.Add(new DiscoveredCandidateVm { Candidate = c, IsSelected = true });

            if (_discovered.Count > 0)
            {
                DiscoveredTitleText.Text = $"发现 {_discovered.Count} 个本机已安装的新 AI 品牌，勾选后可一键添加为快速启动小卡片：";
                DiscoveredPanel.Visibility = Visibility.Visible;
            }
            else
            {
                DiscoveredPanel.Visibility = Visibility.Collapsed;
                string extra = found.Count > 0 ? $"（已扫描到 {found.Count} 个扩展品牌，均已在当前列表中）" : "（未扫描到内置目录外的其他已安装 AI 工具，可点左侧「＋ 新增品牌」手动添加）";
                MessageBox.Show($"扫描完成{extra}", "自动扫描本机 AI 品牌", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            AutoScanBtn.Content = "自动扫描本机 AI 品牌";
            AutoScanBtn.IsEnabled = true;
        }
    }

    private void OnImportDiscoveredClick(object sender, RoutedEventArgs e)
    {
        var selected = _discovered.Where(d => d.IsSelected).ToList();
        if (selected.Count == 0) return;

        EditableBrandVm? lastAdded = null;
        foreach (var cand in selected)
        {
            var cfg = AiBrandCatalogService.ToBrandConfig(cand.Candidate);
            var bvm = new EditableBrandVm
            {
                Id = cfg.Id,
                Name = cfg.Name,
                AccentColor = cfg.AccentColor,
                Visible = true,
                IsBuiltin = false,
            };
            foreach (var it in cfg.Items)
            {
                bvm.Items.Add(new EditableItemVm
                {
                    Id = it.Id,
                    Label = it.Label,
                    ExecutablePath = it.ExecutablePath ?? "",
                    IsCli = it.IsCli,
                    EnableProxyGuard = it.EnableProxyGuard,
                    AutoAddProxyRule = it.AutoAddProxyRule,
                });
            }
            _brands.Add(bvm);
            lastAdded = bvm;
        }

        DiscoveredPanel.Visibility = Visibility.Collapsed;
        _discovered.Clear();
        if (lastAdded is not null)
            BrandsListBox.SelectedItem = lastAdded;
    }

    private void OnCloseDiscoveredClick(object sender, RoutedEventArgs e) => DiscoveredPanel.Visibility = Visibility.Collapsed;

    private void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show("确定恢复为默认的 Antigravity / Claude / Codex 三个内置品牌卡片吗？",
            "恢复默认", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        var defaults = new QuickLaunchConfig();
        defaults.EnsureInitialized();
        LoadFromConfig(defaults);
        if (_brands.Count > 0)
            BrandsListBox.SelectedIndex = 0;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        ResultConfig = BuildConfigSnapshot();
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnTitleDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private static Brush CreateBrushSafe(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                var b = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex.Trim())!;
                b.Freeze();
                return b;
            }
        }
        catch { }
        var fallback = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString("#38BDF8")!;
        fallback.Freeze();
        return fallback;
    }
}
