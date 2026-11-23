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

/// <summary>
/// 一键切号编排（照搬 AM integration.rs apply_account_credentials 的事务纪律）：
/// 失败点前置——先刷新 token 再动凭据；凭据写入失败不落索引。
/// </summary>
public class SwitchService
{
    private readonly AccountStore _store;
    private readonly AppConfig _config;
    private readonly QuotaRefresher _refresher;
    private readonly VscDbInjector _injector = new();
    private readonly DeviceFingerprintService _fingerprints;

    public SwitchService(AccountStore store, AppConfig config, QuotaRefresher refresher, string dataDirectory)
    {
        _store = store;
        _config = config;
        _refresher = refresher;
        _fingerprints = new DeviceFingerprintService(dataDirectory);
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

    /// <summary>客户端状态探测：优先按各目标端 state.vscdb / agy 文件与凭据管理器反查本地账号（只读一次列表）。</summary>
    public async Task<(string? Classic, string? Ide, string? Agy)> DetectActiveAccountsAsync()
    {
        return await Task.Run(() =>
        {
            var all = _store.ListAll();
            string? ByRt(string? rt) => string.IsNullOrEmpty(rt) ? null
                : all.FirstOrDefault(a => a.Token.RefreshToken == rt)?.Id;
            string? ByEmail(string? email) => string.IsNullOrEmpty(email) ? null
                : all.FirstOrDefault(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;

            var keyringId = ByRt(KeyringStore.ReadRefreshToken());
            var agyId = ByRt(FileCredentialStore.ReadAgyRefreshToken()) ?? keyringId;

            // IDE 与 Classic 优先查各自 state.vscdb 的 onboarding 用户名，回退系统凭据管理器
            var ideDb = VscDbInjector.FindExistingDb(_config.Paths.IdeExecutable, null, ideTarget: true);
            var ideEmail = ideDb is null ? null : (VscDbInjector.ReadKey(ideDb, "agy.onboarding.lastLoginUsername")
                ?? VscDbInjector.ReadKey(ideDb, "jetski.onboarding.lastLoginUsername"));
            var ideId = ByEmail(ideEmail) ?? keyringId;

            var classicDb = VscDbInjector.FindExistingDb(_config.Paths.ClassicExecutable, null, ideTarget: false);
            var classicEmail = classicDb is null ? null : (VscDbInjector.ReadKey(classicDb, "jetski.onboarding.lastLoginUsername")
                ?? VscDbInjector.ReadKey(classicDb, "agy.onboarding.lastLoginUsername"));
            var classicId = ByEmail(classicEmail) ?? keyringId;

            return (classicId, ideId, agyId);
        });
    }

    public static string TargetName(SwitchTarget t) => t switch
    {
        SwitchTarget.Ide => "Antigravity IDE",
        SwitchTarget.Agy => "agy CLI",
        _ => "经典款 Antigravity",
    };
}
