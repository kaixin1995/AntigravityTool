using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Common.Logging;
using Core.Enhancement.Cdp;
using Core.Enhancement.Injection;
using Core.Enhancement.Settings;

namespace Core.Enhancement;

public enum EnhancementConnectionState
{
    /// <summary>增强总开关关闭，宿主未运行。</summary>
    Disabled,
    /// <summary>没有读到可用的调试端口（客户端未运行，或不是从本软件启动的）。</summary>
    MissingDebugPort,
    /// <summary>调试接口可用，但还没找到可接入的窗口。</summary>
    WaitingForClient,
    /// <summary>至少一个窗口已接入。</summary>
    Connected,
    /// <summary>已接入但脚本绑定失败（通常是客户端升级后需要重新适配）。</summary>
    Incompatible,
}

public sealed record EnhancementWindowHealth(bool Healthy, int Mounted, string ConversationId, string CompatibilityError);

public sealed record PageTargetInfo(string Title, bool Matched);

public sealed record EnhancementHealth(
    bool Healthy,
    string CompatibilityError,
    string ClientVersion,
    bool Connected,
    IReadOnlyList<EnhancementWindowHealth> Windows,
    IReadOnlyList<PageTargetInfo> PageTargets);

public sealed record EnhancementStatus(
    EnhancementConnectionState State,
    string Message,
    int ConnectedWindows,
    string ClientVersion,
    string CompatibilityError,
    string ScriptVersion);

/// <summary>处理页面发来的一次调用（method 与其余字段都在 request 里），返回回复对象；返回 null 表示不支持的方法。</summary>
public interface IEnhancementRpcHandler
{
    Task<JsonObject?> HandleAsync(JsonElement request, CancellationToken ct);
}

public sealed class EnhancementHostOptions
{
    public required IEnhancementSettingsStore Settings { get; init; }
    public required IEnhancementRpcHandler Rpc { get; init; }

    /// <summary>调试端口文件路径，默认 %APPDATA%\Antigravity\DevToolsActivePort。</summary>
    public string PortFile { get; init; } = EnhancementPaths.DevToolsPortFile();

    /// <summary>声明名缓存目录，默认为客户端数据目录下 enhancement\native-components。</summary>
    public string DeclarationCacheDirectory { get; init; } =
        Path.Combine(EnhancementPaths.AntigravityDataDirectory(), "plugin_data", "antigravity-account-manager", "native-components");

    /// <summary>可选的外部热覆盖脚本目录（为空或不存在时全部使用内置脚本）。</summary>
    public string? ScriptOverrideDirectory { get; init; }

    /// <summary>注入到页面"关于"区块里的项目信息。</summary>
    public string ProjectJson { get; init; } =
        "{\"name\":\"Antigravity Account Manager\",\"githubUrl\":\"https://github.com/kaixin1995/AntigravityTool\"}";

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>同一窗口两次注入之间的最小间隔（上游没有这个限制，会每 4 秒重注入一次）。</summary>
    public TimeSpan MinReinjectInterval { get; init; } = TimeSpan.FromSeconds(8);

    public Func<string, CancellationToken, Task<ICdpConnection>>? Connect { get; init; }
    public Func<int, CancellationToken, Task<IReadOnlyList<TargetInfo>>>? ListTargets { get; init; }
    public NativeDeclarationCache? Declarations { get; init; }
    public Func<DateTimeOffset>? Now { get; init; }
}

/// <summary>
/// 增强宿主：轮询 Antigravity 的调试端口，把内嵌脚本注入主窗口，并在页面与本软件之间转发调用。
/// 移植自上游 native-host.mjs 的 startNativeIntegration（不含 SSH 远程、WSL、多账号、带代理重启）。
/// </summary>
public sealed class EnhancementHost : IAsyncDisposable
{
    private static readonly string[] AllowedWhileDisabled =
        { "native.bridgeScope", "native.installScopeHooks", "settings.get", "settings.set", "update.check", "update.autoCheck", "update.dismiss", "update.install", "update.status" };

    private static readonly Regex ClientVersionPattern = new(@"Antigravity\/([0-9.]+)", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    private const string HubProbeExpression =
        "(async()=>{const ua=navigator.userAgent||'';const isHub=Boolean(/Antigravity\\//.test(ua)||globalThis.electronNative||globalThis.sshRemote||globalThis.createFileRoute);return{ua,isHub,title:typeof document!=='undefined'?document.title||'':''};})()";

    private readonly EnhancementHostOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, ClientSession> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SwarmSession> _swarms = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopCts = new();
    private Task _loop = Task.CompletedTask;
    private Task _pollInFlight = Task.CompletedTask;
    private bool _polling;
    private int _stopped;
    private bool _settingsHooked;
    private bool _portReachable;
    private bool _everReached;
    private bool _everConnectedWindow;
    private bool _notifiedLostAfterConnect;
    private string _lastMissingPortReason = "";
    private string _lastUnavailableLogReason = "";
    private IReadOnlyList<PageTargetInfo> _pageTargets = Array.Empty<PageTargetInfo>();
    private string _lastStatusMessage = "";
    private EnhancementStatus _status;

    public EnhancementHost(EnhancementHostOptions options)
    {
        _options = options;
        string scriptVersion = InjectionBundle.GetOverrideInfo(options.ScriptOverrideDirectory).EffectiveVersion;
        _status = new EnhancementStatus(EnhancementConnectionState.Disabled, "", 0, "", "", scriptVersion);
    }

    /// <summary>连接状态变化（每次轮询后也会刷新）。</summary>
    public event Action<EnhancementStatus>? StatusChanged;

    /// <summary>页面发来的每一次调用及其回复，供界面跟踪当前会话（method 为 state）等。</summary>
    public event Action<string, JsonObject>? Replied;

    /// <summary>调试端口不可用（客户端未带调试端口运行）时触发，message 为原因。</summary>
    public event Action<string>? DebugPortMissing;

    /// <summary>曾成功接入过客户端主窗口，但随后调试端口文件消失（常见于客户端自动更新自重启丢失调试参数）时触发一次。</summary>
    public event Action<string>? DebugPortLostAfterConnect;

    public EnhancementStatus Status { get { lock (_gate) return _status; } }

    public bool IsRunning => Volatile.Read(ref _stopped) == 0 && _loop is { IsCompleted: false };

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) != 0, this);
        if (IsRunning) return;
        // 设置在本软件界面里被改动时立刻同步 Swarm 看板的语言，不必等下一轮轮询
        _options.Settings.Changed += OnSettingsChanged;
        _settingsHooked = true;
        _loop = RunAsync(_stopCts.Token);
    }

    private void OnSettingsChanged() => _ = SyncSwarmLanguageAsync();

    private async Task SyncSwarmLanguageAsync()
    {
        var settings = _options.Settings.Get();
        string language = settings.Enabled ? settings.Language : "en";
        SwarmSession[] swarms;
        lock (_gate) swarms = _swarms.Values.ToArray();
        foreach (var swarm in swarms)
        {
            try
            {
                await swarm.Client.EvaluateAsync($"globalThis.__agyLocalization?.apply({InjectionBundle.Quote(language)},false)").ConfigureAwait(false);
            }
            catch (CdpException)
            {
                // 看板刚关闭，下一轮轮询会重新接入
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.PollInterval);
        try
        {
            await PollAsync(ct).ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await PollAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常停止
        }
    }

    /// <summary>立即执行一次轮询（已有轮询在进行时等它结束）。</summary>
    public async Task CheckNowAsync(CancellationToken ct = default)
    {
        Task inFlight;
        lock (_gate)
        {
            if (_polling)
            {
                inFlight = _pollInFlight;
            }
            else
            {
                _polling = true;
                _pollInFlight = inFlight = PollCoreAsync(ct);
            }
        }
        await inFlight.ConfigureAwait(false);
    }

    /// <summary>
    /// 强制重新注入所有已接入的窗口：先让页面里的旧实例自行清理，再更新页面级持久化脚本并注入当前设置下的新脚本。
    /// 用于本软件界面修改了设置、热覆盖脚本更新、或绑定失败后用户手动重试。
    /// </summary>
    public async Task ReinjectAllAsync(CancellationToken ct = default)
    {
        List<ClientSession> sessions;
        List<SwarmSession> swarms;
        lock (_gate)
        {
            sessions = _clients.Values.ToList();
            swarms = _swarms.Values.ToList();
        }
        foreach (var session in sessions)
        {
            session.FailedBoots = 0;
            session.CompatibilityError = "";
            try
            {
                await session.Client.EvaluateAsync("globalThis.__agyPowertools?.dispose()", ct: ct).ConfigureAwait(false);
                string source = NativeSource(session);
                if (session.ScriptId.Length > 0)
                {
                    try { await session.Client.SendAsync("Page.removeScriptToEvaluateOnNewDocument", new JsonObject { ["identifier"] = session.ScriptId }, ct: ct).ConfigureAwait(false); }
                    catch (CdpException) { }
                    session.ScriptId = "";
                }
                try
                {
                    var installed = await session.Client.SendAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = source }, ct: ct).ConfigureAwait(false);
                    session.ScriptId = Text(installed, "identifier");
                }
                catch (CdpException) { }
                var result = await session.Client.EvaluateAsync(source, ct: ct).ConfigureAwait(false);
                if (result.ExceptionText is { Length: > 0 } exception) throw new CdpException(exception);
                session.LastInjectAt = Now;
            }
            catch (CdpException)
            {
                // 窗口正在跳转或已关闭，下一轮轮询会重新接入
            }
        }
        foreach (var swarm in swarms)
        {
            try
            {
                await swarm.Client.EvaluateAsync("globalThis.__agyLocalization?.dispose()", ct: ct).ConfigureAwait(false);
                await swarm.Client.EvaluateAsync(SwarmSource(), ct: ct).ConfigureAwait(false);
            }
            catch (CdpException) { }
        }
        await CheckNowAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读取所有窗口的健康状态（移植上游 health）。</summary>
    public async Task<EnhancementHealth> GetHealthAsync(CancellationToken ct = default)
    {
        await CheckNowAsync(ct).ConfigureAwait(false);
        var windows = new List<EnhancementWindowHealth>();
        string clientVersion = "", compatibilityError = "";
        bool anyHealthy = false;
        int connected;
        List<ClientSession> sessions;
        lock (_gate)
        {
            connected = _clients.Count;
            sessions = _clients.Values.ToList();
        }
        foreach (var session in sessions)
        {
            try
            {
                var info = await EvaluateHealthAsync(session, ct).ConfigureAwait(false);
                if (info.ClientVersion.Length > 0 && clientVersion.Length == 0) clientVersion = info.ClientVersion;
                if (info.Healthy) anyHealthy = true;
                else if (info.CompatibilityError.Length > 0 && compatibilityError.Length == 0) compatibilityError = info.CompatibilityError;
                windows.Add(new EnhancementWindowHealth(info.Healthy, info.Mounted, info.ConversationId, info.CompatibilityError));
            }
            catch (CdpException)
            {
                // 该窗口刚断开，跳过
            }
        }

        IReadOnlyList<PageTargetInfo> pageTargets;
        lock (_gate) pageTargets = _pageTargets;
        return new EnhancementHealth(anyHealthy, anyHealthy ? "" : compatibilityError, clientVersion, connected > 0, windows, pageTargets);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        if (_settingsHooked)
        {
            _options.Settings.Changed -= OnSettingsChanged;
            _settingsHooked = false;
        }
        _stopCts.Cancel();
        try { await _loop.ConfigureAwait(false); } catch { }

        List<ClientSession> clients;
        List<SwarmSession> swarms;
        lock (_gate)
        {
            clients = _clients.Values.ToList();
            swarms = _swarms.Values.ToList();
            _clients.Clear();
            _swarms.Clear();
        }

        foreach (var swarm in swarms)
        {
            try
            {
                if (swarm.ScriptId.Length > 0)
                    await swarm.Client.SendAsync("Page.removeScriptToEvaluateOnNewDocument", new JsonObject { ["identifier"] = swarm.ScriptId }).ConfigureAwait(false);
                await swarm.Client.SendAsync("Runtime.evaluate", new JsonObject { ["expression"] = "globalThis.__agyLocalization?.dispose()" }).ConfigureAwait(false);
            }
            catch (CdpException) { }
            await swarm.Client.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var session in clients)
        {
            try
            {
                if (session.ScriptId.Length > 0)
                    await session.Client.SendAsync("Page.removeScriptToEvaluateOnNewDocument", new JsonObject { ["identifier"] = session.ScriptId }).ConfigureAwait(false);
                await session.Client.SendAsync("Runtime.evaluate", new JsonObject { ["expression"] = "globalThis.__agyPowertools?.dispose()" }).ConfigureAwait(false);
            }
            catch (CdpException) { }
            await session.Client.DisposeAsync().ConfigureAwait(false);
        }

        PublishStatus();
    }

    private async Task PollAsync(CancellationToken ct)
    {
        Task inFlight;
        lock (_gate)
        {
            if (_polling)
            {
                inFlight = _pollInFlight;
            }
            else
            {
                _polling = true;
                _pollInFlight = inFlight = PollCoreAsync(ct);
            }
        }
        try
        {
            await inFlight.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 停止中
        }
    }

    private async Task PollCoreAsync(CancellationToken ct)
    {
        try
        {
            if (Volatile.Read(ref _stopped) != 0) return;
            if (!TryReadDebugPort(out int port, out string portError))
            {
                await DropAllSessionsAsync().ConfigureAwait(false);
                HandleDebugPortUnavailable(portError, portFileMissing: true);
                return;
            }
            var targets = await ListTargetsAsync(port, ct).ConfigureAwait(false);
            _portReachable = true;
            _everReached = true;
            _lastUnavailableLogReason = "";

            var hubs = new List<TargetInfo>();
            foreach (var target in targets)
            {
                bool isHub = TargetMatchers.IsHubTarget(target)
                    || (TargetMatchers.IsLoopbackPage(target) && IsAttachedTo(target));
                if (isHub) hubs.Add(target);
            }

            var hubIds = hubs.Select(hub => hub.Id).ToHashSet(StringComparer.Ordinal);
            var pageTargets = new List<PageTargetInfo>();
            foreach (var target in targets)
            {
                if (TargetMatchers.IsLoopbackPage(target)) pageTargets.Add(new PageTargetInfo(target.Title, hubIds.Contains(target.Id)));
            }
            _pageTargets = pageTargets;

            foreach (var target in hubs)
            {
                ClientSession? session = FindClient(target.Id);
                try
                {
                    if (session is not null && (session.Origin != target.Origin || session.Endpoint != target.WebSocketDebuggerUrl))
                    {
                        await DropClientAsync(target.Id, session).ConfigureAwait(false);
                        session = null;
                    }
                    if (session is null) await AttachAsync(target, ct).ConfigureAwait(false);
                    else await MaintainAsync(session, ct).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (session is not null
                        && session.Client.IsConnected
                        && error is CdpException
                        && error.Message.Contains("超时", StringComparison.Ordinal)
                        && ++session.ConsecutiveMaintainTimeouts < 2)
                    {
                        AppLog.Debug($"[enhancement] 窗口健康检查瞬时超时（{session.ConsecutiveMaintainTimeouts}/2），保留连接待下轮复检：{error.Message}");
                        continue;
                    }
                    await DropClientAsync(target.Id, FindClient(target.Id)).ConfigureAwait(false);
                    Report(error.Message);
                }
            }

            foreach (var stale in ClientsWhere(session => !hubIds.Contains(session.TargetId)))
                await DropClientAsync(stale.TargetId, stale).ConfigureAwait(false);

            var swarms = targets.Where(TargetMatchers.IsSwarmTarget).ToList();
            var swarmIds = swarms.Select(swarm => swarm.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var target in swarms)
            {
                SwarmSession? swarm = FindSwarm(target.Id);
                try
                {
                    if (swarm is not null && (swarm.Url != target.Url || swarm.Endpoint != target.WebSocketDebuggerUrl))
                    {
                        await DropSwarmAsync(target.Id, swarm).ConfigureAwait(false);
                        swarm = null;
                    }
                    if (swarm is null) await AttachSwarmAsync(target, ct).ConfigureAwait(false);
                    else await MaintainSwarmAsync(swarm, ct).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    await DropSwarmAsync(target.Id, FindSwarm(target.Id)).ConfigureAwait(false);
                }
            }

            foreach (var stale in SwarmsWhere(session => !swarmIds.Contains(session.TargetId)))
                await DropSwarmAsync(stale.TargetId, stale).ConfigureAwait(false);

            if (hubs.Count == 0) Report("等待 Antigravity 窗口");
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            HandleDebugPortUnavailable(error.Message);
        }
        finally
        {
            _polling = false;
            PublishStatus();
        }
    }

    private void HandleDebugPortUnavailable(string reason, bool portFileMissing = false)
    {
        _portReachable = false;
        Report("等待 Antigravity 本地调试接口");
        // 只有不可用原因变化或从已连接退回不可用时记一次日志，避免每 4 秒刷爆运行日志
        if (reason != _lastUnavailableLogReason)
        {
            _lastUnavailableLogReason = reason;
            AppLog.Debug($"[enhancement] 调试接口暂不可用：{reason}");
        }
        // 只有原因发生变化时才通知一次，避免每 4 秒刷屏
        if (!_everReached && !HasClients && !reason.Contains("超时", StringComparison.Ordinal) && reason != _lastMissingPortReason)
        {
            _lastMissingPortReason = reason;
            DebugPortMissing?.Invoke(reason);
        }
        if (_everConnectedWindow && portFileMissing && !_notifiedLostAfterConnect)
        {
            _notifiedLostAfterConnect = true;
            DebugPortLostAfterConnect?.Invoke(reason);
        }
    }

    private async Task DropAllSessionsAsync()
    {
        foreach (var client in ClientsWhere(_ => true))
            await DropClientAsync(client.TargetId, client).ConfigureAwait(false);
        foreach (var swarm in SwarmsWhere(_ => true))
            await DropSwarmAsync(swarm.TargetId, swarm).ConfigureAwait(false);
        _pageTargets = Array.Empty<PageTargetInfo>();
    }

    private async Task AttachAsync(TargetInfo target, CancellationToken ct)
    {
        var client = await ConnectAsync(target.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
        var session = new ClientSession
        {
            Client = client,
            TargetId = target.Id,
            Origin = target.Origin,
            Endpoint = target.WebSocketDebuggerUrl,
        };
        client.EventReceived += message => HandleClientEvent(session, message);
        client.Closed += () => _ = DropClientAsync(target.Id, session);

        try
        {
            var frameTree = await client.SendAsync("Page.getFrameTree", ct: ct).ConfigureAwait(false);
            session.MainFrameId = frameTree.ValueKind == JsonValueKind.Object
                && frameTree.TryGetProperty("frameTree", out var tree) && tree.ValueKind == JsonValueKind.Object
                && tree.TryGetProperty("frame", out var frame) && frame.ValueKind == JsonValueKind.Object
                && frame.TryGetProperty("id", out var frameId) && frameId.ValueKind == JsonValueKind.String
                ? frameId.GetString() ?? ""
                : "";

            lock (_gate) _clients[target.Id] = session;

            await client.SendAsync("Runtime.enable", ct: ct).ConfigureAwait(false);
            await client.SendAsync("Runtime.addBinding", new JsonObject { ["name"] = "__agyPowertoolsHost" }, ct).ConfigureAwait(false);
            var probe = await client.EvaluateAsync(HubProbeExpression, awaitPromise: true, returnByValue: true, ct: ct).ConfigureAwait(false);
            var probeValue = probe.Value;
            if (probeValue is { ValueKind: JsonValueKind.Object } value)
            {
                if (value.TryGetProperty("isHub", out var isHub) && isHub.ValueKind == JsonValueKind.False)
                {
                    lock (_gate) _clients.Remove(target.Id);
                    await client.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                var versionMatch = ClientVersionPattern.Match(Text(value, "ua"));
                session.ClientVersion = versionMatch.Success ? versionMatch.Groups[1].Value : "";
            }

            session.DeclaredNames = await DiscoverAsync(session, ct).ConfigureAwait(false);
            await client.SendAsync("Page.enable", ct: ct).ConfigureAwait(false);
            string source = NativeSource(session);
            var installed = await client.SendAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = source }, ct).ConfigureAwait(false);
            session.ScriptId = Text(installed, "identifier");
            var result = await client.EvaluateAsync(source, ct: ct).ConfigureAwait(false);
            if (result.ExceptionText is { Length: > 0 } exception) throw new CdpException(exception);
            session.LastInjectAt = Now;
            _everConnectedWindow = true;
            _notifiedLostAfterConnect = false;
            Report("已接入原生输入框");
        }
        catch
        {
            await DropClientAsync(target.Id, session).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>已接入窗口的例行检查：页面跳转或渲染出错后脚本会失效，按需恢复。</summary>
    private async Task MaintainAsync(ClientSession session, CancellationToken ct)
    {
        // 窗口正在执行 V8 调试器断点闭包桥接时，页面主线程处于暂停态，跳过本轮例行健康探测以免超时误掐连接。
        if (session.ScopeBridgeGate.CurrentCount == 0) return;

        var info = await EvaluateHealthAsync(session, ct).ConfigureAwait(false);
        session.ConsecutiveMaintainTimeouts = 0;
        session.LastHealthy = info.Healthy;
        if (info.CompatibilityError.Length > 0) session.CompatibilityError = info.CompatibilityError;
        else if (info.Healthy) session.CompatibilityError = "";
        if (info.ClientVersion.Length > 0) session.ClientVersion = info.ClientVersion;

        bool needsInjection = info.SameOrigin && (!info.Present || info.HealthyRaw == JsonValueKind.False);
        if (!needsInjection || info.Pending || info.Loading)
        {
            if (info.Healthy) session.FailedBoots = 0;
            return;
        }

        // 绑定失败（客户端升级后内部结构变了）时上游仍会每 4 秒重试一次；这里改成退避重试，避免反复扫描拖慢页面。
        bool bindingFailed = !info.Present && info.CompatibilityError.Length > 0;
        TimeSpan wait = bindingFailed ? Backoff(session.FailedBoots) : _options.MinReinjectInterval;
        if (Now - session.LastInjectAt < wait) return;

        if (bindingFailed) session.FailedBoots++;
        await InjectAsync(session, ct).ConfigureAwait(false);
        Report(bindingFailed ? $"脚本与当前客户端不兼容，已重试：{info.CompatibilityError}" : "已恢复原生输入框控件");
    }

    private static TimeSpan Backoff(int failedBoots) => failedBoots switch
    {
        0 => TimeSpan.FromSeconds(8),
        1 => TimeSpan.FromSeconds(16),
        2 => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromSeconds(60),
    };

    private async Task InjectAsync(ClientSession session, CancellationToken ct)
    {
        var result = await session.Client.EvaluateAsync(NativeSource(session), ct: ct).ConfigureAwait(false);
        if (result.ExceptionText is { Length: > 0 } exception) throw new CdpException(exception);
        session.LastInjectAt = Now;
    }

    private string NativeSource(ClientSession session) =>
        InjectionBundle.NativeSource(session.Origin, session.DeclaredNames, _options.Settings.Get().ToJson(), _options.ProjectJson, _options.ScriptOverrideDirectory);

    private async Task<IReadOnlyList<string>> DiscoverAsync(ClientSession session, CancellationToken ct)
    {
        var declarations = _options.Declarations
            ?? new NativeDeclarationCache(_options.DeclarationCacheDirectory);
        return await declarations.DiscoverAsync(session.Origin, session.ClientVersion.Length > 0 ? session.ClientVersion : "unknown", false, PageFetch(session.Client), ct).ConfigureAwait(false);
    }

    /// <summary>在页面里用 fetch 读取 /main.js，作为本地直连读取失败时的回退。</summary>
    private static NativeDeclarationCache.FetchDelegate PageFetch(ICdpConnection client) =>
        async (origin, headers, ct) =>
        {
            string fetchInit = headers.Count > 0
                ? "," + JsonSerializer.Serialize(new { headers }, Json)
                : "";
            var fetched = await client.EvaluateAsync(
                "fetch('/main.js'" + fetchInit + ").then(async r=>({status:r.status,source:r.ok?await r.text():'',headers:{etag:r.headers.get('etag')||undefined,'last-modified':r.headers.get('last-modified')||undefined}}))",
                awaitPromise: true, returnByValue: true, ct: ct).ConfigureAwait(false);
            if (fetched.ExceptionText is not null || fetched.Value is not { ValueKind: JsonValueKind.Object } value)
                throw new InvalidOperationException("页面上下文读取原生界面组件失败");
            var responseHeaders = value.TryGetProperty("headers", out var rawHeaders) && rawHeaders.ValueKind == JsonValueKind.Object ? rawHeaders : default;
            return new BundleResponse(
                value.TryGetProperty("status", out var status) && status.TryGetInt32(out int code) ? code : 0,
                Text(value, "source"),
                Text(responseHeaders, "etag") is { Length: > 0 } etag ? etag : null,
                Text(responseHeaders, "last-modified") is { Length: > 0 } modified ? modified : null);
        };

    private void HandleClientEvent(ClientSession session, JsonElement message)
    {
        try
        {
            if (!message.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String) return;
            if (!message.TryGetProperty("params", out var parameters)) return;
            switch (methodElement.GetString())
            {
                case "Runtime.executionContextCreated":
                {
                    if (!parameters.TryGetProperty("context", out var context)) return;
                    bool isDefault = context.TryGetProperty("auxData", out var auxData) && auxData.ValueKind == JsonValueKind.Object
                        && auxData.TryGetProperty("isDefault", out var defaultFlag) && defaultFlag.ValueKind == JsonValueKind.True;
                    string frameId = auxData.ValueKind == JsonValueKind.Object ? Text(auxData, "frameId") : "";
                    lock (session.Gate)
                    {
                        if (Text(context, "origin") == session.Origin && isDefault && frameId == session.MainFrameId
                            && context.TryGetProperty("id", out var id) && id.TryGetInt64(out long contextId))
                            session.Contexts.Add(contextId);
                    }
                    break;
                }
                case "Runtime.executionContextDestroyed":
                    if (parameters.TryGetProperty("executionContextId", out var destroyed) && destroyed.TryGetInt64(out long destroyedId))
                    {
                        lock (session.Gate) session.Contexts.Remove(destroyedId);
                    }
                    break;
                case "Runtime.executionContextsCleared":
                    lock (session.Gate) session.Contexts.Clear();
                    break;
                case "Runtime.bindingCalled":
                    _ = HandleBindingAsync(session, parameters);
                    break;
            }
        }
        catch (Exception error)
        {
            AppLog.Debug($"[enhancement] 处理调试事件失败：{error.Message}");
        }
    }

    private async Task HandleBindingAsync(ClientSession session, JsonElement parameters)
    {
        try
        {
            if (Text(parameters, "name") != "__agyPowertoolsHost") return;
            if (!parameters.TryGetProperty("executionContextId", out var contextElement) || !contextElement.TryGetInt64(out long contextId)) return;
            lock (session.Gate)
            {
                if (!session.Contexts.Contains(contextId)) return;
            }

            string payload = Text(parameters, "payload");
            if (payload.Length is 0 or > 65536) return;
            JsonElement request;
            try
            {
                request = JsonDocument.Parse(payload).RootElement.Clone();
            }
            catch (JsonException)
            {
                return;
            }
            if (request.ValueKind != JsonValueKind.Object
                || !request.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out long requestId))
                return;

            string method = Text(request, "method");
            JsonObject reply = method is "native.bridgeScope" or "native.installScopeHooks"
                ? await Task.Run(() => DispatchScopeBridgeAsync(session, method, request, contextId)).ConfigureAwait(false)
                : await DispatchAsync(request).ConfigureAwait(false);
            try
            {
                await session.Client.SendAsync("Runtime.evaluate", new JsonObject
                {
                    ["expression"] = $"globalThis.__agyPowertoolsReceive?.({requestId},{reply.ToJsonString(Json)})",
                    ["contextId"] = contextId,
                }).ConfigureAwait(false);
            }
            catch (CdpException)
            {
                // 页面跳转会让旧上下文失效
            }
        }
        catch (Exception error)
        {
            AppLog.Debug($"[enhancement] 处理调试绑定调用失败：{error.Message}");
        }
    }

    /// <summary>处理需要直接访问当前窗口 CDP 会话的闭包作用域桥接调用（按窗口串行执行，防止并发操作 V8 调试器）。</summary>
    private async Task<JsonObject> DispatchScopeBridgeAsync(ClientSession session, string method, JsonElement request, long contextId)
    {
        JsonObject reply;
        bool entered = false;
        try
        {
            await session.ScopeBridgeGate.WaitAsync(_stopCts.Token).ConfigureAwait(false);
            entered = true;
            if (method == "native.bridgeScope")
            {
                reply = await ClosedBundleScopeBridge.ExportClosedBundleScopeAsync(
                    session.Client, session.DeclaredNames, contextId, ct: _stopCts.Token).ConfigureAwait(false);
            }
            else
            {
                var names = new List<string>();
                if (request.TryGetProperty("names", out var namesEl) && namesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in namesEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                            names.Add(name);
                    }
                }
                reply = await ClosedBundleScopeBridge.InstallClosedBundleHooksAsync(
                    session.Client, names, contextId, ct: _stopCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            reply = new JsonObject { ["error"] = error.Message };
        }
        finally
        {
            if (entered) session.ScopeBridgeGate.Release();
        }
        Replied?.Invoke(method, reply);
        return reply;
    }

    /// <summary>应答页面的一次调用。任何异常都转成 {error}，保证页面总能收到一个对象。</summary>
    private async Task<JsonObject> DispatchAsync(JsonElement request)
    {
        string method = Text(request, "method");
        JsonObject reply;
        try
        {
            if (!_options.Settings.Get().Enabled && !AllowedWhileDisabled.Contains(method))
                throw new InvalidOperationException("Powertools 已关闭");
            reply = await _options.Rpc.HandleAsync(request, _stopCts.Token).ConfigureAwait(false)
                ?? new JsonObject { ["error"] = "不支持的操作" };
        }
        catch (Exception error)
        {
            reply = new JsonObject { ["error"] = error.Message };
        }
        Replied?.Invoke(method, reply);
        return reply;
    }

    private async Task AttachSwarmAsync(TargetInfo target, CancellationToken ct)
    {
        var client = await ConnectAsync(target.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
        var session = new SwarmSession(client, target.Id, target.Url, target.WebSocketDebuggerUrl);
        client.Closed += () => _ = DropSwarmAsync(target.Id, session);
        lock (_gate) _swarms[target.Id] = session;
        try
        {
            string source = SwarmSource();
            try
            {
                await client.SendAsync("Page.enable", ct: ct).ConfigureAwait(false);
                var installed = await client.SendAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = source }, ct).ConfigureAwait(false);
                session.ScriptId = Text(installed, "identifier");
            }
            catch (CdpException)
            {
                // 部分 iframe 目标不支持 addScriptToEvaluateOnNewDocument
            }
            var result = await client.EvaluateAsync(source, ct: ct).ConfigureAwait(false);
            if (result.ExceptionText is { Length: > 0 } exception) throw new CdpException(exception);
        }
        catch
        {
            await DropSwarmAsync(target.Id, session).ConfigureAwait(false);
            throw;
        }
    }

    private async Task MaintainSwarmAsync(SwarmSession session, CancellationToken ct)
    {
        var settings = _options.Settings.Get();
        string wanted = settings.Enabled ? settings.Language : "en";
        var check = await session.Client.EvaluateAsync(
            "({ready:Boolean(globalThis.__agyLocalization),lang:globalThis.__agyLocalization?.language||''})", returnByValue: true, ct: ct).ConfigureAwait(false);
        bool ready = false;
        string language = "";
        if (check.Value is { ValueKind: JsonValueKind.Object } value)
        {
            ready = value.TryGetProperty("ready", out var readyFlag) && readyFlag.ValueKind == JsonValueKind.True;
            language = Text(value, "lang");
        }
        if (!ready) await session.Client.EvaluateAsync(SwarmSource(), ct: ct).ConfigureAwait(false);
        else if (language != wanted)
            await session.Client.EvaluateAsync($"globalThis.__agyLocalization?.apply({InjectionBundle.Quote(wanted)},false)", ct: ct).ConfigureAwait(false);
    }

    private string SwarmSource()
    {
        var settings = _options.Settings.Get();
        return InjectionBundle.SwarmI18nSource(settings.Enabled, settings.Language, _options.ScriptOverrideDirectory);
    }

    private async Task<PageHealth> EvaluateHealthAsync(ClientSession session, CancellationToken ct)
    {
        string expression =
            "(()=>{const p=globalThis.__agyPowertools;return{sameOrigin:location.origin===" + InjectionBundle.Quote(session.Origin)
            + ",present:Boolean(p),healthy:p?.status?.healthy===true,healthyRaw:p?p.status?.healthy:null,mounted:Number(p?.status?.mounted)||0,"
            + "conversationId:p?.status?.conversationId||'',compatibilityError:globalThis.__agyCompatibilityError||'',"
            + "pending:Boolean(globalThis.__agyNativeBootPending||globalThis.__agyPowertoolsPending),loading:document.readyState==='loading',"
            + "clientVersion:(navigator.userAgent.match(/Antigravity\\/([0-9.]+)/)||[])[1]||''};})()";
        var result = await session.Client.EvaluateAsync(expression, returnByValue: true, ct: ct).ConfigureAwait(false);
        if (result.Value is not { ValueKind: JsonValueKind.Object } value)
            throw new CdpException(result.ExceptionText ?? "无法读取页面状态");
        return new PageHealth(
            SameOrigin: Flag(value, "sameOrigin"),
            Present: Flag(value, "present"),
            Healthy: Flag(value, "healthy"),
            HealthyRaw: value.TryGetProperty("healthyRaw", out var raw) ? raw.ValueKind : JsonValueKind.Undefined,
            Mounted: value.TryGetProperty("mounted", out var mounted) && mounted.TryGetInt32(out int count) ? count : 0,
            ConversationId: Text(value, "conversationId"),
            CompatibilityError: Text(value, "compatibilityError"),
            Pending: Flag(value, "pending"),
            Loading: Flag(value, "loading"),
            ClientVersion: Text(value, "clientVersion"));
    }

    private bool TryReadDebugPort(out int port, out string error)
    {
        port = 0;
        if (!File.Exists(_options.PortFile))
        {
            error = "调试端口文件不存在";
            return false;
        }
        string firstLine = File.ReadAllText(_options.PortFile).Split('\n')[0].Trim();
        if (int.TryParse(firstLine, out port) && port is >= 1 and <= 65535)
        {
            error = "";
            return true;
        }
        error = "调试端口不可用";
        return false;
    }

    private Task<IReadOnlyList<TargetInfo>> ListTargetsAsync(int port, CancellationToken ct) =>
        _options.ListTargets?.Invoke(port, ct) ?? ListTargetsHttpAsync(port, ct);

    private static async Task<IReadOnlyList<TargetInfo>> ListTargetsHttpAsync(int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        // 回环地址必须直连：用户开了系统代理时，默认的 HttpClient 可能把本机请求也送进代理。
        using var handler = new HttpClientHandler { UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await client.GetAsync(new Uri($"http://127.0.0.1:{port}/json/list"), timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"调试接口返回异常 ({(int)response.StatusCode})");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("调试接口返回格式异常");
        return TargetInfo.ListFromJson(document.RootElement);
    }

    private async Task<ICdpConnection> ConnectAsync(string webSocketDebuggerUrl, CancellationToken ct) =>
        _options.Connect is not null
            ? await _options.Connect(webSocketDebuggerUrl, ct).ConfigureAwait(false)
            : await CdpClient.ConnectAsync(webSocketDebuggerUrl, ct).ConfigureAwait(false);

    private async Task DropClientAsync(string targetId, ClientSession? session)
    {
        if (session is null) return;
        lock (_gate)
        {
            if (_clients.TryGetValue(targetId, out var current) && ReferenceEquals(current, session)) _clients.Remove(targetId);
        }
        await session.Client.DisposeAsync().ConfigureAwait(false);
    }

    private async Task DropSwarmAsync(string targetId, SwarmSession? session)
    {
        if (session is null) return;
        lock (_gate)
        {
            if (_swarms.TryGetValue(targetId, out var current) && ReferenceEquals(current, session)) _swarms.Remove(targetId);
        }
        await session.Client.DisposeAsync().ConfigureAwait(false);
    }

    private ClientSession? FindClient(string targetId)
    {
        lock (_gate) return _clients.TryGetValue(targetId, out var session) ? session : null;
    }

    private SwarmSession? FindSwarm(string targetId)
    {
        lock (_gate) return _swarms.TryGetValue(targetId, out var session) ? session : null;
    }

    private bool IsAttachedTo(TargetInfo target)
    {
        lock (_gate) return _clients.TryGetValue(target.Id, out var session) && session.Origin == target.Origin;
    }

    private bool HasClients
    {
        get { lock (_gate) return _clients.Count > 0; }
    }

    private List<ClientSession> ClientsWhere(Func<ClientSession, bool> predicate)
    {
        lock (_gate) return _clients.Values.Where(predicate).ToList();
    }

    private List<SwarmSession> SwarmsWhere(Func<SwarmSession, bool> predicate)
    {
        lock (_gate) return _swarms.Values.Where(predicate).ToList();
    }

    private void Report(string message)
    {
        if (message == _lastStatusMessage) return;
        _lastStatusMessage = message;
        AppLog.Info($"[enhancement] {message}");
    }

    private void PublishStatus()
    {
        EnhancementStatus status;
        lock (_gate)
        {
            var sessions = _clients.Values.ToList();
            bool anyHealthy = sessions.Any(session => session.LastHealthy);
            string clientVersion = sessions.Select(session => session.ClientVersion).FirstOrDefault(version => version.Length > 0) ?? "";
            string compatibilityError = sessions.Select(session => session.CompatibilityError).FirstOrDefault(error => error.Length > 0) ?? "";
            var state = sessions.Count == 0
                ? _portReachable ? EnhancementConnectionState.WaitingForClient : EnhancementConnectionState.MissingDebugPort
                : !anyHealthy && compatibilityError.Length > 0
                    ? EnhancementConnectionState.Incompatible
                    : EnhancementConnectionState.Connected;
            string scriptVersion = InjectionBundle.GetOverrideInfo(_options.ScriptOverrideDirectory).EffectiveVersion;
            status = new EnhancementStatus(state, _lastStatusMessage, sessions.Count, clientVersion, compatibilityError, scriptVersion);
            _status = status;
        }
        StatusChanged?.Invoke(status);
    }

    private DateTimeOffset Now => _options.Now?.Invoke() ?? DateTimeOffset.UtcNow;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static bool Flag(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private sealed record PageHealth(
        bool SameOrigin, bool Present, bool Healthy, JsonValueKind HealthyRaw, int Mounted, string ConversationId,
        string CompatibilityError, bool Pending, bool Loading, string ClientVersion);

    private sealed class ClientSession
    {
        public required ICdpConnection Client { get; init; }
        public required string TargetId { get; init; }
        public required string Origin { get; init; }
        public required string Endpoint { get; init; }
        public object Gate { get; } = new();
        public SemaphoreSlim ScopeBridgeGate { get; } = new(1, 1);
        public HashSet<long> Contexts { get; } = new();
        public string MainFrameId { get; set; } = "";
        public string ScriptId { get; set; } = "";
        public IReadOnlyList<string> DeclaredNames { get; set; } = Array.Empty<string>();
        public string ClientVersion { get; set; } = "";
        public string CompatibilityError { get; set; } = "";
        public bool LastHealthy { get; set; }
        public int FailedBoots { get; set; }
        public int ConsecutiveMaintainTimeouts { get; set; }
        public DateTimeOffset LastInjectAt { get; set; } = DateTimeOffset.MinValue;
    }

    private sealed class SwarmSession(ICdpConnection client, string targetId, string url, string endpoint)
    {
        public ICdpConnection Client { get; } = client;
        public string TargetId { get; } = targetId;
        public string Url { get; } = url;
        public string Endpoint { get; } = endpoint;
        public string ScriptId { get; set; } = "";
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopCts.Dispose();
    }
}
