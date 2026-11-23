using System.Collections.ObjectModel;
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
    [ObservableProperty] private string _proxyStatusText = "● 已停止";

    [ObservableProperty] private string _upstreamHost = "127.0.0.1";
    [ObservableProperty] private string _upstreamPortText = "1080";
    [ObservableProperty] private string _upstreamUser = "";
    [ObservableProperty] private string _upstreamPassword = "";
    [ObservableProperty] private string _testResult = "";

    [ObservableProperty] private bool _dnsProxy = true;
    [ObservableProperty] private string _dnsHost = "1.1.1.1";
    [ObservableProperty] private string _dnsPort = "53";
    [ObservableProperty] private bool _filterIntranet = true;
    [ObservableProperty] private bool _filterParent = true;
    [ObservableProperty] private bool _filterIcmp = true;
    [ObservableProperty] private string _icmpDelay = "10";

    [ObservableProperty] private ObservableCollection<RuleRowVm> _rules = new();
    [ObservableProperty] private string _trafficText = "↑ 0 B/s   ↓ 0 B/s   （累计 ↑ 0 B  ↓ 0 B）";
    [ObservableProperty] private string _nativeStatusText = "";

    public event Action<string>? Toast;

    public ProxyViewModel()
    {
        // 设计时/离屏渲染下 AppServices 可能未初始化，做空容忍
        if (AppServices.Proxy is not null)
            AppServices.Proxy.StateChanged += OnStateChanged;
        if (AppServices.TrafficStats is not null)
            AppServices.TrafficStats.Sampled += OnTraffic;
    }

    private void OnStateChanged(ProxyState s)
    {
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            IsRunning = s == ProxyState.Started;
            IsStarting = s == ProxyState.Starting;
            StartButtonText = s switch
            {
                ProxyState.Started => "停止代理",
                ProxyState.Starting => "启动中…",
                ProxyState.Stopping => "停止中…",
                _ => "启动代理",
            };
            ProxyStatusText = s switch
            {
                ProxyState.Started => "● 运行中",
                ProxyState.Starting => "● 启动中",
                ProxyState.Stopping => "● 停止中",
                _ => "● 已停止",
            };
        });
    }

    private void OnTraffic(TrafficSample s)
    {
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            TrafficText = $"↑ {TrafficStatsService.FormatBytes(s.UpBps)}   ↓ {TrafficStatsService.FormatBytes(s.DownBps)}"
                + $"   （累计 ↑ {TrafficStatsService.FormatBytesStatic(s.TotalUp)}  ↓ {TrafficStatsService.FormatBytesStatic(s.TotalDown)}）";
        });
    }

    [RelayCommand]
    public void Refresh()
    {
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
        ReloadRules();

        NativeStatusText = AppServices.NativeBinariesPresent
            ? $"原生组件就绪（{Core.Common.Utils.AppPaths.RedirectorDllPath}）"
            : "⚠ 缺少原生组件：请将 netch 的 Redirector.bin / nfapi.dll / nfdriver.sys 放入程序目录 bin\\（见 assets/bin/README.md）";
        OnStateChanged(AppServices.Proxy.State);
    }

    private void ReloadRules()
    {
        var active = AppServices.Config.Proxy.RuleSets
            .FirstOrDefault(r => r.Id == AppServices.Config.Proxy.ActiveRuleSetId)
            ?? AppServices.Config.Proxy.RuleSets.FirstOrDefault();
        Rules = new ObservableCollection<RuleRowVm>(
            (active?.Handle ?? new()).Select(h => new RuleRowVm(h, "Handle"))
                .Concat((active?.Bypass ?? new()).Select(b => new RuleRowVm(b, "Bypass"))));
    }

    private void SaveFromUi()
    {
        var c = AppServices.Config.Proxy;
        c.Upstream.Host = UpstreamHost.Trim();
        c.Upstream.Port = int.TryParse(UpstreamPortText, out var p) && p > 0 && p < 65536 ? p : 1080;
        c.Upstream.Username = UpstreamUser;
        c.Upstream.Password = UpstreamPassword;
        c.Dns.DnsProxy = DnsProxy;
        c.Dns.DnsHost = DnsHost.Trim();
        c.Dns.DnsPort = DnsPort.Trim();
        c.Filters.Intranet = FilterIntranet;
        c.Filters.Parent = FilterParent;
        c.Filters.Icmp = FilterIcmp;
        c.Filters.IcmpDelayMs = int.TryParse(IcmpDelay, out var d) ? Math.Clamp(d, 0, 2000) : 10;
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

            // 自我保护：恒定绕过自身（照搬 netch DialRule 自动追加）
            var exeDir = System.Text.RegularExpressions.Regex.Escape(
                System.Text.RegularExpressions.Regex.Escape(Core.Common.Utils.AppPaths.AppBaseDirectory));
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

            await Task.Run(() =>
            {
                AppServices.TrafficStats.Start();
                AppServices.Proxy.Start(upstream, filters, handle, bypass);
            });
            Toast?.Invoke("进程代理已启动");
        }
        catch (Exception ex)
        {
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
    public async Task TestUpstreamAsync()
    {
        TestResult = "测试中…";
        SaveFromUi();
        try
        {
            var c = AppServices.Config.Proxy.Upstream;
            var result = await Task.Run(async () =>
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                var connect = tcp.ConnectAsync(c.Host, c.Port);
                if (await Task.WhenAny(connect, Task.Delay(5000)) != connect) return "超时：无法建立 TCP 连接";
                if (!tcp.Connected) return "连接失败";

                // SOCKS5 无认证握手探测
                var stream = tcp.GetStream();
                stream.ReadTimeout = 5000;
                byte[] hello = c.Username.Length > 0
                    ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                    : new byte[] { 0x05, 0x01, 0x00 };
                await stream.WriteAsync(hello);
                var resp = new byte[2];
                await stream.ReadExactlyAsync(resp);
                if (resp[0] != 5) return "非 SOCKS5 应答";
                string method = resp[1] == 0 ? "无认证" : resp[1] == 2 ? "用户名密码" : "0x" + resp[1].ToString("x2");
                return "✓ SOCKS5 握手成功（方法 " + method + "）";
            });
            TestResult = result;
        }
        catch (Exception ex)
        {
            TestResult = $"✗ {ex.Message}";
        }
    }
}

public record RuleRowVm(string Pattern, string Kind);
