using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Common.Config;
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

        // 1. 先刷新 token（失败即中止，绝不破坏当前凭据）
        var fresh = await _refresher.EnsureFreshTokenAsync(account, acc => Task.Run(() => _store.Save(acc)));
        if (!fresh)
            return new SwitchResult(false, "token 刷新失败（refresh_token 已失效），请重新授权该账号", target, account.Id);

        try
        {
            var status = ProcessKiller.Detect();

            // 2. 设备指纹（有绑定则写，无绑定跳过）
            if (account.DeviceProfile is { } fp)
            {
                _fingerprints.WriteAll(fp, _injector, _config.Paths.IdeExecutable);
            }

            // 3. 凭据写入（按目标分发；统一先写系统凭据管理器——agy 与 IDE 2.6.0+ 共用真理源）
            var keyringPayload = KeyringStore.BuildPayload(account.Token);
            bool keyringOk = KeyringStore.Write(account.Token);
            if (!keyringOk)
                AppLog.Warn("系统凭据管理器写入失败（目标客户端可能读取不到新凭据）");

            switch (target)
            {
                case SwitchTarget.Ide:
                {
                    // state.vscdb 注入（IDE 命名变体）
                    var db = VscDbInjector.FindExistingDb(_config.Paths.IdeExecutable, null, ideTarget: true);
                    bool dbOk = false;
                    if (db is not null)
                    {
                        _injector.InjectToken(db, account.Token, account.Token.ProjectId);
                        dbOk = true;
                    }
                    else
                    {
                        AppLog.Warn("未找到 Antigravity IDE 的 state.vscdb，跳过数据库注入");
                    }

                    // 文件凭据回退
                    FileCredentialStore.WriteAll(account.Token, keyringPayload);

                    // 热切：杀 language_server 让 supervisor 拉起
                    if (status.IdeRunning) ProcessKiller.RestartLanguageServers();

                    if (!dbOk && !keyringOk)
                        return new SwitchResult(false, "IDE 凭据写入全部失败（vscdb 未找到且凭据管理器写入被拒）", target, account.Id);
                    break;
                }
                case SwitchTarget.Agy:
                {
                    var fileOk = FileCredentialStore.WriteAgyCli(keyringPayload);
                    if (!keyringOk && !fileOk)
                        return new SwitchResult(false, "agy CLI 凭据写入全部失败", target, account.Id);
                    if (!fileOk)
                        AppLog.Warn("agy CLI 文件凭据写入失败，仅依赖凭据管理器");
                    break;
                }
                case SwitchTarget.Classic:
                default:
                {
                    // 经典款：新版本（≥2.0）走凭据管理器；旧版 SQLite 与 IDE 同构（Antigravity 目录）
                    var db = VscDbInjector.FindExistingDb(_config.Paths.ClassicExecutable, null, ideTarget: false);
                    if (db is not null)
                        _injector.InjectToken(db, account.Token, account.Token.ProjectId);
                    FileCredentialStore.WriteAll(account.Token, keyringPayload);
                    break;
                }
            }

            // 4. 落索引 + last_used
            account.LastUsed = Account.NowSec();
            _store.Save(account);
            _store.SetCurrentAccount(
                classic: target == SwitchTarget.Classic ? account.Id : null,
                ide: target == SwitchTarget.Ide ? account.Id : null,
                agy: target == SwitchTarget.Agy ? account.Id : null);

            AppLog.Info($"切号成功：{account.DisplayName} → {target}");
            return new SwitchResult(true, $"已切换 {account.DisplayName} → {TargetName(target)}", target, account.Id);
        }
        catch (Exception ex)
        {
            AppLog.Error($"切号失败：{ex.Message}", ex);
            return new SwitchResult(false, $"切号失败：{ex.Message}", target, account.Id);
        }
    }

    /// <summary>客户端状态探测：凭据管理器 / agy CLI 文件中的 refresh_token 反查本地账号。</summary>
    public async Task<(string? Classic, string? Ide, string? Agy)> DetectActiveAccountsAsync()
    {
        return await Task.Run(() =>
        {
            var keyringRt = KeyringStore.ReadRefreshToken();
            var agyRt = FileCredentialStore.ReadAgyRefreshToken();
            string? ByRt(string? rt) => rt is null ? null : _store.ListAll()
                .FirstOrDefault(a => a.Token.RefreshToken == rt)?.Id;
            return (ByRt(keyringRt), ByRt(keyringRt), ByRt(agyRt));
        });
    }

    public static string TargetName(SwitchTarget t) => t switch
    {
        SwitchTarget.Ide => "Antigravity IDE",
        SwitchTarget.Agy => "agy CLI",
        _ => "经典款 Antigravity",
    };
}
