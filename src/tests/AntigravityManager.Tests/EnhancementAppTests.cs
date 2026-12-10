using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using AntigravityManager.App;
using AntigravityManager.App.Services;
using AntigravityManager.App.ViewModels;
using AntigravityManager.App.Views;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Enhancement;
using Core.Enhancement.Injection;
using Core.Enhancement.Rpc;
using Core.Enhancement.Telemetry;
using Xunit;
using MainWindow = AntigravityManager.App.MainWindow;

namespace AntigravityManager.Tests;

/// <summary>
/// 主程序里与增强功能有关的那些路径：服务初始化、设置页的开关、总开关启停宿主、
/// 参考费用页加载、账号额度提示、代理页的实测、切号重启参数，以及新页面在最小窗口下的排版。
/// </summary>
public class EnhancementAppTests
{
    private const string DesktopExe = @"C:\Apps\Antigravity\Antigravity.exe";
    private const string IdeExe = @"C:\Apps\Antigravity IDE\Antigravity IDE.exe";
    private static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(30);
    /// <summary>排版检查的容差：半个逻辑像素以内只可能是像素取整造成的差别，不算问题。</summary>
    private const double PixelTolerance = 0.5;

    private static AppTestHost Host => AppTestHost.Shared;

    [Fact]
    public void Startup_initializes_the_enhancement_and_keeps_a_disabled_switch_inert()
    {
        Assert.True(File.Exists(Path.Combine(Host.Root, "enhancement", "settings.json")));
        Assert.StartsWith(Host.Root, AppServices.EnhancementDataDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.False(AppServices.EnhancementSettings.Get().Enabled);
        Assert.Null(AppServices.EnhancementHost);
        Assert.Equal(EnhancementConnectionState.Disabled, AppServices.EnhancementStatus.State);
        Assert.Equal(InjectionBundle.Version, AppServices.EnhancementStatus.ScriptVersion);
        Assert.NotNull(AppServices.EnhancementRpc);

        // 增强关闭：切号后重新拉起客户端时不附加任何参数
        Assert.Equal("", ProcessKiller.CreateClientStartInfo(DesktopExe).Arguments);
    }

    [Fact]
    public async Task Toggling_a_feature_on_the_enhancement_page_is_persisted()
    {
        var vm = AppTestHost.RunOnUi(() => new EnhancementViewModel(() => Task.CompletedTask));
        try
        {
            var ring = vm.Features.Single(feature => feature.Key == "contextRing");
            Assert.Equal(4, vm.Features.Count);
            Assert.Equal(["speedStats", "overviewQuota", "composerWorkingBeam", "contextRing"], vm.Features.Select(feature => feature.Key).ToArray());
            Assert.True(ring.IsOn);

            AppTestHost.RunOnUi(() => vm.SelectedBeamPalette = vm.BeamPalettes.Single(o => o.Value == "aurora"));
            await AppTestHost.UntilAsync(() => AppServices.EnhancementSettings.Get().ComposerWorkingBeamPalette == "aurora", "流光配色写入设置");
            AppTestHost.RunOnUi(() => vm.SelectedBeamPalette = vm.BeamPalettes.Single(o => o.Value == "gemini"));
            await AppTestHost.UntilAsync(() => AppServices.EnhancementSettings.Get().ComposerWorkingBeamPalette == "gemini", "流光配色恢复");

            AppTestHost.RunOnUi(() => ring.IsOn = false);
            await AppTestHost.UntilAsync(() => !AppServices.EnhancementSettings.Get().ContextRing, "开关写入设置");
            Assert.Contains("\"contextRing\":false", File.ReadAllText(Path.Combine(Host.Root, "enhancement", "settings.json")));

            AppTestHost.RunOnUi(() => ring.IsOn = true);
            await AppTestHost.UntilAsync(() => AppServices.EnhancementSettings.Get().ContextRing, "开关恢复");

            AppTestHost.RunOnUi(() => vm.SelectedLanguage = vm.Languages.Single(option => option.Value == "zh-TW"));
            await AppTestHost.UntilAsync(() => AppServices.EnhancementSettings.Get().Language == "zh-TW", "语言写入设置");
            AppTestHost.RunOnUi(() => vm.SelectedLanguage = vm.Languages.Single(option => option.Value == "zh-CN"));
            await AppTestHost.UntilAsync(() => AppServices.EnhancementSettings.Get().Language == "zh-CN", "语言恢复");

            // 在 Antigravity 里改了设置：页面回填成新的值；回填本身不应再把设置写一遍
            int writes = 0;
            void Count() => Interlocked.Increment(ref writes);
            AppServices.EnhancementSettings.Changed += Count;
            try
            {
                AppServices.EnhancementSettings.SetPatch(JsonSerializer.Deserialize<JsonElement>("""{"contextRing":false}"""), out _);
                await AppTestHost.UntilAsync(() => !ring.IsOn, "页面跟随设置回填");
                await AppTestHost.IdleOnUiAsync();   // 让界面线程把排队的回填全部做完
                Assert.Equal(1, writes);
            }
            finally
            {
                AppServices.EnhancementSettings.Changed -= Count;
            }

            AppTestHost.RunOnUi(vm.ReloadFromSettings);
            Assert.False(ring.IsOn);
            Assert.False(AppServices.EnhancementSettings.Get().ContextRing);
        }
        finally
        {
            AppServices.EnhancementSettings.SetPatch(JsonSerializer.Deserialize<JsonElement>("""{"contextRing":true}"""), out _);
            AppTestHost.RunOnUi(vm.Dispose);
        }
    }

    [Fact]
    public async Task Master_switch_starts_and_stops_the_injection_host_and_drives_the_relaunch_arguments()
    {
        var vm = AppTestHost.RunOnUi(() => new EnhancementViewModel(() => Task.CompletedTask));
        try
        {
            Assert.Equal(("增强已关闭", "muted", false), Status(vm));
            await vm.ReinjectAsync();   // 宿主没起来时只是提示，不应抛异常

            AppTestHost.RunOnUi(() => vm.IsEnabled = true);
            await AppTestHost.UntilAsync(() => AppServices.EnhancementHost is not null, "宿主启动", HostTimeout);
            await AppTestHost.UntilAsync(
                () => AppServices.EnhancementStatus.State == EnhancementConnectionState.MissingDebugPort,
                "宿主报告等待调试接口", HostTimeout);
            // 没有检测到运行中的客户端，就不该出现重启按钮
            await AppTestHost.UntilAsync(() => Status(vm) == ("等待 Antigravity", "warning", false), "页面显示等待 Antigravity");
            await vm.ReinjectAsync();   // 没有客户端可注入时也应安静地结束

            // 增强开启：只有 Antigravity 桌面版带调试端口重新拉起，IDE 不受影响
            Assert.Equal(ClientLauncherService.DebugPortArgument, ProcessKiller.CreateClientStartInfo(DesktopExe).Arguments);
            Assert.Equal("", ProcessKiller.CreateClientStartInfo(IdeExe).Arguments);

            AppTestHost.RunOnUi(() => vm.IsEnabled = false);
            await AppTestHost.UntilAsync(() => AppServices.EnhancementHost is null, "宿主停止", HostTimeout);
            await AppTestHost.UntilAsync(() => Status(vm) == ("增强已关闭", "muted", false), "页面显示已关闭");
            Assert.Equal(EnhancementConnectionState.Disabled, AppServices.EnhancementStatus.State);
            Assert.False(AppServices.EnhancementSettings.Get().Enabled);
            Assert.Equal("", ProcessKiller.CreateClientStartInfo(DesktopExe).Arguments);
        }
        finally
        {
            await AppServices.SetEnhancementSettingsAsync([("enabled", JsonValue.Create(false))]);
            AppTestHost.RunOnUi(vm.Dispose);
        }
    }

    /// <summary>页面此刻显示的状态。界面线程是逐项写入的，所以必须在界面线程上一次读完。</summary>
    private static (string Title, string Kind, bool ShowRestart) Status(EnhancementViewModel vm) =>
        AppTestHost.RunOnUi(() => (vm.StatusTitle, vm.StatusKind, vm.ShowRestartButton));

    [Fact]
    public async Task Pricing_page_loads_the_price_table_and_recent_sessions()
    {
        string appData = Host.NewTempDirectory();
        WriteSession(appData, "conv-alpha", "2026-11-26T10:00:00.000Z", "帮我写个函数", DateTime.UtcNow.AddHours(-1));
        WriteSession(appData, "conv-beta", "2026-11-25T10:00:00.000Z", "另一个会话", DateTime.UtcNow.AddHours(-2));
        PointEnhancementRpcAt(appData);

        var vm = AppTestHost.RunOnUi(() => new PricingViewModel());
        AppTestHost.RunOnUi(vm.Refresh);
        await AppTestHost.UntilAsync(() => !vm.IsLoadingSessions && vm.Sessions.Count > 0, "最近会话加载");

        Assert.Equal(6, vm.Rates.Count);
        Assert.Contains(vm.Rates, rate => rate.Model == "gemini-4-hydrogen" && rate.Input == 1.5 && rate.Output == 7.5);
        Assert.Contains(vm.Rates, rate => rate.Model == "claude-opus-5-5" && rate.CacheWrite == "5");
        Assert.Equal(["conv-alpha", "conv-beta"], vm.Sessions.Select(session => session.Row.ConversationId).ToArray());
        Assert.Equal("帮我写个函数", vm.Sessions[0].Title);
        Assert.Contains("内置单价快照", vm.StatusText);
        Assert.Equal("standard", vm.SelectedPricingMode!.Value);
    }

    [Fact]
    public async Task Account_quota_tooltip_shows_the_estimated_full_quota()
    {
        double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // 本周期内有 3 次可估价的请求，额度用了 50%：足以给出估算
        var requests = new JsonArray();
        for (int index = 0; index < 3; index++)
        {
            requests.Add(new JsonObject
            {
                ["model"] = "Gemini 4 Hydrogen Medium",
                ["timestampMs"] = now - 3_600_000 + index * 1000,
                ["durationMs"] = 1500,
                ["inputTokens"] = 10_000,
                ["cacheReadTokens"] = 20_000,
                ["outputTokens"] = 500,
            });
        }
        var groups = new JsonArray
        {
            new JsonObject
            {
                ["displayName"] = "Gemini",
                ["buckets"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["bucketId"] = "gemini-weekly", ["window"] = "weekly",
                        ["remainingFraction"] = 0.5, ["resetTimeMs"] = now + 86_400_000,
                    },
                },
            },
        };
        var tracker = AppServices.EnhancementRpc.Quota;
        var defaultRates = AppServices.EnhancementRpc.GetPricing()["rates"]!.AsArray();
        JsonObject observed = tracker.Observe(groups, requests, defaultRates, now, "person@example.com", 1, "standard");
        double? estimateUsd = (observed["estimates"]?[0]?["estimateUsd"] as JsonValue)?.GetValue<double>();
        Assert.True(estimateUsd > 0, observed.ToJsonString());

        var account = new Account { Email = "person@example.com", Token = new TokenData { Email = "person@example.com" } };
        account.QuotaGroups.Add(new QuotaGroup
        {
            DisplayName = "Gemini",
            Buckets = { new QuotaBucket { BucketId = "gemini-weekly", Window = "WEEKLY", RemainingFraction = 0.5, ResetTime = "2026-12-01T00:00:00Z" } },
        });
        var row = new AccountRowVm(account, false, null);
        int changes = 0;
        row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AccountRowVm.GeminiWeeklyTip)) changes++;
        };

        var accounts = new AccountsViewModel();
        accounts.Accounts.Add(row);
        accounts.ApplyQuotaEstimates();

        Assert.Contains("满额估算：约", row.GeminiWeeklyEstimate);
        Assert.Contains("置信度", row.GeminiWeeklyEstimate);
        Assert.Contains("基于本机 3 次请求", row.GeminiWeeklyEstimate);
        Assert.EndsWith(row.GeminiWeeklyEstimate, row.GeminiWeeklyTip);
        // 没有 5 小时桶、也没有 Claude 的观测：对应的估算保持为空
        Assert.Equal("", row.Gemini5hEstimate);
        Assert.Equal("", row.ClaudeWeeklyEstimate);
        Assert.Equal("", row.Claude5hEstimate);
        Assert.Equal(1, changes);

        // 换成没有观测记录的账号：估算清空，提示恢复原样
        row.UpdateQuotaEstimates(tracker.LatestEstimates("nobody@example.com"));
        Assert.Equal("", row.GeminiWeeklyEstimate);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Proxy_page_reports_whether_a_tunnel_to_the_google_api_can_be_built()
    {
        var accepted = new StringBuilder();
        var denied = new StringBuilder();
        var okProxy = StartFakeProxy("HTTP/1.1 200 Connection Established\r\n\r\n", accepted);
        var deniedProxy = StartFakeProxy("HTTP/1.1 403 Forbidden\r\n\r\n", denied);
        using var vm = new ProxyViewModel();
        try
        {
            vm.UpstreamType = "http";
            vm.UpstreamHost = "127.0.0.1";

            vm.UpstreamPortText = okProxy.Port.ToString();
            await vm.TestUpstreamAsync();
            Assert.True(vm.TestSucceeded, vm.TestResult);
            Assert.Contains("HTTP CONNECT 正常", vm.TestResult);
            Assert.Contains("已通过代理连通 Google API", vm.TestResult);
            // 握手探测连的是 OAuth 端点；隧道实测连的是 Antigravity 模型服务依赖的端点
            Assert.Contains("CONNECT oauth2.googleapis.com:443 HTTP/1.1", accepted.ToString());
            Assert.Contains("CONNECT daily-cloudcode-pa.googleapis.com:443 HTTP/1.1", accepted.ToString());

            vm.UpstreamPortText = deniedProxy.Port.ToString();
            await vm.TestUpstreamAsync();
            Assert.False(vm.TestSucceeded);
            Assert.Contains("被拒", vm.TestResult);
            Assert.Contains("403", vm.TestResult);
            Assert.Contains("CONNECT oauth2.googleapis.com:443 HTTP/1.1", denied.ToString());
            Assert.DoesNotContain("daily-cloudcode-pa", denied.ToString());   // 握手都没过，不再往下连
        }
        finally
        {
            vm.Dispose();
            okProxy.Stop();
            deniedProxy.Stop();
        }
    }

    [Fact]
    public async Task Pages_survive_a_failed_enhancement_initialization()
    {
        // 增强是附加功能：它的服务没建起来（比如数据目录写不进去）时，相关页面只给出说明，不能抛异常
        var settingsProperty = typeof(AppServices).GetProperty("EnhancementSettings", AppTestHost.Any)!;
        var rpcProperty = typeof(AppServices).GetProperty("EnhancementRpc", AppTestHost.Any)!;
        object? settings = settingsProperty.GetValue(null);
        object? rpc = rpcProperty.GetValue(null);
        try
        {
            settingsProperty.SetValue(null, null);
            rpcProperty.SetValue(null, null);

            var (pricing, enhancement) = await AppTestHost.RunOnUiAsync(() =>
            {
                var pricingPage = new PricingViewModel();
                pricingPage.Refresh();
                var enhancementPage = new EnhancementViewModel(() => Task.CompletedTask);
                enhancementPage.IsEnabled = true;   // 写不进去：开关应回到关闭状态
                enhancementPage.SelectedLanguage = enhancementPage.Languages.Last();
                enhancementPage.SelectedContextLimit = enhancementPage.ContextLimits.Last();
                enhancementPage.SelectedSidebarProjectLimit = enhancementPage.SidebarProjectLimits.Last();
                return (pricingPage, enhancementPage);
            });
            await pricing.RefreshOnlineAsync();
            await enhancement.CheckUpstreamUpdateAsync();
            await AppTestHost.UntilAsync(() => !pricing.IsLoadingSessions, "会话统计结束");
            await AppTestHost.IdleOnUiAsync();

            Assert.Empty(pricing.Rates);
            Assert.Contains("没有初始化成功", pricing.StatusText);
            Assert.StartsWith("统计失败", pricing.SessionStatusText);
            Assert.Contains("没有初始化成功", pricing.SessionStatusText);
            Assert.Contains("没有初始化成功", enhancement.UpstreamUpdateText);
            Assert.False(enhancement.IsEnabled);
            Assert.Equal(("增强功能没有初始化成功", "error", false), Status(enhancement));
            Assert.Equal("", ProcessKiller.CreateClientStartInfo(DesktopExe).Arguments);
            AppTestHost.RunOnUi(enhancement.Dispose);
        }
        finally
        {
            settingsProperty.SetValue(null, settings);
            rpcProperty.SetValue(null, rpc);
        }
    }

    [Theory]
    [InlineData("promo", "2026-11-30", 2, 0.1, 10, "优惠至")]
    [InlineData("promo", "2026-12-01", 4, 0.2, 20, "已于 2026-12-01 结束")]
    [InlineData("standard", "2026-11-30", 4, 0.2, 20, "起执行的新价")]
    [InlineData("standard", "2026-12-01", 4, 0.2, 20, "")]
    public void Rate_table_shows_the_price_the_estimate_actually_uses(string mode, string today, double input, double cache, double output, string schedule)
    {
        _ = Host;
        var rates = AppServices.EnhancementRpc.GetPricing()["rates"]!.AsArray();
        var carbon = rates.OfType<JsonObject>().Single(rate => (string?)rate["model"] == "gemini-4-carbon");
        double timestampMs = DateTimeOffset.ParseExact(today, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal).ToUnixTimeMilliseconds();

        PricingRateVm row = PricingViewModel.BuildRate(carbon, mode, today);

        // 页面上的三个单价，与估算引擎在同一天对 100 万 token 算出来的参考费用逐一相等
        Assert.Equal(EngineCost(carbon["model"], timestampMs, 1_000_000, 0, 0, rates, mode), row.Input);
        Assert.Equal(EngineCost(carbon["model"], timestampMs, 0, 1_000_000, 0, rates, mode), row.Cache);
        Assert.Equal(EngineCost(carbon["model"], timestampMs, 0, 0, 1_000_000, rates, mode), row.Output);
        Assert.Equal((input, cache, output), (row.Input, row.Cache, row.Output));
        Assert.Contains(schedule, row.Schedule);
        Assert.Equal("—", row.CacheWrite);
        Assert.Equal("官方 API（AI Studio）", row.Source);
    }

    [Fact]
    public void Rate_table_leaves_models_without_a_schedule_alone_in_both_modes()
    {
        _ = Host;
        var rates = AppServices.EnhancementRpc.GetPricing()["rates"]!.AsArray();
        var hydrogen = rates.OfType<JsonObject>().Single(rate => (string?)rate["model"] == "gemini-4-hydrogen");
        foreach (string mode in new[] { "promo", "standard" })
        {
            PricingRateVm row = PricingViewModel.BuildRate(hydrogen, mode, "2026-11-30");
            Assert.Equal((1.5, 0.075, 7.5), (row.Input, row.Cache, row.Output));
            Assert.Equal("", row.Schedule);
        }
        var opus = rates.OfType<JsonObject>().Single(rate => (string?)rate["model"] == "claude-opus-5-5");
        Assert.Equal("5", PricingViewModel.BuildRate(opus, "promo", "2026-11-30").CacheWrite);
    }

    /// <summary>直接问估算引擎：指定模型在某天用掉这么多 token 的参考费用是多少。</summary>
    private static double? EngineCost(JsonNode? model, double timestampMs, double inputTokens, double cacheReadTokens, double outputTokens, JsonArray rates, string mode)
    {
        var request = new JsonObject
        {
            ["model"] = model?.DeepClone(),
            ["timestampMs"] = timestampMs,
            ["inputTokens"] = inputTokens,
            ["cacheReadTokens"] = cacheReadTokens,
            ["outputTokens"] = outputTokens,
        };
        var estimate = typeof(EnhancementRpcDispatcher).Assembly.GetType("Core.Enhancement.Telemetry.Pricing")!
            .GetMethod("EstimateCost", AppTestHost.Any | BindingFlags.Static)!;
        return (double?)estimate.Invoke(null, [request, rates, mode]);
    }

    /// <summary>把增强分发器指向一个人工数据目录：统计逻辑与真实运行时相同，又不会读到本机真实的会话记录。</summary>
    private static void PointEnhancementRpcAt(string appData)
    {
        var rpc = new EnhancementRpcDispatcher(new EnhancementRpcOptions
        {
            Settings = AppServices.EnhancementSettings,
            DataDirectory = AppServices.EnhancementDataDirectory,
            AntigravityDataDirectory = appData,
            SendHttp = (_, _) => throw new InvalidOperationException("这个测试不应联网"),
        });
        typeof(AppServices).GetProperty("EnhancementRpc", AppTestHost.Any)!.SetValue(null, rpc);
    }

    [Fact]
    public void Window_layout_holds_at_default_and_minimum_size()
    {
        _ = Host;   // 先把服务容器初始化好（页面会读取增强设置）
        PointEnhancementRpcAt(Host.NewTempDirectory());   // 空目录：页面自己的加载不会读真实数据，行由下面手工添加

        // 排版测试需要顺带检验安装 claude-code 插件后的账号与增强子面板：使用隔离临时 .claude 目录，测试完还原
        var claudeProp = typeof(AppServices).GetProperty("ClaudeCodePlugin", AppTestHost.Any)!;
        var originalClaudeSvc = claudeProp.GetValue(null);
        bool wasClaudeInstalled = Core.Common.Tools.ToolPluginRegistry.IsInstalled(
            AppServices.Config, Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId);
        var isolatedClaudeRoot = Host.NewTempDirectory();
        var isolatedClaudeUserDir = Path.Combine(isolatedClaudeRoot, ".claude");
        Directory.CreateDirectory(isolatedClaudeUserDir);
        claudeProp.SetValue(null, new Core.Common.Tools.ClaudeCode.ClaudeCodePluginService(
            Path.Combine(isolatedClaudeRoot, "tool-data"), isolatedClaudeUserDir));
        if (!wasClaudeInstalled)
            AppServices.InstallToolPlugin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId);

        List<string> problems;
        try
        {
            problems = AppTestHost.RunOnUi(() =>
            {
                var window = new MainWindow();
                // 窗口加载后 Loaded 里会建托盘、开自动刷新、按配置自启进程代理：提前标记"运行期已初始化"，让它直接跳过
                typeof(MainWindow).GetField("_runtimeInitialized", AppTestHost.Private)!.SetValue(window, true);
                // WPF 的窗口只有真正显示过才会排版。把它放到屏幕外，不激活、不进任务栏：只需要它的排版结果，不需要有人看见它。
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -20000;
                window.Top = -20000;
                window.ShowInTaskbar = false;
                window.ShowActivated = false;
                window.Show();
                var problems = new List<string>();
                try
                {
                    // 屏幕缩放会改变文字行高的像素取整，125% / 150% / 200% 下各量一遍（只借用窗口的排版，与它实际显示在哪块屏上无关）
                    foreach (double scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0, 2.25 })
                    {
                        VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
                        window.InvalidateMeasure();
                        window.InvalidateArrange();
                        foreach (var (width, height) in new[] { (1260.0, 820.0), (1040.0, 680.0) })
                        {
                            string size = $"{width:0}×{height:0}" + (scale == 1.0 ? "" : $"@{scale * 100:0}%");
                            window.Width = width;
                            window.Height = height;
                            window.UpdateLayout();
                            if (Math.Abs(window.ActualWidth - width) > 0.5 || Math.Abs(window.ActualHeight - height) > 0.5)
                                problems.Add($"[{size}] 窗口实际大小是 {window.ActualWidth:0}×{window.ActualHeight:0}");

                            CheckSidebar(window, size, problems);

                            var main = (MainViewModel)window.DataContext;
                            FillCurrentSessionCard(main.Enhancement);   // 会话卡片没有数据时整个不显示，先把它填满
                            foreach (string page in new[] { "accounts", "proxy", "connections", "enhancement", "pricing", "plugins" })
                            {
                                main.Navigate(page);
                                if (page == "accounts")
                                {
                                    main.Accounts.SelectAccountTool("claude-code");
                                    main.Accounts.ClaudeCode!.ShowOAuthLoginPanel = true;
                                    main.Accounts.ClaudeCode!.ShowAddProviderForm = true;
                                    window.UpdateLayout();
                                    var acctView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                                    Assert.Equal(typeof(AccountsView), acctView.GetType());
                                    CheckPage(acctView, size, "accounts/claude-code", problems);
                                    main.Accounts.ClaudeCode!.ShowOAuthLoginPanel = false;
                                    main.Accounts.ClaudeCode!.ShowAddProviderForm = false;
                                    main.Accounts.SelectAccountTool("antigravity");
                                }
                                else if (page == "pricing")
                                {
                                    AddSampleSessions(main.Pricing);
                                    foreach (string tab in new[] { "overview", "sessions", "requests", "errors", "rates" })
                                    {
                                        main.Pricing.SetActiveTab(tab);
                                        window.UpdateLayout();
                                        var pricingView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                                        Assert.Equal(typeof(PricingView), pricingView.GetType());
                                        CheckPage(pricingView, size, $"pricing/{tab}", problems);
                                    }
                                    main.Pricing.SetActiveTab("overview");
                                }
                                else if (page == "connections")
                                {
                                    main.Connections.SetActive(false);
                                    FillSampleConnections(main.Connections);
                                    window.UpdateLayout();
                                    var connView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                                    Assert.Equal(typeof(ConnectionsView), connView.GetType());
                                    CheckPage(connView, size, page, problems);
                                }
                                else if (page == "proxy")
                                {
                                    window.UpdateLayout();
                                    var proxyView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                                    Assert.Equal(typeof(ProxyView), proxyView.GetType());
                                    CheckPage(proxyView, size, page, problems);
                                }
                                else if (page == "plugins")
                                {
                                    window.UpdateLayout();
                                    var pluginsView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                                    Assert.Equal(typeof(PluginsView), pluginsView.GetType());
                                    CheckPage(pluginsView, size, page, problems);
                                }
                                else
                                {
                                    main.Enhancement.SelectEnhancementTool("antigravity");
                                    window.UpdateLayout();
                                    var view = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                                    Assert.Equal(typeof(EnhancementView), view.GetType());
                                    CheckPage(view, size, page, problems);

                                    main.Enhancement.SelectEnhancementTool("claude-code");
                                    window.UpdateLayout();
                                    CheckPage(view, size, "enhancement/claude-code", problems);
                                    main.Enhancement.SelectEnhancementTool("antigravity");
                                }
                                // 被选中的导航项是半粗体、字更宽：换一页就把侧栏再量一遍，让最长的那一项也在选中态下被检查到
                                CheckSidebar(window, size + "/" + page, problems);
                            }
                            window.UpdateLayout();   // 检查文字时会临时重新测量个别元素，这里恢复一致的排版
                        }
                    }
                }
                finally
                {
                    VisualTreeHelper.SetRootDpi(window, new DpiScale(1.0, 1.0));
                    window.PrepareForExit();
                    window.Close();
                }
                return problems;
            });
        }
        finally
        {
            if (!wasClaudeInstalled)
                AppServices.UninstallToolPlugin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId, deleteLocalData: true);
            claudeProp.SetValue(null, originalClaudeSvc);
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task ClaudeCode_plugin_is_lazy_until_installed_and_selected_and_survives_0x18_corrupted_config()
    {
        _ = Host;
        var claudeProp = typeof(AppServices).GetProperty("ClaudeCodePlugin", AppTestHost.Any)!;
        var originalClaudeSvc = claudeProp.GetValue(null);
        bool wasClaudeInstalled = Core.Common.Tools.ToolPluginRegistry.IsInstalled(
            AppServices.Config, Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId);

        var scratch = Host.NewTempDirectory();
        var tempToolDir = Path.Combine(scratch, "tool-data");
        var badClaudeDir = Path.Combine(scratch, ".claude");
        Directory.CreateDirectory(badClaudeDir);
        byte[] corruptedBytes = [0x18, 0x9F, 0x00, 0x42, 0xFF];
        var badSettingsPath = Path.Combine(badClaudeDir, "settings.json");
        File.WriteAllBytes(badSettingsPath, corruptedBytes);

        claudeProp.SetValue(null, new Core.Common.Tools.ClaudeCode.ClaudeCodePluginService(tempToolDir, badClaudeDir));
        if (wasClaudeInstalled)
            AppServices.UninstallToolPlugin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId, deleteLocalData: false);

        EnhancementViewModel? enhVm = null;
        AccountsViewModel? acctVm = null;
        try
        {
            Assert.False(Core.Common.Tools.ToolPluginRegistry.IsInstalled(
                AppServices.Config, Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId));

            // 1. 未安装 claude-code 时构造 ViewModel：严格惰性，既不读外部 ~/.claude，也不创建插件目录
            (enhVm, acctVm) = AppTestHost.RunOnUi(() =>
            {
                var e = new EnhancementViewModel(() => Task.CompletedTask);
                var a = new AccountsViewModel { ClaudeCode = e.ClaudeCode };
                return (e, a);
            });
            Assert.False(enhVm.ClaudeCode.IsActivated);
            Assert.False(Directory.Exists(tempToolDir));

            // 2. 安装 claude-code 后但停留在 Antigravity 页签：仍保持懒加载不触碰外部目录
            Assert.True(AppServices.InstallToolPlugin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId));
            await AppTestHost.IdleOnUiAsync();
            Assert.True(AppTestHost.RunOnUi(() => enhVm.IsClaudeCodeInstalled));
            Assert.False(enhVm.ClaudeCode.IsActivated);

            // 3. 切到 Claude Code 页签触发按需加载：面对首字节 0x18 损坏文件零异常并友好降级提示
            AppTestHost.RunOnUi(() => enhVm.SelectEnhancementTool(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId));
            Assert.True(enhVm.ClaudeCode.IsActivated);
            Assert.Equal("warning", AppTestHost.RunOnUi(() => enhVm.ClaudeCode.CurrentAccountStatusKind));
            Assert.Equal("本地配置异常", AppTestHost.RunOnUi(() => enhVm.ClaudeCode.CurrentAccountMode));

            // 4. 卸载插件后立即停用监听且保留原损坏文件分毫不改
            Assert.True(AppServices.UninstallToolPlugin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId, deleteLocalData: true));
            await AppTestHost.IdleOnUiAsync();
            Assert.False(enhVm.ClaudeCode.IsActivated);
            Assert.Equal(corruptedBytes, File.ReadAllBytes(badSettingsPath));
        }
        finally
        {
            if (enhVm is not null)
                AppTestHost.RunOnUi(enhVm.Dispose);
            if (acctVm is not null)
                AppTestHost.RunOnUi(() => acctVm.ClaudeCode = null);
            if (wasClaudeInstalled && !Core.Common.Tools.ToolPluginRegistry.IsInstalled(
                    AppServices.Config, Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId))
                AppServices.InstallToolPlugin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId);
            else if (!wasClaudeInstalled && Core.Common.Tools.ToolPluginRegistry.IsInstalled(
                    AppServices.Config, Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId))
                AppServices.UninstallToolPlugin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId, deleteLocalData: true);
            claudeProp.SetValue(null, originalClaudeSvc);
        }
    }

    [Fact]
    public async Task Disabling_enhancement_from_in_page_settings_stops_the_host()
    {
        _ = Host;
        try
        {
            Assert.True(await AppServices.SetEnhancementSettingsAsync([("enabled", JsonValue.Create(true))]));
            await AppTestHost.UntilAsync(() => AppServices.EnhancementHost is not null, "宿主已启动", HostTimeout);

            // 模拟用户在 Antigravity 页面内把总开关关掉
            using var doc = JsonDocument.Parse("""{"method":"settings.set","settings":{"enabled":false}}""");
            var reply = await AppServices.EnhancementRpc.HandleAsync(doc.RootElement, CancellationToken.None);
            Assert.NotNull(reply);
            Assert.False(reply!["enabled"]!.GetValue<bool>());

            await AppTestHost.UntilAsync(
                () => AppServices.EnhancementHost is null && AppServices.EnhancementStatus.State == EnhancementConnectionState.Disabled,
                "页面关闭总开关后宿主自动停止", HostTimeout);
            Assert.Equal(EnhancementConnectionState.Disabled, AppServices.EnhancementStatus.State);
        }
        finally
        {
            await AppServices.SetEnhancementSettingsAsync([("enabled", JsonValue.Create(false))]);
        }
    }

    [Fact]
    public async Task Account_detail_dialog_renders_quota_window_cards_and_fits_without_clipping()
    {
        _ = Host;
        string appData = Host.NewTempDirectory();
        PointEnhancementRpcAt(appData);

        var now = DateTimeOffset.UtcNow;
        var account = new Account
        {
            Email = "quota-window-test@example.com",
            Name = "Window Tester",
            SubscriptionTier = SubscriptionTier.Pro,
            RawTier = "pro-tier",
            Token = new TokenData { Email = "quota-window-test@example.com", ProjectId = "proj-window-test" },
            QuotaGroups =
            [
                new QuotaGroup
                {
                    DisplayName = "Gemini Models",
                    Buckets =
                    [
                        new QuotaBucket
                        {
                            BucketId = "gemini-5h",
                            Window = "5h",
                            RemainingFraction = 0.59,
                            ResetTime = now.AddMinutes(-15).ToString("O"), // 已过期快照
                            ObservedAt = now.AddMinutes(-35).ToUnixTimeSeconds(),
                        },
                        new QuotaBucket
                        {
                            BucketId = "gemini-weekly",
                            Window = "weekly",
                            RemainingFraction = 0.59,
                            ResetTime = now.AddDays(1).ToString("O"),
                            ObservedAt = now.AddMinutes(-5).ToUnixTimeSeconds(),
                        },
                    ],
                },
                new QuotaGroup
                {
                    DisplayName = "Claude & GPT",
                    Buckets =
                    [
                        new QuotaBucket
                        {
                            BucketId = "claude-5h",
                            Window = "5h",
                            RemainingFraction = 0.88,
                            ResetTime = now.AddHours(3).ToString("O"),
                            ObservedAt = now.AddMinutes(-5).ToUnixTimeSeconds(),
                        },
                        new QuotaBucket
                        {
                            BucketId = "claude-weekly",
                            Window = "weekly",
                            RemainingFraction = 0.92,
                            ResetTime = now.AddDays(5).ToString("O"),
                            ObservedAt = now.AddMinutes(-5).ToUnixTimeSeconds(),
                        },
                    ],
                },
            ],
            Models =
            [
                new ModelQuota { Name = "gemini-4-argon", DisplayName = "Gemini 4 Argon", Percentage = 59, ResetTime = now.AddDays(1).ToString("O") },
                new ModelQuota { Name = "claude-sonnet-5-5", DisplayName = "Claude Sonnet 5.5", Percentage = 88, ResetTime = now.AddHours(3).ToString("O") },
            ],
        };

        var problems = new List<string>();
        var dialog = AppTestHost.RunOnUi(() =>
        {
            var dlg = new AntigravityManager.App.Views.Dialogs.AccountDetailDialog(account, isCurrentAccount: true)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            dlg.Show();
            return dlg;
        });

        try
        {
            await AppTestHost.RunOnUi(() => dialog.LoadQuotaWindowsAsync(forceRefreshTelemetry: true));

            AppTestHost.RunOnUi(() =>
            {
                dialog.UpdateLayout();
                var allTexts = Descendants(dialog).OfType<TextBlock>().Where(t => t.IsVisible).Select(TextOf).ToList();
                Assert.Contains("5 小时限额", allTexts);
                Assert.Contains("7 天限额", allTexts);
                Assert.Contains("上个窗口用量", allTexts);
                Assert.Contains("当前窗口已用", allTexts);
                Assert.Contains("当前窗口预测", allTexts);
                Assert.Contains("额度快照已过期，请刷新后再参考", allTexts);

                foreach (var (width, height) in new[] { (880.0, 740.0), (760.0, 560.0) })
                {
                    string size = $"{width:0}×{height:0}";
                    dialog.Width = width;
                    dialog.Height = height;

                    dialog.SelectPool("gemini");
                    dialog.UpdateLayout();
                    CollectTextProblems(Descendants(dialog).OfType<TextBlock>(), (FrameworkElement)dialog.Content, size, "AccountDetail/Gemini", problems);

                    dialog.SelectPool("claude");
                    dialog.UpdateLayout();
                    CollectTextProblems(Descendants(dialog).OfType<TextBlock>(), (FrameworkElement)dialog.Content, size, "AccountDetail/Claude", problems);

                    dialog.SwitchSectionTab(showModelsTab: true);
                    dialog.UpdateLayout();
                    CollectTextProblems(Descendants(dialog).OfType<TextBlock>(), (FrameworkElement)dialog.Content, size, "AccountDetail/Models", problems);

                    dialog.SwitchSectionTab(showModelsTab: false);
                    dialog.SelectPool("gemini");
                }
            });
        }
        finally
        {
            AppTestHost.RunOnUi(() => dialog.Close());
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>把「当前会话」卡片填上接近真实上限的数值：长模型名、长阶段说明、位数多的数字，头部同时出现两个按钮。</summary>
    private static void FillCurrentSessionCard(EnhancementViewModel vm)
    {
        vm.HasCurrentSession = true;
        vm.SessionModel = "Gemini 4 Hydrogen Medium";
        vm.SessionContextPercent = 62.5;
        vm.SessionContextText = "156.3K / 250K tokens（62.5%）";
        vm.SessionSpeed = "148.2 tok/s · 峰值 233.5 · 缓存命中 100.0%";
        vm.SessionTiming = "首字 12.34 s · 模型 1234.5K ms · 工具 1234.5K ms";
        vm.SessionPhase = "子智能体运行中 · 正在修复侧栏导航列表在最小窗口高度下与底部工具区重叠的问题并补充回归测试";
        vm.SessionProgress = "任务清单 123 / 456 已完成";
        vm.SessionCost = "本会话参考费用 ≈ $123.4567";
        vm.ClientVersion = "2.34.0";
        vm.StatusTitle = "已连接 3 个窗口";
        vm.StatusDetail = "Antigravity 2.34.0 · 脚本 v2.16.3 · 脚本与页面双向通信正常";
        vm.StatusKind = "success";
        vm.ShowRestartButton = true;
        vm.HasScriptOverrides = true;
        vm.ScriptSourceSummary = "当前：热覆盖脚本 v2.17.0（覆盖 11 个文件，内置 v2.16.3）";
    }

    /// <summary>接近真实上限的几行会话：长标题、长模型名、位数多的数值，用来检验各列宽度够不够。</summary>
    private static void AddSampleSessions(PricingViewModel pricing)
    {
        pricing.Sessions.Clear();
        foreach (var row in new[]
        {
            new SessionUsageRow("conv-layout-1", "帮我把侧栏排版修一下，最小窗口下导航项被底部工具区压住了", "Gemini 4 Hydrogen Medium",
                34, 1_234_567, 456_789, 92.3, 148.2, 840, 7, 0.4213, DateTimeOffset.Now.AddHours(-1)),
            new SessionUsageRow("conv-layout-2", "写个脚本", "claude-sonnet-5-5",
                123, 123_456_789, 23_456_789, 100.0, 1234.5, 12345, 456, 12.3456, DateTimeOffset.Now),
            new SessionUsageRow("conv-layout-3", "调研", "gemini-4-carbon",
                5, 98_765, 12_345, null, null, null, 2, null, null),
        })
        {
            pricing.Sessions.Add(new SessionUsageVm(row));
        }
        pricing.ModelBreakdowns.Clear();
        pricing.ModelBreakdowns.Add(new ModelBreakdownVm(new ModelBreakdownRow(
            "gemini-4-neon", 42, 42, 0, 100.0, 8_420_000, 142_000, 74.0, 3.8420)));
        pricing.ModelBreakdowns.Add(new ModelBreakdownVm(new ModelBreakdownRow(
            "gemini-4-hydrogen", 13, 13, 0, 100.0, 3_160_000, 56_000, 26.0, 1.4480)));
        pricing.HasModelBreakdowns = true;
        // 页面上最长的两段说明文字也一起摆上去
        pricing.TotalCostText = "最近 12 个会话合计参考费用 ≈ $123.4567（12 个可估价）";
        pricing.StatusText = PricingViewModel.BuildStatus(new JsonObject
        {
            ["status"] = "live",
            ["checkedAt"] = "2026-11-27T12:34:56.789Z",
        }, promo: true);
    }

    private static void FillSampleConnections(ConnectionsViewModel connections)
    {
        connections.IsProxyActive = true;
        connections.ProxyModeBadgeText = "透明代理运行中";
        if (connections.PlatformRoutes.Count > 0)
        {
            connections.PlatformRoutes[0].ApplyResult(new Core.Proxy.Monitor.PlatformExitRouteResult(
                "antigravity", "Antigravity (Google)", "daily-cloudcode-pa.googleapis.com", true,
                "透明代理桥 → SOCKS5 127.0.0.1:10808", "142.250.188.106", "US", "澳大利亚 (AU)", "SYD",
                "AI 专线组 → 美国西雅图原生住宅节点 01 [DOMAIN-SUFFIX:googleapis.com]", 128, "Google API 隧道畅通（HTTP 404）"));
        }
        if (connections.PlatformRoutes.Count > 1)
        {
            connections.PlatformRoutes[1].ApplyResult(new Core.Proxy.Monitor.PlatformExitRouteResult(
                "claude", "Claude (Anthropic)", "claude.ai", true,
                "透明代理桥 → SOCKS5 127.0.0.1:10808", "104.28.192.15", "US", "美国 (US)", "SJC",
                "Claude 专属组 → 硅谷解锁节点 03", 94, "claude.ai 连通正常（边缘节点 SJC）"));
        }
        if (connections.PlatformRoutes.Count > 2)
        {
            connections.PlatformRoutes[2].ApplyResult(new Core.Proxy.Monitor.PlatformExitRouteResult(
                "codex", "Codex (OpenAI)", "chatgpt.com", false,
                "透明代理桥 → SOCKS5 127.0.0.1:10808", null, null, null, null,
                null, 6500, "连接 chatgpt.com 超时（请检查代理节点是否可用）"));
        }

        connections.LoadSnapshotsForView(new[]
        {
            new Core.Proxy.Monitor.TrackedConnectionSnapshot(
                1, DateTimeOffset.Now, null, "Antigravity", "Antigravity Desktop", 28416,
                "daily-cloudcode-pa.googleapis.com", "142.250.188.106", 443,
                Core.Proxy.Monitor.ConnectionRouteKind.TransparentProxy,
                "SOCKS5 127.0.0.1:10808", "AI 专线 → 美国圣何塞高速 IEPL 02 [DOMAIN-SUFFIX:googleapis.com]",
                86, 512_480, 8_429_312, Core.Proxy.Monitor.TrackedConnectionState.Active, null),
            new Core.Proxy.Monitor.TrackedConnectionSnapshot(
                2, DateTimeOffset.Now.AddSeconds(-12), null, "Claude", "Claude Code CLI", 19304,
                "statsig.anthropic.com", "160.79.104.10", 443,
                Core.Proxy.Monitor.ConnectionRouteKind.AppLocalProxy,
                "进程自带代理 → 127.0.0.1:7897", null,
                null, 0, 0, Core.Proxy.Monitor.TrackedConnectionState.Active, "未经本软件内核分流",
                IsTelemetry: true, TelemetryDescription: "Statsig 特性开关与客户端环境指纹上报"),
            new Core.Proxy.Monitor.TrackedConnectionSnapshot(
                3, DateTimeOffset.Now.AddSeconds(-45), DateTimeOffset.Now.AddSeconds(-5), "Codex", "Codex Desktop", 8412,
                "ab.chatgpt.com", "172.64.155.209", 443,
                Core.Proxy.Monitor.ConnectionRouteKind.DirectPublic,
                "本机直连公网（未走代理）", null,
                null, 12_800, 64_200, Core.Proxy.Monitor.TrackedConnectionState.Completed, null),
        });
    }

    private static void CheckSidebar(Window window, string size, List<string> problems)
    {
        var frame = (Border)window.Content;
        var shell = (Grid)frame.Child;
        var sidebar = (Border)shell.Children[0];
        var dock = (DockPanel)sidebar.Child;
        var brand = (Border)dock.Children[0];
        var bottomTools = (StackPanel)dock.Children[1];
        var navigation = (StackPanel)dock.Children[2];
        var buttons = navigation.Children.OfType<RadioButton>().ToList();

        Assert.Equal(
            ["仪表盘", "账号管理", "进程代理", "连接监控", "功能增强", "用量与费用", "工具插件", "系统设置"],
            buttons.Select(NavigationText));

        // 导航列表没有滚动条：放不下的话最后几项会被裁掉。
        // 容差取半个逻辑像素：开了排版取整后，尺寸会按物理像素取整，125% 缩放下 42 会变成 41.6，这不算放不下
        if (navigation.DesiredSize.Height > navigation.ActualHeight + PixelTolerance)
            problems.Add($"[{size}] 导航列表需要 {navigation.DesiredSize.Height:0.0}px，实际只有 {navigation.ActualHeight:0.0}px");
        if (Top(navigation, sidebar) < Bottom(brand, sidebar) - PixelTolerance)
            problems.Add($"[{size}] 导航列表与品牌区重叠");
        if (Bottom(navigation, sidebar) > Top(bottomTools, sidebar) + PixelTolerance)
            problems.Add($"[{size}] 导航列表与底部工具区重叠（列表底部 {Bottom(navigation, sidebar):0.#}，工具区顶部 {Top(bottomTools, sidebar):0.#}）");

        foreach (var element in new FrameworkElement[] { brand, navigation, bottomTools }.Concat(buttons))
            CollectClipping(element, sidebar, problems, size, "侧栏");
        CollectTextProblems(Descendants(sidebar).OfType<TextBlock>(), sidebar, size, "侧栏", problems);
    }

    private static void CheckPage(FrameworkElement view, string size, string page, List<string> problems)
    {
        if (view.ActualWidth <= 700 || view.ActualHeight <= 500)
            problems.Add($"[{size}/{page}] 页面没有可用的排版空间：{view.ActualWidth:0}×{view.ActualHeight:0}");

        CollectTextProblems(Descendants(view).OfType<TextBlock>(), view, size, page, problems);

        foreach (var comboBox in Descendants(view).OfType<ComboBox>())
        {
            if (comboBox.Visibility != Visibility.Visible) continue;
            // 下拉框收起时模板里只有一个内容展示区，显示的是当前选项
            var selection = Descendants(comboBox).OfType<ContentPresenter>().First();
            if (selection.ActualWidth + PixelTolerance < selection.DesiredSize.Width)
                problems.Add($"[{size}/{page}] 下拉框「{comboBox.Text}」的文字放不下（需要 {selection.DesiredSize.Width:0}px，只有 {selection.ActualWidth:0}px）");
        }

        if (page == "enhancement")
        {
            // 自检：填进去的当前会话卡片必须真的排进了页面，否则上面等于什么都没查
            var speed = Descendants(view).OfType<TextBlock>().FirstOrDefault(text => text.Text.StartsWith("148.2 tok/s"));
            if (speed is null || speed.ActualWidth < 100 || speed.ActualHeight < 15)
                problems.Add($"[{size}/{page}] 自检失败：当前会话卡片没有显示出来");
        }

        if (page == "pricing")
        {
            // 两张表的弹性列（会话标题、价格安排）不能被固定列挤没
            CheckColumnWidth(view, "会话 / 模型", 120, size, problems);
            CheckColumnWidth(view, "模型与价格安排", 200, size, problems);
            // 数值列不许出现省略号；第 0 列是标题、模型名和价格安排，放不下时允许截断（鼠标悬停有完整提示）
            foreach (var cell in Descendants(view).OfType<TextBlock>())
            {
                if (cell.TextTrimming == TextTrimming.None || !cell.IsVisible || cell.Text.Length == 0) continue;
                if (Grid.GetColumn(cell) != 0 && IsWiderThanItsBox(cell))
                    problems.Add($"[{size}/{page}] 数值单元格「{cell.Text}」被截成省略号（需要 {WantedWidth(cell):0}px，只有 {cell.RenderSize.Width:0}px）");
            }

            // 自检：长标题在最小窗口下一定是被截断的。连它都测不出截断的话，说明上面的截断检查本身是坏的
            if (size.StartsWith("1040×680", StringComparison.Ordinal) && !IsWiderThanItsBox(Descendants(view).OfType<TextBlock>().First(text => text.Text.StartsWith("帮我把侧栏排版修一下"))))
                problems.Add($"[{size}/{page}] 自检失败：最小窗口下长标题应当被截断，却没有测出来");
        }
    }

    /// <summary>
    /// 逐段文字检查：它和它的祖先没有被挤小；不换行也不省略的文字必须完整放得下——
    /// 这类文字放不下时不会报错，只会把开头或结尾悄悄裁掉，所以要用无限宽度重新量一次来比对。
    /// </summary>
    private static void CollectTextProblems(IEnumerable<TextBlock> texts, FrameworkElement scope, string size, string where, List<string> problems)
    {
        foreach (var text in texts)
        {
            if (!text.IsVisible || text.ActualWidth <= 0 || text.ActualHeight <= 0) continue;
            string content = TextOf(text);
            if (content.Length == 0) continue;
            CollectClipping(text, scope, problems, size, where);
            if (text.TextWrapping == TextWrapping.NoWrap && text.TextTrimming == TextTrimming.None && IsWiderThanItsBox(text))
                problems.Add($"[{size}/{where}] 不换行的文字「{content}」放不下，会被裁掉（需要 {WantedWidth(text):0}px，只有 {text.RenderSize.Width:0}px）");
        }
    }

    private static string TextOf(TextBlock text)
    {
        if (text.Text.Length > 0) return text.Text;
        var builder = new System.Text.StringBuilder();
        foreach (var run in text.Inlines.OfType<System.Windows.Documents.Run>()) builder.Append(run.Text);
        return builder.ToString();
    }

    private static readonly PropertyInfo PreviousConstraintProperty =
        typeof(UIElement).GetProperty("PreviousConstraint", AppTestHost.Private)!;

    /// <summary>
    /// 用无限宽度把这段文字重新量一次，看它是否比实际分配到的宽度还宽。
    /// 不换行的文字一旦更宽，不省略的会被裁掉、省略的会显示成省略号。
    /// 量完必须马上按元素原来的约束量回去：否则它会一直记着"上次是按无限宽量的"，下一轮排版就不再按真实约束量，后面的测量全部失真。
    /// </summary>
    private static bool IsWiderThanItsBox(TextBlock text)
    {
        double arranged = text.RenderSize.Width;
        var constraint = (Size?)PreviousConstraintProperty.GetValue(text);
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        bool wider = WantedWidth(text) > arranged + 0.5;
        if (constraint is { } original) text.Measure(original);
        else text.InvalidateMeasure();
        return wider;
    }

    private static void CheckColumnWidth(FrameworkElement view, string header, double minimum, string size, List<string> problems)
    {
        var cell = Descendants(view).OfType<TextBlock>().First(text => text.Text == header);
        if (cell.ActualWidth < minimum)
            problems.Add($"[{size}/pricing] 表头「{header}」所在列只有 {cell.ActualWidth:0}px（至少应留 {minimum:0}px 给标题/说明）");
    }

    /// <summary>
    /// 检查一段内容会不会被裁掉，从它一直查到 scope（页面用它自己、侧栏用侧栏边框；滚动区再往上不管）：
    /// 1. 哪一层祖先被安排的空间比它自己需要的小——WPF 这时会给它加一层裁剪（窗口太窄、表格放不下就是这样）；
    /// 2. 它有没有伸出哪一层祖先的范围——容器对外申报的"需要尺寸"会被钳制，光看第 1 条发现不了"子元素伸到了容器外面"。
    /// </summary>
    private static void CollectClipping(FrameworkElement element, FrameworkElement scope, List<string> problems, string size, string where)
    {
        Rect bounds = BoundsIn(element, scope);
        for (DependencyObject? current = VisualTreeHelper.GetParent(element); current is not null && current is not ScrollContentPresenter; current = VisualTreeHelper.GetParent(current))
        {
            if (current is not FrameworkElement ancestor) continue;
            if (IsSqueezed(ancestor))
            {
                problems.Add(
                    $"[{size}/{where}] 「{Describe(element)}」被裁切：{ancestor.GetType().Name} 需要 {WantedWidth(ancestor):0.#}×{WantedHeight(ancestor):0.#}" +
                    $"，实际只拿到 {ancestor.RenderSize.Width:0.#}×{ancestor.RenderSize.Height:0.#}");
                return;
            }
            Rect ancestorBounds = BoundsIn(ancestor, scope);
            if (bounds.Left < ancestorBounds.Left - PixelTolerance || bounds.Right > ancestorBounds.Right + PixelTolerance
                || bounds.Top < ancestorBounds.Top - PixelTolerance || bounds.Bottom > ancestorBounds.Bottom + PixelTolerance)
            {
                problems.Add(
                    $"[{size}/{where}] 「{Describe(element)}」伸出了 {ancestor.GetType().Name} 的范围" +
                    $"（它在 {bounds.Left:0.#}–{bounds.Right:0.#}，容器在 {ancestorBounds.Left:0.#}–{ancestorBounds.Right:0.#}）");
                return;
            }
            if (ReferenceEquals(ancestor, scope)) break;
        }
    }

    /// <summary>元素的排版结果比它自己声明需要的尺寸（不含外边距）还小。</summary>
    private static bool IsSqueezed(FrameworkElement element) =>
        element.RenderSize.Width + 0.5 < WantedWidth(element) || element.RenderSize.Height + 0.5 < WantedHeight(element);

    private static double WantedWidth(FrameworkElement element) => element.DesiredSize.Width - element.Margin.Left - element.Margin.Right;

    private static double WantedHeight(FrameworkElement element) => element.DesiredSize.Height - element.Margin.Top - element.Margin.Bottom;

    private static string Describe(FrameworkElement element) =>
        element is TextBlock text ? text.Text : element.GetType().Name;

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static double Top(FrameworkElement element, Visual ancestor) => BoundsIn(element, ancestor).Top;

    private static double Bottom(FrameworkElement element, Visual ancestor) => BoundsIn(element, ancestor).Bottom;

    private static string NavigationText(DependencyObject button) => Descendants(button).OfType<TextBlock>().Last().Text;

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void WriteSession(string appData, string id, string createdAt, string prompt, DateTime lastWriteUtc)
    {
        string logs = Path.Combine(appData, "brain", id, ".system_generated", "logs");
        Directory.CreateDirectory(logs);
        string transcript = Path.Combine(logs, "transcript.jsonl");
        File.WriteAllLines(transcript,
        [
            "{\"type\":\"USER_INPUT\",\"step_index\":1,\"created_at\":\"" + createdAt + "\",\"content\":\"<USER_REQUEST>" + prompt + "</USER_REQUEST>\"}",
            "{\"type\":\"PLANNER_RESPONSE\",\"step_index\":2,\"created_at\":\"" + createdAt + "\",\"content\":\"好的\",\"input_tokens\":1000,\"cache_read_tokens\":2000,\"output_tokens\":300,\"tool_calls\":[]}",
        ]);
        File.SetLastWriteTimeUtc(transcript, lastWriteUtc);
    }

    /// <summary>起一个假的 HTTP 代理：记下收到的请求，并固定回复给定的应答。</summary>
    private static FakeProxy StartFakeProxy(string response, StringBuilder seen)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new FakeProxy(listener, ((IPEndPoint)listener.LocalEndpoint).Port);
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    int read = await stream.ReadAsync(buffer);
                    lock (seen) seen.Append(Encoding.Latin1.GetString(buffer, 0, read)).Append('\n');
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                }
            }
            catch (SocketException)
            {
                // 测试结束时监听被关闭
            }
            catch (ObjectDisposedException)
            {
                // 测试结束时监听被关闭
            }
        });
        return proxy;
    }

    private sealed record FakeProxy(TcpListener Listener, int Port)
    {
        public void Stop()
        {
            try { Listener.Stop(); } catch { /* ignore */ }
        }
    }
}
