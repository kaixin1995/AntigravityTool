using System.Collections.Concurrent;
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
    private readonly string _accountsDir;
    private readonly string _indexPath;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new();

    public event Action? Changed;

    public AccountStore(string dataDirectory)
    {
        _accountsDir = Path.Combine(dataDirectory, "accounts");
        Directory.CreateDirectory(_accountsDir);
        _indexPath = Path.Combine(dataDirectory, "accounts.json");
    }

    private SemaphoreSlim FileLock(string id) => _fileLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));

    private string AccountPath(string id) => Path.Combine(_accountsDir, $"{id}.json");

    // ---------- 读取 ----------

    public List<Account> ListAll()
    {
        _indexLock.Wait();
        try
        {
            var accounts = new List<Account>();
            foreach (var file in Directory.EnumerateFiles(_accountsDir, "*.json"))
            {
                var acc = TryLoadAccount(file);
                if (acc is not null) accounts.Add(acc);
            }
            // last_used 降序（新用过的在前），再按创建时间兜底
            accounts.Sort((a, b) => b.LastUsed.CompareTo(a.LastUsed));
            RebuildIndexLocked(accounts);
            return accounts;
        }
        finally { _indexLock.Release(); }
    }

    public Account? GetById(string id)
    {
        var path = AccountPath(id);
        return File.Exists(path) ? TryLoadAccount(path) : null;
    }

    public Account? FindByEmail(string email)
    {
        var norm = email.Trim().ToLowerInvariant();
        return ListAll().FirstOrDefault(a => a.Email.Trim().ToLowerInvariant() == norm);
    }

    private Account? TryLoadAccount(string path)
    {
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

        _indexLock.Wait();
        try
        {
            Account? existing = null;
            var norm = email.Trim().ToLowerInvariant();
            foreach (var file in Directory.EnumerateFiles(_accountsDir, "*.json"))
            {
                var acc = TryLoadAccount(file);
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
            return existing;
        }
        finally { _indexLock.Release(); }
    }

    public void Save(Account account)
    {
        _indexLock.Wait();
        try { SaveLocked(account); }
        finally { _indexLock.Release(); }
    }

    private void SaveLocked(Account account)
    {
        var path = AccountPath(account.Id);
        var json = JsonSerializer.Serialize(account, JsonOpts.Default);
        AtomicFile.WriteText(path, json);
        RebuildIndexLocked(ListAllNoLock());
        Changed?.Invoke();
    }

    private List<Account> ListAllNoLock()
    {
        var accounts = new List<Account>();
        foreach (var file in Directory.EnumerateFiles(_accountsDir, "*.json"))
        {
            var acc = TryLoadAccount(file);
            if (acc is not null) accounts.Add(acc);
        }
        accounts.Sort((a, b) => b.LastUsed.CompareTo(a.LastUsed));
        return accounts;
    }

    public bool Delete(string id)
    {
        _indexLock.Wait();
        try
        {
            var path = AccountPath(id);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            try { if (File.Exists(path + ".bak")) File.Delete(path + ".bak"); } catch { }
            RebuildIndexLocked(ListAllNoLock());
            Changed?.Invoke();
            return true;
        }
        finally { _indexLock.Release(); }
    }

    // ---------- 索引 ----------

    private void RebuildIndexLocked(List<Account> accounts)
    {
        try
        {
            var index = new AccountIndex
            {
                Accounts = accounts.Select(AccountSummary.From).ToList(),
            };
            AtomicFile.WriteJson(_indexPath, index, JsonOpts.Default);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"索引写入失败：{ex.Message}");
        }
    }

    public void SetCurrentAccount(string? classic, string? ide, string? agy)
    {
        _indexLock.Wait();
        try
        {
            AccountIndex? index = null;
            try
            {
                if (File.Exists(_indexPath))
                    index = JsonSerializer.Deserialize<AccountIndex>(File.ReadAllText(_indexPath), JsonOpts.Default);
            }
            catch { index = null; }
            index ??= new AccountIndex { Accounts = ListAllNoLock().Select(AccountSummary.From).ToList() };

            if (classic != null) index.CurrentClassicAccountId = classic;
            if (ide != null) index.CurrentIdeAccountId = ide;
            if (agy != null) index.CurrentAgyAccountId = agy;
            index.CurrentAccountId = ide ?? agy ?? classic ?? index.CurrentAccountId;
            AtomicFile.WriteJson(_indexPath, index, JsonOpts.Default);
        }
        finally { _indexLock.Release(); }
    }
}
