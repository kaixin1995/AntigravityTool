using Core.Accounts.GoogleApi;
using Core.Accounts.Models;
using Core.Common.Logging;
using Core.Common.Protobuf;
using Microsoft.Data.Sqlite;

namespace Core.Accounts.Switching;

/// <summary>
/// Antigravity IDE / 经典款 state.vscdb 凭据注入（照搬 AM modules/db.rs）。
/// 写 unified-state Topic 条目 + onboarding 免弹窗键 + serviceMachineId。
/// </summary>
public class VscDbInjector
{
    /// <summary>全部候选数据库路径（运行进程 user-data-dir → 便携 → %APPDATA% 标准位置）。</summary>
    public static List<string> GetCandidateDbPaths(string? ideExecutable, string? runningUserDataDir, bool ideTarget)
    {
        var paths = new List<string>();

        if (!string.IsNullOrEmpty(runningUserDataDir))
            paths.Add(Path.Combine(runningUserDataDir, "User", "globalStorage", "state.vscdb"));

        if (!string.IsNullOrEmpty(ideExecutable))
        {
            var parent = Path.GetDirectoryName(ideExecutable);
            if (parent is not null)
                paths.Add(Path.Combine(parent, "data", "user-data", "User", "globalStorage", "state.vscdb"));
        }

        // IDE 目标接受三种命名变体；经典款严格只用 "Antigravity"（严禁回退 IDE 目录）
        var folderNames = ideTarget
            ? new[] { "Antigravity IDE", "antigravity-ide", "antigravity_ide" }
            : new[] { "Antigravity" };

        var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var folder in folderNames)
            paths.Add(Path.Combine(appdata, folder, "User", "globalStorage", "state.vscdb"));

        return paths;
    }

    /// <summary>取第一个存在的候选路径。</summary>
    public static string? FindExistingDb(string? ideExecutable, string? runningUserDataDir, bool ideTarget)
        => GetCandidateDbPaths(ideExecutable, runningUserDataDir, ideTarget).FirstOrDefault(File.Exists);

    /// <summary>注入 OAuthTokenInfo（新格式 unified-state；禁用连接池 + 事务保证原子性）。</summary>
    public void InjectToken(string dbPath, TokenData token, string? projectId)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using (var cmd = new SqliteCommand("PRAGMA busy_timeout = 2000", conn))
            cmd.ExecuteNonQuery();

        bool isGcpTos = token.IsGcpTos;
        if (!string.IsNullOrEmpty(token.OauthClientKey) && token.OauthClientKey.Contains("gcp", StringComparison.OrdinalIgnoreCase))
            isGcpTos = true;
        // 统一归一化个人邮箱 GCP 标志，确保 Protobuf 与 onboarding 键完全一致
        isGcpTos = Protobuf.NormalizeIsGcpTos(isGcpTos, token.Email);

        long expirySecs = token.ExpiryTimestamp > 10_000_000_000 ? token.ExpiryTimestamp / 1000 : token.ExpiryTimestamp;
        var oauthInfo = Protobuf.CreateOauthInfo(
            token.AccessToken, token.RefreshToken, expirySecs, isGcpTos, token.IdToken, token.Email);

        using var tx = conn.BeginTransaction();
        UpsertTopicEntry(conn, tx, "antigravityUnifiedStateSync.oauthToken", "oauthTokenInfoSentinelKey", oauthInfo);
        UpsertFullEntry(conn, tx, "antigravityUnifiedStateSync.userStatus", "userStatusSentinelKey",
            Protobuf.CreateMinimalUserStatusPayload(token.Email));

        if (!string.IsNullOrWhiteSpace(projectId))
            UpsertFullEntry(conn, tx, "antigravityUnifiedStateSync.enterprisePreferences", "enterpriseGcpProjectId",
                Protobuf.CreateStringValuePayload(projectId));
        else
            DeleteKey(conn, tx, "antigravityUnifiedStateSync.enterprisePreferences");

        // onboarding 免弹窗（全部参数化写入）
        var gcpStr = isGcpTos ? "true" : "false";
        UpsertKeyValue(conn, tx, "antigravityOnboarding", "true");
        UpsertKeyValue(conn, tx, "agy.onboarding.lastLoginUsername", token.Email);
        UpsertKeyValue(conn, tx, "agy.onboarding.lastLoginIsGcpTos", gcpStr);
        UpsertKeyValue(conn, tx, "jetski.onboarding.lastLoginUsername", token.Email);
        UpsertKeyValue(conn, tx, "jetski.onboarding.lastLoginIsGcpTos", gcpStr);

        // 删除旧格式状态，防止 IDE 读到过期 UserID 导致历史拉取失败
        DeleteKey(conn, tx, "jetskiStateSync.agentManagerInitState");

        tx.Commit();
        AppLog.Info($"vscdb 凭据注入完成：{dbPath}");
    }

    /// <summary>注入 serviceMachineId（VS Code 指纹缓存失效修复）。</summary>
    public void WriteServiceMachineId(string dbPath, string serviceMachineId)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using (var cmd = new SqliteCommand("PRAGMA busy_timeout = 2000", conn))
            cmd.ExecuteNonQuery();
        UpsertKeyValue(conn, null, "telemetry.serviceMachineId", serviceMachineId);
    }

    /// <summary>读取 ItemTable 指定 key 的值（探测用）。</summary>
    public static string? ReadKey(string dbPath, string key)
    {
        try
        {
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            using var conn = new SqliteConnection(connStr);
            conn.Open();
            using var cmd = new SqliteCommand("SELECT value FROM ItemTable WHERE key = @k", conn);
            cmd.Parameters.AddWithValue("@k", key);
            var result = cmd.ExecuteScalar();
            return result as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Topic 条目：保留既有 sentinel row，替换/追加目标 sentinel（损坏时自动重建）。</summary>
    private static void UpsertTopicEntry(SqliteConnection conn, SqliteTransaction tx, string itemKey, string sentinelKey, byte[] payload)
    {
        byte[] currentTopic = Array.Empty<byte>();
        using (var cmd = new SqliteCommand("SELECT value FROM ItemTable WHERE key = @k", conn, tx))
        {
            cmd.Parameters.AddWithValue("@k", itemKey);
            var existing = cmd.ExecuteScalar() as string;
            if (!string.IsNullOrEmpty(existing))
            {
                try { currentTopic = Convert.FromBase64String(existing); }
                catch { currentTopic = Array.Empty<byte>(); }
            }
        }

        byte[] topic;
        try
        {
            topic = Protobuf.RemoveUnifiedTopicEntry(currentTopic, sentinelKey);
        }
        catch (FormatException)
        {
            AppLog.Warn($"vscdb 既有 {itemKey} Protobuf 损坏，重建条目");
            topic = Array.Empty<byte>();
        }

        var newTopic = topic.Concat(Protobuf.CreateUnifiedTopicEntry(sentinelKey, payload)).ToArray();
        UpsertKeyValue(conn, tx, itemKey, Convert.ToBase64String(newTopic));
    }

    /// <summary>完整覆盖式条目（userStatus / enterprisePreferences 用）。</summary>
    private static void UpsertFullEntry(SqliteConnection conn, SqliteTransaction tx, string itemKey, string sentinelKey, byte[] payload)
        => UpsertKeyValue(conn, tx, itemKey, Protobuf.CreateUnifiedStateEntry(sentinelKey, payload));

    private static void UpsertKeyValue(SqliteConnection conn, SqliteTransaction? tx, string key, string value)
    {
        using var cmd = new SqliteCommand("INSERT OR REPLACE INTO ItemTable (key, value) VALUES (@k, @v)", conn, tx);
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@v", value);
        cmd.ExecuteNonQuery();
    }

    private static void DeleteKey(SqliteConnection conn, SqliteTransaction tx, string key)
    {
        using var cmd = new SqliteCommand("DELETE FROM ItemTable WHERE key = @k", conn, tx);
        cmd.Parameters.AddWithValue("@k", key);
        cmd.ExecuteNonQuery();
    }
}
