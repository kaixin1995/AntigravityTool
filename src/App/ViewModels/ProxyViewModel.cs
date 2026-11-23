using System.Collections.ObjectModel;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common.Config;
using Core.Proxy.Controller;
using Core.Proxy.Rules;
using Core.Proxy.Stats;

namespace AntigravityManager.App.ViewModels;

public partial class ProxyViewModel : ObservableObject
{
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isStarting;
    [ObservableProperty] private string _startButtonText = "启动代理";
    [ObservableProperty] private string _proxyStatusText = "已停止";

    [ObservableProperty] private string _upstreamHost = "127.0.0.1";
    [ObservableProperty] private string _upstreamPortText = "1080";
    [ObservableProperty] private string _upstreamUser = "";
    [ObservableProperty] private string _upstreamPassword = "";
    [ObservableProperty] private bool _showPassword;
    [ObservableProperty] private string _testResult = "";
    [ObservableProperty] private bool _testSucceeded;

    [ObservableProperty] private bool _dnsProxy = true;
    [ObservableProperty] private string _dnsHost = "1.1.1.1";
    [ObservableProperty] private string _dnsPort = "53";
    [ObservableProperty] private bool _filterIntranet = true;
    [ObservableProperty] private bool _filterParent = true;
    [ObservableProperty] private bool _filterIcmp = true;
    [ObservableProperty] private string _icmpDelay = "10";

    [ObservableProperty] private ObservableCollection<RuleSetConfig> _ruleSets = new();
    [ObservableProperty] private RuleSetConfig? _selectedRuleSet;
    [ObservableProperty] private ObservableCollection<RuleRowVm> _rules = new();
    [ObservableProperty] private string _newRulePattern = "";
    [ObservableProperty] private string _newRuleKind = "Handle";

    [ObservableProperty] private string _upSpeedText = "0 B/s";
    [ObservableProperty] private string _downSpeedText = "0 B/s";
    [ObservableProperty] private string _totalUpText = "0 B";
    [ObservableProperty] private string _totalDownText = "0 B";
    [ObservableProperty] private string _trafficText = "↑ 0 B/s   ↓ 0 B/s   （累计 ↑ 0 B  ↓ 0 B）";
    [ObservableProperty] private bool _nativeReady;
    [ObservableProperty] private string _nativeStatusText = "";

    public event Action<string>? Toast;

    public ProxyViewModel()
    {
        if (AppServices.Proxy is not null)
            AppServices.Proxy.StateChanged += OnStateChanged;
        if (AppServices.TrafficStats is not null)
            AppServices.TrafficStats.Sampled += OnTraffic;
    }

    partial void OnSelectedRuleSetChanged(RuleSetConfig? value)
    {
        if (value is null || AppServices.Config is null) return;
        if (AppServices.Config.Proxy.ActiveRuleSetId != value.Id)
        {
            AppServices.Config.Proxy.ActiveRuleSetId = value.Id;
            AppServices.SaveConfig();
        }
        ReloadRulesFor(value);
    }

    private void OnStateChanged(ProxyState s)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IsRunning = s == ProxyState.Started;
            IsStarting = s is ProxyState.Starting or ProxyState.Stopping;
            StartButtonText = s switch
            {
                ProxyState.Started => "停止代理",
                ProxyState.Starting => "启动中…",
                ProxyState.Stopping => "停止中…",
                _ => "启动代理",
            };
            ProxyStatusText = s switch
            {
                ProxyState.Started => "运行中",
                ProxyState.Starting => "启动中",
                ProxyState.Stopping => "停止中",
                _ => "已停止",
            };
        });
    }

    private void OnTraffic(TrafficSample s)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            UpSpeedText = TrafficStatsService.FormatBytes(s.UpBps);
            DownSpeedText = TrafficStatsService.FormatBytes(s.DownBps);
            TotalUpText = TrafficStatsService.FormatBytesStatic(s.TotalUp);
            TotalDownText = TrafficStatsService.FormatBytesStatic(s.TotalDown);
            TrafficText = $"↑ {UpSpeedText}   ↓ {DownSpeedText}   （累计 ↑ {TotalUpText}  ↓ {TotalDownText}）";
        });
    }

    [RelayCommand]
    public void Refresh()
    {
        if (AppServices.Config is null) return;
        var c = AppServices.Config.Proxy;
        UpstreamHost = c.Upstream.Host;
        UpstreamPortText = c.Upstream.Port.ToString();
        UpstreamUser = c.Upstream.Username;
        UpstreamPassword = c.Upstream.Password;
        DnsProxy = c.Dns.DnsProxy;
        DnsHost = c.Dns.DnsHost;
        DnsPort = c.Dns.DnsPort;
        FilterIntranet = c.Filters.Intranet;
        FilterParent = c.Filters.Parent;
        FilterIcmp = c.Filters.Icmp;
        IcmpDelay = c.Filters.IcmpDelayMs.ToString();

        RuleSets = new ObservableCollection<RuleSetConfig>(c.RuleSets);
        SelectedRuleSet = c.RuleSets.FirstOrDefault(r => r.Id == c.ActiveRuleSetId) ?? c.RuleSets.FirstOrDefault();
        ReloadRulesFor(SelectedRuleSet);

        NativeReady = AppServices.NativeBinariesPresent;
        NativeStatusText = NativeReady
            ? $"原生组件已就绪（{Core.Common.Utils.AppPaths.NativeBinDirectory}）"
            : "缺少原生组件：请将 netch 的 Redirector.bin / nfapi.dll / nfdriver.sys 放入程序目录 bin\\";
        if (AppServices.Proxy is not null)
            OnStateChanged(AppServices.Proxy.State);
    }

    private void ReloadRulesFor(RuleSetConfig? active)
    {
        Rules = new ObservableCollection<RuleRowVm>(
            (active?.Handle ?? new()).Select(h => new RuleRowVm(h, "Handle"))
                .Concat((active?.Bypass ?? new()).Select(b => new RuleRowVm(b, "Bypass"))));
    }

    [RelayCommand]
    private void AddRule()
    {
        var active = SelectedRuleSet;
        if (active is null) return;
        var pattern = NewRulePattern.Trim();
        var check = RuleValidator.ValidatePattern(pattern);
        if (!check.Valid)
        {
            Toast?.Invoke($"规则语法无效：{check.Error}");
            return;
        }
        var targetList = string.Equals(NewRuleKind, "Bypass", StringComparison.OrdinalIgnoreCase)
            ? active.Bypass : active.Handle;
        if (!targetList.Contains(pattern))
        {
            targetList.Add(pattern);
            AppServices.SaveConfig();
            ReloadRulesFor(active);
            NewRulePattern = "";
            Toast?.Invoke($"已添加 {NewRuleKind} 规则");
        }
    }

    [RelayCommand]
    private void RemoveRule(RuleRowVm? row)
    {
        var active = SelectedRuleSet;
        if (active is null || row is null) return;
        if (row.Kind == "Bypass") active.Bypass.Remove(row.Pattern);
        else active.Handle.Remove(row.Pattern);
        AppServices.SaveConfig();
        ReloadRulesFor(active);
        Toast?.Invoke("已移除规则");
    }

    [RelayCommand]
    private void SaveSettings()
    {
        SaveFromUi();
        Toast?.Invoke("代理配置已保存");
    }

    private void SaveFromUi()
    {
        var c = AppServices.Config.Proxy;
        c.Upstream.Host = UpstreamHost.Trim();
        c.Upstream.Port = int.TryParse(UpstreamPortText, out var p) && p is > 0 and < 65536 ? p : 1080;
        c.Upstream.Username = UpstreamUser;
        c.Upstream.Password = UpstreamPassword;
        c.Dns.DnsProxy = DnsProxy;
        c.Dns.DnsHost = DnsHost.Trim();
        c.Dns.DnsPort = DnsPort.Trim();
        c.Filters.Intranet = FilterIntranet;
        c.Filters.Parent = FilterParent;
        c.Filters.Icmp = FilterIcmp;
        c.Filters.IcmpDelayMs = int.TryParse(IcmpDelay, out var d) ? Math.Clamp(d, 0, 2000) : 10;
        if (SelectedRuleSet is not null) c.ActiveRuleSetId = SelectedRuleSet.Id;
        AppServices.SaveConfig();
    }

    [RelayCommand]
    public async Task ToggleAsync()
    {
        if (IsRunning || IsStarting) { Stop(); return; }
        await StartAsync();
    }

    public async Task StartAsync()
    {
        SaveFromUi();
        IsStarting = true;
        try
        {
            var c = AppServices.Config.Proxy;
            var active = c.RuleSets.FirstOrDefault(r => r.Id == c.ActiveRuleSetId && r.Enabled)
                ?? c.RuleSets.FirstOrDefault(r => r.Enabled);
            var handle = active?.Handle ?? new List<string>();
            var bypass = active?.Bypass ?? new List<string>();

            // 自我保护：单次 Regex.Escape + ^ 锚定，绕过本程序自身目录（对齐 netch DialRule）
            var exeDir = "^" + Regex.Escape(Core.Common.Utils.AppPaths.AppBaseDirectory);
            bypass = bypass.Append(exeDir).ToList();

            var errors = RuleValidator.ValidateRuleSet(active?.Name ?? "?", handle, bypass);
            if (errors.Count > 0)
            {
                Toast?.Invoke(string.Join("\n", errors.Select(e => e.Error)));
                return;
            }

            var upstream = new UpstreamSettings(c.Upstream.Host, c.Upstream.Port, c.Upstream.Username, c.Upstream.Password);
            var filters = new FilterSettings(
                FilterLoopback: false, FilterIntranet: c.Filters.Intranet, FilterParent: c.Filters.Parent,
                FilterIcmp: c.Filters.Icmp, IcmpDelayMs: c.Filters.IcmpDelayMs,
                FilterDns: true, DnsProxy: c.Dns.DnsProxy, DnsHost: c.Dns.DnsHost, DnsPort: c.Dns.DnsPort);

            // 先成功启动代理，再开启流量采样（启动失败不泄漏定时器）
            await Task.Run(() => AppServices.Proxy.Start(upstream, filters, handle, bypass));
            AppServices.TrafficStats.Start();
            Toast?.Invoke("进程代理已启动");
        }
        catch (Exception ex)
        {
            AppServices.TrafficStats.Stop();
            Toast?.Invoke($"启动失败：{ex.Message}");
        }
        finally { IsStarting = false; }
    }

    public void Stop()
    {
        try
        {
            AppServices.Proxy.Stop();
            AppServices.TrafficStats.Stop();
            Toast?.Invoke("进程代理已停止");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"停止失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void UninstallDriver()
    {
        var confirm = MessageBox.Show(
            "确定要停止并卸载 netfilter2 内核驱动服务吗？\n下次启动进程代理时会自动重新安装。",
            "卸载驱动", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;
        try
        {
            if (IsRunning) Stop();
            AppServices.DriverService.Uninstall();
            Toast?.Invoke("netfilter2 驱动已卸载");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"驱动卸载失败：{ex.Message}");
        }
    }

    [RelayCommand]
    public async Task TestUpstreamAsync()
    {
        TestResult = "正在测试 SOCKS5 握手…";
        TestSucceeded = false;
        SaveFromUi();
        try
        {
            var c = AppServices.Config.Proxy.Upstream;
            var (ok, msg) = await Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var tcp = new TcpClient();
                try
                {
                    await tcp.ConnectAsync(c.Host, c.Port, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return (false, "超时：无法在 5 秒内建立 TCP 连接");
                }

                var stream = tcp.GetStream();
                bool hasAuth = !string.IsNullOrEmpty(c.Username);
                byte[] hello = hasAuth
                    ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                    : new byte[] { 0x05, 0x01, 0x00 };
                await stream.WriteAsync(hello, cts.Token);

                var resp = new byte[2];
                await stream.ReadExactlyAsync(resp, cts.Token);
                if (resp[0] != 0x05) return (false, "非标准 SOCKS5 协议应答");
                if (resp[1] == 0xFF) return (false, "握手被拒：服务器不支持当前认证方式（请检查用户名/密码）");

                if (resp[1] == 0x02)
                {
                    // RFC 1929 用户名/密码子协商真实校验
                    var uBytes = Encoding.UTF8.GetBytes(c.Username);
                    var pBytes = Encoding.UTF8.GetBytes(c.Password);
                    if (uBytes.Length > 255 || pBytes.Length > 255)
                        return (false, "用户名或密码超过 255 字节");
                    var auth = new byte[3 + uBytes.Length + pBytes.Length];
                    auth[0] = 0x01;
                    auth[1] = (byte)uBytes.Length;
                    Buffer.BlockCopy(uBytes, 0, auth, 2, uBytes.Length);
                    auth[2 + uBytes.Length] = (byte)pBytes.Length;
                    Buffer.BlockCopy(pBytes, 0, auth, 3 + uBytes.Length, pBytes.Length);
                    await stream.WriteAsync(auth, cts.Token);

                    var authResp = new byte[2];
                    await stream.ReadExactlyAsync(authResp, cts.Token);
                    if (authResp[1] != 0x00)
                        return (false, "SOCKS5 用户名或密码认证失败");
                    return (true, "SOCKS5 握手与账密认证成功");
                }

                return resp[1] == 0x00
                    ? (true, "SOCKS5 握手成功（免认证）")
                    : (false, $"服务器返回未支持的认证方法 0x{resp[1]:X2}");
            });
            TestSucceeded = ok;
            TestResult = (ok ? "✓ " : "✗ ") + msg;
        }
        catch (OperationCanceledException)
        {
            TestSucceeded = false;
            TestResult = "✗ 握手读取超时";
        }
        catch (Exception ex)
        {
            TestSucceeded = false;
            TestResult = $"✗ {ex.Message}";
        }
    }
}

public record RuleRowVm(string Pattern, string Kind)
{
    public bool IsBypass => string.Equals(Kind, "Bypass", StringComparison.OrdinalIgnoreCase);
}
