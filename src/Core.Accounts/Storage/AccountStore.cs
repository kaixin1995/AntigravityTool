using System.Text.Json;
using Core.Accounts.Models;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.Storage;

/// <summary>
/// 双层账号存储（照搬 AM modules/account.rs）：
/// accounts/{uuid}.json 实体文件为唯一权威 + accounts.json 轻量索引。
/// 全部写入走原子替换，索引损坏自动回退 .bak / 重建。
/// </summary>
public class AccountStore
{
    private sealed record CachedEntry(DateTime LastWriteUtc, long Length, Account Snapshot);

    private readonly string _accountsDir;
    private readonly string _indexPath;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly Dictionary<string, CachedEntry> _fileCache = new(StringComparer.OrdinalIgnoreCase);

    internal int DiskReadCount { get; private set; }

    public event Action? Changed;

    public AccountStore(string dataDirectory)
    {
        _accountsDir = Path.Combine(dataDirectory, "accounts");
        Directory.CreateDirectory(_accountsDir);
        _indexPath = Path.Combine(dataDirectory, "accounts.json");
    }

    private string AccountPath(string id) => Path.Combine(_accountsDir, $"{id}.json");

    // ---------- 读取 ----------

    /// <summary>纯读列出全部账号（命中写穿缓存时零读盘、零 JSON 反序列化；外部改盘自动失效重载）。</summary>
    public List<Account> ListAll()
    {
        _indexLock.Wait();
        try
        {
            return ListAllNoLock();
        }
        finally { _indexLock.Release(); }
    }

    public Account? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)
            || id.Contains(Path.DirectorySeparatorChar)
            || id.Contains(Path.AltDirectorySeparatorChar)
            || id.Contains(".."))
            return null;

        _indexLock.Wait();
        try
        {
            return LoadOrGetCachedLocked(AccountPath(id));
        }
        finally { _indexLock.Release(); }
    }

    public Account? FindByEmail(string email)
    {
        var norm = email.Trim().ToLowerInvariant();
        return ListAll().FirstOrDefault(a => a.Email.Trim().ToLowerInvariant() == norm);
    }

    private Account? LoadOrGetCachedLocked(string path)
    {
        var fi = new FileInfo(path);
        if (fi.Exists)
        {
            var mtime = fi.LastWriteTimeUtc;
            var len = fi.Length;
            if (_fileCache.TryGetValue(path, out var hit) && hit.LastWriteUtc == mtime && hit.Length == len)
                return hit.Snapshot.DeepClone();

            var loaded = TryLoadAccount(path);
            if (loaded is not null)
            {
                _fileCache[path] = new CachedEntry(mtime, len, loaded);
                return loaded.DeepClone();
            }
            _fileCache.Remove(path);
            return null;
        }

        _fileCache.Remove(path);
        // 主文件缺失时仍尝试 .bak 自愈
        return TryLoadAccount(path);
    }

    private void UpdateCacheAfterWriteLocked(string path, Account account)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
            {
                SelfHeal(account);
                _fileCache[path] = new CachedEntry(fi.LastWriteTimeUtc, fi.Length, account.DeepClone());
            }
        }
        catch
        {
            _fileCache.Remove(path);
        }
    }

    private Account? TryLoadAccount(string path)
    {
        DiskReadCount++;
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var json = File.ReadAllText(candidate);
                if (string.IsNullOrWhiteSpace(json)) continue;
                var acc = JsonSerializer.Deserialize<Account>(json, JsonOpts.Default);
                if (acc is null || string.IsNullOrEmpty(acc.Id)) continue;
                SelfHeal(acc);
                return acc;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"账号文件解析失败 {candidate}：{ex.Message}");
            }
        }
        // trailing-character 自愈：截掉尾部损坏字节重试
        try
        {
            var raw = File.ReadAllText(path);
            for (int cut = 1; cut <= 3; cut++)
            {
                if (raw.Length <= cut) break;
                try
                {
                    var acc = JsonSerializer.Deserialize<Account>(raw[..^cut], JsonOpts.Default);
                    if (acc is not null)
                    {
                        AppLog.Warn($"账号文件尾部损坏已自愈：{path}（截断 {cut} 字符）");
                        SelfHeal(acc);
                        return acc;
                    }
                }
                catch { /* 继续 */ }
            }
        }
        catch { /* ignore */ }
        return null;
    }

    private static void SelfHeal(Account acc)
    {
        if (string.IsNullOrEmpty(acc.Token.OauthClientKey))
            acc.Token.OauthClientKey = "antigravity_personal";
        if (acc.Priority is < 1 or > 100) acc.Priority = 50;
        if (acc.CreatedAt == 0) acc.CreatedAt = Account.NowSec();
        acc.ForbiddenModels ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    // ---------- 写入 ----------

    public Account Upsert(string email, string? name, TokenData token)
    {
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new ArgumentException("refresh_token 为空");
        if (!token.RefreshToken.StartsWith("1//"))
            AppLog.Warn($"refresh_token 未以 1// 开头（{email}），可能不是标准 Google OAuth 凭据");

        Account? existing = null;
        _indexLock.Wait();
        try
        {
            var norm = email.Trim().ToLowerInvariant();
            foreach (var file in Directory.EnumerateFiles(_accountsDir, "*.json"))
            {
                var acc = LoadOrGetCachedLocked(file);
                if (acc is null) continue;
                if (acc.Email.Trim().ToLowerInvariant() == norm) { existing = acc; break; }
            }

            if (existing is null)
            {
                existing = new Account
                {
                    Id = Guid.NewGuid().ToString(),
                    Email = email.Trim(),
                    Name = name ?? "",
                    CreatedAt = Account.NowSec(),
                };
            }

            var credChanged = existing.Token.RefreshToken != token.RefreshToken;
            existing.Token = token;
            existing.Token.Email = existing.Email;
            if (!string.IsNullOrEmpty(name)) existing.Name = name;
            if (credChanged && existing.Disabled && existing.IsOauthInvalid)
            {
                existing.Disabled = false;
                existing.DisabledReason = null;
                existing.DisabledAt = null;
                AppLog.Info($"账号 {existing.Email} 凭据已更新，自动解除禁用");
            }

            SaveLocked(existing);
        }
        finally { _indexLock.Release(); }

        NotifyChanged();
        return existing;
    }

    public void Save(Account account)
    {
        _indexLock.Wait();
        try { SaveLocked(account); }
        finally { _indexLock.Release(); }
        NotifyChanged();
    }

    /// <summary>仅原子落盘单个账号实体（供全量刷新使用，末端统一调用 CommitIndexAndNotify 一次重建索引）。</summary>
    public void SaveEntityOnly(Account account)
    {
        _indexLock.Wait();
        try
        {
            var path = AccountPath(account.Id);
            var json = JsonSerializer.Serialize(account, JsonOpts.Default);
            AtomicFile.WriteText(path, json);
            UpdateCacheAfterWriteLocked(path, account);
        }
        finally { _indexLock.Release(); }
    }

    /// <summary>批量写入后统一重建索引并触发一次 Changed 通知（避免全量刷新反复刷盘与重绘托盘）。</summary>
    public void CommitIndexAndNotify()
    {
        _indexLock.Wait();
        try { RebuildIndexLocked(ListAllNoLock()); }
        finally { _indexLock.Release(); }
        NotifyChanged();
    }

    /// <summary>导出全部账号备份 JSON（包含 refresh_token，可直接用于批量导入恢复）。</summary>
    public string ExportBackupJson()
    {
        var all = ListAll();
        var payload = new
        {
            exportedAt = DateTimeOffset.Now.ToString("O"),
            count = all.Count,
            accounts = all.Select(a => new
            {
                email = a.Email,
                name = a.Name,
                customLabel = a.CustomLabel,
                priority = a.Priority,
                subscriptionTier = a.SubscriptionTier,
                oauthClientKey = a.Token.OauthClientKey,
                refreshToken = a.Token.RefreshToken,
            }),
        };
        return JsonSerializer.Serialize(payload, JsonOpts.Default);
    }

    private void SaveLocked(Account account)
    {
        var path = AccountPath(account.Id);
        var json = JsonSerializer.Serialize(account, JsonOpts.Default);
        AtomicFile.WriteText(path, json);
        UpdateCacheAfterWriteLocked(path, account);
        RebuildIndexLocked(ListAllNoLock());
    }

    private List<Account> ListAllNoLock()
    {
        var accounts = new List<Account>();
        var presentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(_accountsDir, "*.json"))
        {
            presentFiles.Add(file);
            var acc = LoadOrGetCachedLocked(file);
            if (acc is not null) accounts.Add(acc);
        }

        // 清理已被外部删除的缓存项
        if (_fileCache.Count > presentFiles.Count)
        {
            foreach (var stale in _fileCache.Keys.Where(k => !presentFiles.Contains(k)).ToList())
                _fileCache.Remove(stale);
        }

        // last_used 降序（新用过的在前），再按创建时间兜底
        accounts.Sort((a, b) =>
        {
            int cmp = b.LastUsed.CompareTo(a.LastUsed);
            return cmp != 0 ? cmp : b.CreatedAt.CompareTo(a.CreatedAt);
        });
        return accounts;
    }

    public bool Delete(string id)
    {
        bool deleted = false;
        _indexLock.Wait();
        try
        {
            var path = AccountPath(id);
            if (!File.Exists(path)) return false;
            // FR-105：先写更新后的索引成功再删物理文件，防孤儿索引
            var remaining = ListAllNoLock().Where(a => !string.Equals(a.Id, id, StringComparison.Ordinal)).ToList();
            RebuildIndexLocked(remaining);
            File.Delete(path);
            _fileCache.Remove(path);
            try { if (File.Exists(path + ".bak")) File.Delete(path + ".bak"); } catch { }
            deleted = true;
        }
        finally { _indexLock.Release(); }

        if (deleted) NotifyChanged();
        return deleted;
    }

    private void NotifyChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { AppLog.Warn($"AccountStore.Changed 订阅方异常：{ex.Message}"); }
    }

    // ---------- 索引 ----------

    private AccountIndex ReadIndexLocked()
    {
        foreach (var candidate in new[] { _indexPath, _indexPath + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var text = File.ReadAllText(candidate);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var idx = JsonSerializer.Deserialize<AccountIndex>(text, JsonOpts.Default);
                if (idx is not null) return idx;
            }
            catch { /* 回退下一候选 */ }
        }
        return new AccountIndex();
    }

    private void RebuildIndexLocked(List<Account> accounts)
    {
        try
        {
            // 保留已有的 Current*AccountId 字段，绝不随保存/删除清空
            var prev = ReadIndexLocked();
            var ids = accounts.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            var index = new AccountIndex
            {
                Version = prev.Version > 0 ? prev.Version : 2,
                Accounts = accounts.Select(AccountSummary.From).ToList(),
                CurrentAccountId = prev.CurrentAccountId is not null && ids.Contains(prev.CurrentAccountId) ? prev.CurrentAccountId : null,
                CurrentClassicAccountId = prev.CurrentClassicAccountId is not null && ids.Contains(prev.CurrentClassicAccountId) ? prev.CurrentClassicAccountId : null,
                CurrentIdeAccountId = prev.CurrentIdeAccountId is not null && ids.Contains(prev.CurrentIdeAccountId) ? prev.CurrentIdeAccountId : null,
                CurrentAgyAccountId = prev.CurrentAgyAccountId is not null && ids.Contains(prev.CurrentAgyAccountId) ? prev.CurrentAgyAccountId : null,
            };
            AtomicFile.WriteJson(_indexPath, index, JsonOpts.Default);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"索引写入失败：{ex.Message}");
        }
    }

    public AccountIndex LoadIndex()
    {
        _indexLock.Wait();
        try { return ReadIndexLocked(); }
        finally { _indexLock.Release(); }
    }

    public void SetCurrentAccount(string? classic, string? ide, string? agy)
    {
        _indexLock.Wait();
        try
        {
            var index = ReadIndexLocked();
            if (index.Accounts.Count == 0)
                index.Accounts = ListAllNoLock().Select(AccountSummary.From).ToList();

            if (classic != null) index.CurrentClassicAccountId = classic;
            if (ide != null) index.CurrentIdeAccountId = ide;
            if (agy != null) index.CurrentAgyAccountId = agy;
            index.CurrentAccountId = ide ?? agy ?? classic ?? index.CurrentAccountId;
            AtomicFile.WriteJson(_indexPath, index, JsonOpts.Default);
        }
        finally { _indexLock.Release(); }
    }
}
