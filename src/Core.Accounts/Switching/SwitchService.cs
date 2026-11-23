using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Common.Logging;

namespace Core.Accounts.Switching;

public enum SwitchTarget { Classic, Ide, Agy }

public record SwitchResult(bool Success, string Message, SwitchTarget Target, string? AccountId);

public record UnifiedSwitchResult(
    bool Success,
    string Message,
    string? AccountId,
    IReadOnlyList<SwitchTarget> SwitchedTargets,
    IReadOnlyList<SwitchTarget> RelaunchedTargets,
    IReadOnlyList<SwitchTarget> SkippedUninstalledTargets);

/// <summary>切号底层系统环境抽象（生产默认调用真实进程/磁盘/凭据库，单测可注入 mock 验证精确顺序）。</summary>
public interface ISwitchEnvironment
{
    InstalledClientsDiscovery DiscoverInstalled(AppConfig config);
    ProcessKiller.ClientStatus DetectRunning();
    bool FileExists(string? path);
    Task<int> CloseClientAsync(bool ideTarget, CancellationToken ct = default);
    Task PostCloseSettleAsync(CancellationToken ct = default);
    bool LaunchClient(string? exePath);
    bool WriteKeyring(TokenData token);
    bool WriteVscDb(string? exePath, string? userDataDir, bool ideTarget, Account account, VscDbInjector injector);
    bool WriteFileCredentials(TokenData token, string keyringPayload);
    bool WriteAgyCli(string keyringPayload);
    void WriteDeviceFingerprint(DeviceFingerprintService fingerprints, DeviceProfile profile, VscDbInjector injector, string? exePath);
}

internal sealed class SystemSwitchEnvironment : ISwitchEnvironment
{
    public static SystemSwitchEnvironment Instance { get; } = new();

    public InstalledClientsDiscovery DiscoverInstalled(AppConfig config)
        => ClientDiscoveryService.DiscoverInstalledClients(config);

    public ProcessKiller.ClientStatus DetectRunning()
        => ProcessKiller.Detect();

    public bool FileExists(string? path)
        => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public Task<int> CloseClientAsync(bool ideTarget, CancellationToken ct = default)
        => ProcessKiller.CloseTargetClientAsync(ideTarget, ct);

    public Task PostCloseSettleAsync(CancellationToken ct = default)
        => Task.Delay(300, ct);

    public bool LaunchClient(string? exePath)
        => ProcessKiller.TryLaunchClient(exePath);

    public bool WriteKeyring(TokenData token)
        => KeyringStore.Write(token);

    public bool WriteVscDb(string? exePath, string? userDataDir, bool ideTarget, Account account, VscDbInjector injector)
    {
        var db = VscDbInjector.FindExistingDb(exePath, userDataDir, ideTarget: ideTarget);
        if (db is null)
        {
            AppLog.Warn($"未找到 {(ideTarget ? "Antigravity IDE" : "Antigravity Desktop")} 的 state.vscdb，跳过数据库注入");
            return false;
        }
        injector.InjectToken(db, account.Token, account.Token.ProjectId);
        var key = ideTarget ? "agy.onboarding.lastLoginUsername" : "jetski.onboarding.lastLoginUsername";
        var verified = VscDbInjector.ReadKey(db, key);
        bool ok = string.Equals(verified, account.Token.Email, StringComparison.OrdinalIgnoreCase);
        if (!ok) AppLog.Warn($"{(ideTarget ? "IDE" : "Desktop")} vscdb 回读校验不一致：{verified}");
        return ok;
    }

    public bool WriteFileCredentials(TokenData token, string keyringPayload)
        => FileCredentialStore.WriteAll(token, keyringPayload);

    public bool WriteAgyCli(string keyringPayload)
        => FileCredentialStore.WriteAgyCli(keyringPayload);

    public void WriteDeviceFingerprint(DeviceFingerprintService fingerprints, DeviceProfile profile, VscDbInjector injector, string? exePath)
    {
        fingerprints.CaptureGlobalOriginal();
        fingerprints.WriteAll(profile, injector, exePath);
    }
}

/// <summary>
/// 一键切号编排（照搬 AM integration.rs apply_account_credentials 的事务纪律）：
/// 失败点前置——先刷新 token 再动凭据；凭据写入失败不落索引。
/// 全端切号策略：仅切换本机已安装的客户端；若有对应程序正在运行，先关闭 → 写入新凭据 → 重新拉起之前打开的程序；未打开的程序绝不自动打开。
/// </summary>
public class SwitchService
{
    private readonly AccountStore _store;
    private readonly AppConfig _config;
    private readonly QuotaRefresher _refresher;
    private readonly VscDbInjector _injector = new();
    private readonly DeviceFingerprintService _fingerprints;
    private readonly ISwitchEnvironment _env;

    public SwitchService(
        AccountStore store,
        AppConfig config,
        QuotaRefresher refresher,
        string dataDirectory,
        ISwitchEnvironment? environment = null)
    {
        _store = store;
        _config = config;
        _refresher = refresher;
        _fingerprints = new DeviceFingerprintService(dataDirectory);
        _env = environment ?? SystemSwitchEnvironment.Instance;
    }

    /// <summary>
    /// 一键全端切号：
    /// 1. 仅针对本机真实已安装的客户端（Desktop / IDE / agy CLI），跳过未安装项；
    /// 2. 先刷新 token（失败即中止，不关闭任何运行中程序）；
    /// 3. 若已安装的 GUI 客户端当前正在运行，先完整关闭释放文件/数据库锁；
    /// 4. 仅向已安装客户端写入新凭据与指纹；
    /// 5. 仅重新启动切号前原本处于运行状态的程序（原先未打开的程序绝不自动拉起）。
    /// </summary>
    public async Task<UnifiedSwitchResult> SwitchAllInstalledAsync(Account account, CancellationToken ct = default)
    {
        var empty = Array.Empty<SwitchTarget>();
        if (account.IsBanned)
            return new UnifiedSwitchResult(false, "账号已被封禁，无法切换", account.Id, empty, empty, empty);

        // 1. 探测已安装客户端与运行态
        var installed = await Task.Run(() => _env.DiscoverInstalled(_config), ct);
        var running = await Task.Run(() => _env.DetectRunning(), ct);

        bool hasClassic = installed.Classic.IsFound || running.ClassicRunning;
        bool hasIde = installed.Ide.IsFound || running.IdeRunning;
        bool hasCli = installed.Cli.IsFound;

        var skipped = new List<SwitchTarget>();
        if (!hasClassic) skipped.Add(SwitchTarget.Classic);
        if (!hasIde) skipped.Add(SwitchTarget.Ide);
        if (!hasCli) skipped.Add(SwitchTarget.Agy);

        if (!hasClassic && !hasIde && !hasCli)
        {
            return new UnifiedSwitchResult(
                false,
                "未检测到已安装的 Antigravity 客户端，请先安装或在「系统设置」中手动指定客户端路径",
                account.Id, empty, empty, skipped);
        }

        // 2. 失败点前置：先确保 token 有效，避免白白关闭正在运行的程序
        var tokenState = await _refresher.EnsureFreshTokenWithStatusAsync(account, acc => Task.Run(() => _store.Save(acc)));
        if (!tokenState.Success)
        {
            var reason = tokenState.ConfirmedInvalidGrant
                ? "token 刷新失败（refresh_token 已失效），请重新授权该账号"
                : $"token 刷新失败（{tokenState.Error ?? "网络异常"}），未禁用账号，请检查网络或代理设置";
            return new UnifiedSwitchResult(false, reason, account.Id, empty, empty, skipped);
        }

        try
        {
            bool wasClassicRunning = hasClassic && running.ClassicRunning;
            bool wasIdeRunning = hasIde && running.IdeRunning;

            string? classicExe = FirstExisting(running.ClassicExePath, installed.Classic.PrimaryPath, _config.Paths.ClassicExecutable);
            string? ideExe = FirstExisting(running.IdeExePath, installed.Ide.PrimaryPath, _config.Paths.IdeExecutable);

            // 3. 先关闭当前正在运行的已安装客户端，彻底释放 state.vscdb 锁并防止退出钩子回写旧凭据
            bool closedAny = false;
            if (wasClassicRunning)
            {
                await _env.CloseClientAsync(ideTarget: false, ct);
                closedAny = true;
            }
            if (wasIdeRunning)
            {
                await _env.CloseClientAsync(ideTarget: true, ct);
                closedAny = true;
            }
            if (closedAny)
                await _env.PostCloseSettleAsync(ct);

            // 4. 仅向已安装客户端写入凭据
            var keyringPayload = KeyringStore.BuildPayload(account.Token);
            bool keyringOk = _env.WriteKeyring(account.Token);
            if (!keyringOk)
                AppLog.Warn("系统凭据管理器写入失败（目标客户端可能读取不到新凭据）");

            if (account.DeviceProfile is { } fp)
            {
                if (hasClassic)
                    _env.WriteDeviceFingerprint(_fingerprints, fp, _injector, classicExe);
                if (hasIde)
                    _env.WriteDeviceFingerprint(_fingerprints, fp, _injector, ideExe);
            }

            var switched = new List<SwitchTarget>();
            var failedTargets = new List<string>();
            bool wroteFileCreds = false;

            if (hasClassic)
            {
                bool dbOk = _env.WriteVscDb(classicExe, null, ideTarget: false, account, _injector);
                bool fileOk = _env.WriteFileCredentials(account.Token, keyringPayload);
                wroteFileCreds = true;
                if (dbOk || keyringOk || fileOk)
                    switched.Add(SwitchTarget.Classic);
                else
                    failedTargets.Add(TargetName(SwitchTarget.Classic));
            }

            if (hasIde)
            {
                bool dbOk = _env.WriteVscDb(ideExe, running.IdeUserDataDir, ideTarget: true, account, _injector);
                if (!wroteFileCreds)
                    _env.WriteFileCredentials(account.Token, keyringPayload);
                if (dbOk || keyringOk)
                    switched.Add(SwitchTarget.Ide);
                else
                    failedTargets.Add(TargetName(SwitchTarget.Ide));
            }

            if (hasCli)
            {
                bool cliFileOk = _env.WriteAgyCli(keyringPayload);
                if (keyringOk || cliFileOk)
                    switched.Add(SwitchTarget.Agy);
                else
                    failedTargets.Add(TargetName(SwitchTarget.Agy));
            }

            if (switched.Count == 0)
            {
                return new UnifiedSwitchResult(
                    false,
                    $"凭据写入全部失败（{string.Join("、", failedTargets)}）",
                    account.Id, empty, empty, skipped);
            }

            // 5. 仅重新拉起切号前原本处于打开状态的程序（未打开的绝不自动打开）
            var relaunched = new List<SwitchTarget>();
            var relaunchFailed = new List<string>();
            if (wasClassicRunning)
            {
                if (_env.LaunchClient(classicExe)) relaunched.Add(SwitchTarget.Classic);
                else relaunchFailed.Add(TargetName(SwitchTarget.Classic));
            }
            if (wasIdeRunning)
            {
                if (_env.LaunchClient(ideExe)) relaunched.Add(SwitchTarget.Ide);
                else relaunchFailed.Add(TargetName(SwitchTarget.Ide));
            }

            // 6. 落索引 + last_used + 配置记忆（仅记录本次实际切换的已安装端）
            account.LastUsed = Account.NowSec();
            _store.Save(account);
            _store.SetCurrentAccount(
                classic: switched.Contains(SwitchTarget.Classic) ? account.Id : null,
                ide: switched.Contains(SwitchTarget.Ide) ? account.Id : null,
                agy: switched.Contains(SwitchTarget.Agy) ? account.Id : null);

            if (switched.Contains(SwitchTarget.Classic)) _config.Switch.CurrentClassicAccountId = account.Id;
            if (switched.Contains(SwitchTarget.Ide)) _config.Switch.CurrentIdeAccountId = account.Id;
            if (switched.Contains(SwitchTarget.Agy)) _config.Switch.CurrentAgyAccountId = account.Id;

            var switchedText = string.Join(" + ", switched.Select(TargetName));
            string detail;
            if (relaunched.Count > 0 && relaunchFailed.Count == 0)
            {
                detail = $"已自动关闭并重新打开 {string.Join("、", relaunched.Select(TargetName))}";
            }
            else if (relaunched.Count > 0 && relaunchFailed.Count > 0)
            {
                detail = $"已重新打开 {string.Join("、", relaunched.Select(TargetName))}；{string.Join("、", relaunchFailed)} 请手动打开";
            }
            else if (relaunchFailed.Count > 0)
            {
                detail = $"已关闭 {string.Join("、", relaunchFailed)} 并写入新凭据，未能定位启动路径，请手动打开";
            }
            else
            {
                detail = "对应客户端当前未运行，下次打开即生效";
            }

            if (failedTargets.Count > 0)
                detail += $"（部分失败：{string.Join("、", failedTargets)}）";

            var msg = $"已切换至 {account.DisplayName}（{switchedText}）· {detail}";
            AppLog.Info($"[全端切号] {msg}");
            return new UnifiedSwitchResult(true, msg, account.Id, switched, relaunched, skipped);
        }
        catch (Exception ex)
        {
            AppLog.Error($"[全端切号] 失败：{ex.Message}", ex);
            return new UnifiedSwitchResult(false, $"切号失败：{ex.Message}", account.Id, empty, empty, skipped);
        }
    }

    private string? FirstExisting(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (_env.FileExists(c)) return c!.Trim();
        }
        return null;
    }

    /// <summary>切号主流程。</summary>
    public async Task<SwitchResult> SwitchAsync(Account account, SwitchTarget target)
    {
        if (account.IsBanned)
            return new SwitchResult(false, "账号已被封禁，无法切换", target, account.Id);

        // 1. 先刷新 token（失败即中止，绝不破坏当前凭据；区分网络临时失败与凭据失效）
        var tokenState = await _refresher.EnsureFreshTokenWithStatusAsync(account, acc => Task.Run(() => _store.Save(acc)));
        if (!tokenState.Success)
        {
            var reason = tokenState.ConfirmedInvalidGrant
                ? "token 刷新失败（refresh_token 已失效），请重新授权该账号"
                : $"token 刷新失败（{tokenState.Error ?? "网络异常"}），未禁用账号，请检查网络或代理设置";
            return new SwitchResult(false, reason, target, account.Id);
        }

        try
        {
            var status = ProcessKiller.Detect();
            var fallbackDesktop = _config.Proxy?.Targets?.DesktopPath;
            var ideExe = !string.IsNullOrWhiteSpace(_config.Paths.IdeExecutable)
                ? _config.Paths.IdeExecutable
                : (fallbackDesktop is not null && fallbackDesktop.Contains("IDE", StringComparison.OrdinalIgnoreCase) ? fallbackDesktop : null);
            var classicExe = !string.IsNullOrWhiteSpace(_config.Paths.ClassicExecutable)
                ? _config.Paths.ClassicExecutable
                : (fallbackDesktop is not null && !fallbackDesktop.Contains("IDE", StringComparison.OrdinalIgnoreCase) ? fallbackDesktop : null);

            // 预快照运行中客户端的可执行路径，防止降级重启时找不到可执行文件
            string? ResolveLaunchExe(bool isIdeTarget)
            {
                var runningExe = isIdeTarget ? status.IdeExePath : status.ClassicExePath;
                if (!string.IsNullOrWhiteSpace(runningExe) && File.Exists(runningExe)) return runningExe;
                var cfgExe = isIdeTarget ? ideExe : classicExe;
                if (!string.IsNullOrWhiteSpace(cfgExe) && File.Exists(cfgExe)) return cfgExe;
                var discovered = ClientDiscoveryService.DiscoverDesktop(fallbackDesktop).PrimaryPath;
                return !string.IsNullOrWhiteSpace(discovered) && File.Exists(discovered) ? discovered : null;
            }

            // 2. 首次写入凭据（失败点前置：全部失败立即中止）
            var (writeOk, writeError) = WriteCredentialsForTarget(account, target, ideExe, classicExe, status.IdeUserDataDir);
            if (!writeOk)
                return new SwitchResult(false, writeError ?? "凭据写入失败", target, account.Id);

            string modeNote = "";
            if (target == SwitchTarget.Agy)
            {
                modeNote = "立即生效，无需重启";
            }
            else
            {
                bool isIde = target == SwitchTarget.Ide;
                bool isRunning = isIde ? status.IdeRunning : status.ClassicRunning;
                if (!isRunning)
                {
                    modeNote = "客户端未运行，下次启动即生效";
                }
                else
                {
                    // 优先无感热切：先写凭据 → 精准杀目标 language_server/agy 子进程 → 二次补写防旧 token 回写 → 等待 supervisor 拉起
                    var (killedCount, killedPids) = ProcessKiller.KillLanguageServerSubprocesses(isIde);
                    bool hotSwitched = false;

                    if (killedCount > 0)
                    {
                        // 杀子进程后立刻二次补写（消除写凭据→杀进程几十毫秒窗口内旧子进程回写旧凭据的竞态）
                        var (reOk, reErr) = WriteCredentialsForTarget(account, target, ideExe, classicExe, status.IdeUserDataDir);
                        if (!reOk)
                            AppLog.Warn($"[热切号] 杀子进程后二次补写失败（首次写入已就位）：{reErr}");

                        bool respawned = await ProcessKiller.WaitForLanguageServerRespawnAsync(isIde, killedPids, timeoutSeconds: 12);
                        if (respawned)
                        {
                            hotSwitched = true;
                            modeNote = $"已无感热切（原地重启 {killedCount} 个子进程，无需重启主窗口）";
                            AppLog.Info($"[热切号] {account.DisplayName} → {TargetName(target)} 成功，子进程已原地拉起");
                        }
                        else
                        {
                            AppLog.Warn($"[热切号] 子进程在 12 秒内未恢复，准备按设置处理降级");
                        }
                    }
                    else
                    {
                        AppLog.Info($"[热切号] 未定位到 {TargetName(target)} 的 language_server/agy 子进程");
                    }

                    if (!hotSwitched)
                    {
                        if (_config.Switch.AutoRestartOnHotSwitchFail)
                        {
                            var launchExe = ResolveLaunchExe(isIde);
                            await ProcessKiller.CloseTargetClientAsync(isIde);
                            // 关闭主进程后重新断言写入凭据，彻底消除客户端退出钩子回写陈旧 token
                            var (afterCloseOk, afterCloseErr) = WriteCredentialsForTarget(account, target, ideExe, classicExe, status.IdeUserDataDir);
                            if (!afterCloseOk)
                                AppLog.Warn($"[切号降级重启] 关进程后补写失败：{afterCloseErr}");

                            bool launched = ProcessKiller.TryLaunchClient(launchExe);
                            modeNote = launched
                                ? (killedCount > 0 ? "热切子进程未恢复，已自动重启客户端生效" : "未命中可热切子进程，已自动重启客户端生效")
                                : "已关闭目标客户端并写入新凭据，请手动重新打开";
                        }
                        else
                        {
                            modeNote = killedCount > 0
                                ? "子进程未在 12 秒内恢复，请手动重启客户端生效"
                                : "未命中可热切子进程，凭据已写入，请手动重启客户端生效";
                        }
                    }
                }
            }

            // 4. 落索引 + last_used + 配置记忆
            account.LastUsed = Account.NowSec();
            _store.Save(account);
            _store.SetCurrentAccount(
                classic: target == SwitchTarget.Classic ? account.Id : null,
                ide: target == SwitchTarget.Ide ? account.Id : null,
                agy: target == SwitchTarget.Agy ? account.Id : null);

            if (target == SwitchTarget.Classic) _config.Switch.CurrentClassicAccountId = account.Id;
            else if (target == SwitchTarget.Ide) _config.Switch.CurrentIdeAccountId = account.Id;
            else if (target == SwitchTarget.Agy) _config.Switch.CurrentAgyAccountId = account.Id;

            AppLog.Info($"切号成功：{account.DisplayName} → {target}（{modeNote}）");
            return new SwitchResult(true, $"已切换 {account.DisplayName} → {TargetName(target)}（{modeNote}）", target, account.Id);
        }
        catch (Exception ex)
        {
            AppLog.Error($"切号失败：{ex.Message}", ex);
            return new SwitchResult(false, $"切号失败：{ex.Message}", target, account.Id);
        }
    }

    private (bool Ok, string? Error) WriteCredentialsForTarget(
        Account account, SwitchTarget target, string? ideExe, string? classicExe, string? ideUserDataDir)
    {
        // 设备指纹（首次切换前捕获原始基线 device_original.json；账号有绑定则写）
        if (account.DeviceProfile is { } fp)
        {
            _fingerprints.CaptureGlobalOriginal();
            _fingerprints.WriteAll(fp, _injector, target == SwitchTarget.Classic ? (classicExe ?? ideExe) : (ideExe ?? classicExe));
        }

        // 系统凭据管理器（agy 与 IDE 2.6.0+ 共用真理源）
        var keyringPayload = KeyringStore.BuildPayload(account.Token);
        bool keyringOk = KeyringStore.Write(account.Token);
        if (!keyringOk)
            AppLog.Warn("系统凭据管理器写入失败（目标客户端可能读取不到新凭据）");

        switch (target)
        {
            case SwitchTarget.Ide:
            {
                var db = VscDbInjector.FindExistingDb(ideExe, ideUserDataDir, ideTarget: true);
                bool dbOk = false;
                if (db is not null)
                {
                    _injector.InjectToken(db, account.Token, account.Token.ProjectId);
                    var verified = VscDbInjector.ReadKey(db, "agy.onboarding.lastLoginUsername");
                    dbOk = string.Equals(verified, account.Token.Email, StringComparison.OrdinalIgnoreCase);
                    if (!dbOk) AppLog.Warn($"IDE vscdb 回读校验不一致：{verified}");
                }
                else
                {
                    AppLog.Warn("未找到 Antigravity IDE 的 state.vscdb，跳过数据库注入");
                }

                FileCredentialStore.WriteAll(account.Token, keyringPayload);
                return (!dbOk && !keyringOk)
                    ? (false, "IDE 凭据写入全部失败（vscdb 未找到且凭据管理器写入被拒）")
                    : (true, null);
            }
            case SwitchTarget.Agy:
            {
                var fileOk = FileCredentialStore.WriteAgyCli(keyringPayload);
                if (!keyringOk && !fileOk)
                    return (false, "agy CLI 凭据写入全部失败");
                if (!fileOk)
                    AppLog.Warn("agy CLI 文件凭据写入失败，仅依赖凭据管理器");
                return (true, null);
            }
            case SwitchTarget.Classic:
            default:
            {
                var db = VscDbInjector.FindExistingDb(classicExe, null, ideTarget: false);
                bool dbOk = false;
                if (db is not null)
                {
                    _injector.InjectToken(db, account.Token, account.Token.ProjectId);
                    var verified = VscDbInjector.ReadKey(db, "jetski.onboarding.lastLoginUsername");
                    dbOk = string.Equals(verified, account.Token.Email, StringComparison.OrdinalIgnoreCase);
                    if (!dbOk) AppLog.Warn($"经典款 vscdb 回读校验不一致：{verified}");
                }
                bool fileOk = FileCredentialStore.WriteAll(account.Token, keyringPayload);
                return (!dbOk && !keyringOk && !fileOk)
                    ? (false, "经典款 Antigravity 凭据写入全部失败")
                    : (true, null);
            }
        }
    }

    /// <summary>客户端安装态 + 当前登录账号一次探测（未安装的客户端直接返回 null，不再误读残留数据目录或共享凭据库）。</summary>
    public async Task<(InstalledClientsDiscovery Installed, string? Classic, string? Ide, string? Agy)> DetectClientStatesAsync()
    {
        return await Task.Run(() =>
        {
            var installed = _env.DiscoverInstalled(_config);
            var running = _env.DetectRunning();
            bool hasClassic = installed.Classic.IsFound || running.ClassicRunning;
            bool hasIde = installed.Ide.IsFound || running.IdeRunning;
            bool hasCli = installed.Cli.IsFound;

            var all = _store.ListAll();
            string? ByRt(string? rt) => string.IsNullOrEmpty(rt) ? null
                : all.FirstOrDefault(a => a.Token.RefreshToken == rt)?.Id;
            string? ByEmail(string? email) => string.IsNullOrEmpty(email) ? null
                : all.FirstOrDefault(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
            string? ById(string? id) => string.IsNullOrEmpty(id) ? null
                : all.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase))?.Id;

            var keyringId = (hasClassic || hasIde || hasCli) ? ByRt(KeyringStore.ReadRefreshToken()) : null;

            string? agyId = null;
            if (hasCli)
                agyId = ByRt(FileCredentialStore.ReadAgyRefreshToken()) ?? keyringId ?? ById(_config.Switch.CurrentAgyAccountId);

            string? ideId = null;
            if (hasIde)
            {
                var ideExe = installed.Ide.PrimaryPath ?? _config.Paths.IdeExecutable;
                var ideDb = VscDbInjector.FindExistingDb(ideExe, running.IdeUserDataDir, ideTarget: true);
                var ideEmail = ideDb is null ? null : (VscDbInjector.ReadKey(ideDb, "agy.onboarding.lastLoginUsername")
                    ?? VscDbInjector.ReadKey(ideDb, "jetski.onboarding.lastLoginUsername"));
                ideId = ByEmail(ideEmail) ?? keyringId ?? ById(_config.Switch.CurrentIdeAccountId);
            }

            string? classicId = null;
            if (hasClassic)
            {
                var classicExe = installed.Classic.PrimaryPath ?? _config.Paths.ClassicExecutable;
                var classicDb = VscDbInjector.FindExistingDb(classicExe, null, ideTarget: false);
                var classicEmail = classicDb is null ? null : (VscDbInjector.ReadKey(classicDb, "jetski.onboarding.lastLoginUsername")
                    ?? VscDbInjector.ReadKey(classicDb, "agy.onboarding.lastLoginUsername"));
                classicId = ByEmail(classicEmail) ?? keyringId ?? ById(_config.Switch.CurrentClassicAccountId);
            }

            return (installed, classicId, ideId, agyId);
        });
    }

    /// <summary>客户端状态探测：优先按各目标端 state.vscdb / agy 文件与凭据管理器反查本地账号（只读一次列表）。</summary>
    public async Task<(string? Classic, string? Ide, string? Agy)> DetectActiveAccountsAsync()
    {
        var (_, classic, ide, agy) = await DetectClientStatesAsync();
        return (classic, ide, agy);
    }

    public static string TargetName(SwitchTarget t) => t switch
    {
        SwitchTarget.Ide => "Antigravity IDE",
        SwitchTarget.Agy => "agy CLI",
        _ => "Antigravity Desktop",
    };
}
