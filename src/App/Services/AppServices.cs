using System.IO;
using AntigravityManager.App.Services;
using Core.Accounts.GoogleApi;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Accounts.Switching;
using Core.Common.Config;
using Core.Common.Logging;
using Core.Common.Utils;
using Core.Proxy.Controller;
using Core.Proxy.Driver;
using Core.Proxy.Interop;
using Core.Proxy.Stats;

namespace AntigravityManager.App;

/// <summary>手动组合根：全局单例服务容器。</summary>
public static class AppServices
{
    public static AppConfig Config { get; private set; } = new();
    public static ConfigStore ConfigStore { get; private set; } = null!;
    public static AccountStore AccountStore { get; private set; } = null!;
    public static QuotaRefresher QuotaRefresher { get; private set; } = null!;
    public static SwitchService SwitchService { get; private set; } = null!;
    public static AioInterop Aio { get; private set; } = null!;
    public static NetFilterDriverService DriverService { get; private set; } = null!;
    public static ProxyController Proxy { get; private set; } = null!;
    public static TrafficStatsService TrafficStats { get; private set; } = null!;

    public static bool NativeBinariesPresent { get; private set; }
    public static event Action? ConfigSaved;

    public static void Initialize()
    {
        AppPaths.EnsureAll();
        AppLog.Initialize(AppPaths.LogsDirectory);
        AioInterop.EnsureNativeSearchPath();

        ConfigStore = new ConfigStore(AppPaths.DataDirectory);
        Config = ConfigStore.Load();

        // UA 覆写（同源校验失败自动回退基线）
        HubFingerprint.SetOverride(Config.UserAgent?.Override);

        AccountStore = new AccountStore(AppPaths.DataDirectory);
        QuotaRefresher = BuildRefresher();
        SwitchService = new SwitchService(AccountStore, Config, QuotaRefresher, AppPaths.DataDirectory);

        NativeBinariesPresent =
            File.Exists(AppPaths.RedirectorDllPath)
            && File.Exists(AppPaths.NfDriverSysPath)
            && File.Exists(AppPaths.NfApiDllPath);
        Aio = new AioInterop();
        DriverService = new NetFilterDriverService(AppPaths.NfDriverSysPath, Aio);
        Proxy = new ProxyController(Aio, DriverService);
        TrafficStats = new TrafficStatsService(Aio);
    }

    /// <summary>配置热更新（代理设置变化后重建配额刷新器并通知订阅者）。</summary>
    public static void OnConfigSaved()
    {
        HubFingerprint.SetOverride(Config.UserAgent?.Override);
        QuotaRefresher = BuildRefresher();
        SwitchService = new SwitchService(AccountStore, Config, QuotaRefresher, AppPaths.DataDirectory);
        try { ConfigSaved?.Invoke(); } catch { /* ignore */ }
    }

    public static void SaveConfig()
    {
        ConfigStore.Save(Config);
        OnConfigSaved();
    }

    /// <summary>获取当前本程序自身（OAuth 登录与配额刷新）的出站代理选项。</summary>
    public static OutboundProxyOptions GetSelfProxyOptions() =>
        OutboundProxyOptions.FromConfig(Config?.Proxy);

    /// <summary>切换本程序自身出站代理模式（system | upstream | direct）并立即持久化与热生效。</summary>
    public static void SetSelfProxyMode(string mode)
    {
        Config.Proxy.SetSelfProxyMode(mode);
        SaveConfig();
    }

    /// <summary>构建遵循 SelfProxyMode 配置的 OAuth 客户端。</summary>
    public static OAuthService BuildOAuthService() => new(GetSelfProxyOptions());

    /// <summary>退出前统一释放代理、统计定时器与 HTTP 连接池（带超时保护，绝不卡死退出）。</summary>
    public static void ShutdownAll(int proxyStopTimeoutMs = 3000)
    {
        try { TrafficStats?.Dispose(); } catch { }

        if (Proxy is not null && Proxy.State != ProxyState.Stopped)
        {
            try
            {
                var stopTask = Task.Run(() =>
                {
                    try { Proxy.Stop(); }
                    catch (Exception ex) { AppLog.Warn($"退出停止代理异常：{ex.Message}"); }
                });
                if (!stopTask.Wait(proxyStopTimeoutMs))
                    AppLog.Warn($"停止进程代理超过 {proxyStopTimeoutMs}ms，继续退出流程");
            }
            catch { /* ignore */ }
        }

        try { GoogleApiClientFactory.Shutdown(); } catch { }
    }

    private static QuotaRefresher BuildRefresher() => new(GetSelfProxyOptions());
}
