using System.Text;
using System.Text.Json.Nodes;
using Core.Accounts.Tools;
using Core.Common.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Core.Accounts.Tests;

public class VscDbToolAccountTests
{
    [Fact]
    public void DevinSnapshotService_CapturesSwitchesAndPreservesChatHistoryAndIsolatesFingerprint()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "devin");
        var gsDir = Path.Combine(tmp, "Devin", "User", "globalStorage");
        Directory.CreateDirectory(gsDir);
        try
        {
            var dbPath = Path.Combine(gsDir, "state.vscdb");
            var storagePath = Path.Combine(gsDir, "storage.json");

            string aliceProto = BuildProtoStringFields("alice@devin-test.com", "Alice");
            SeedSqlite(dbPath, new Dictionary<string, string>
            {
                ["windsurfAuthStatus"] = $$"""{"apiKey":"key-alice","userStatusProtoBinaryBase64":"{{aliceProto}}"}""",
                ["windsurf_auth-Alice"] = "alice-session-meta",
                ["windsurf.reactSettings.cachedPlanInfoData:user-1"] = """{"planName":"Pro","remainingMessages":180,"totalMessages":500,"remainingFlexCredits":25}""",
                ["secret://{\"extensionId\":\"codeium.windsurf-auth\",\"key\":\"windsurf_auth.sessions\"}"] = "dpapi-alice-blob",
                // 非认证业务键（模拟本地聊天历史与扩展布局，切号绝不可被破坏）
                ["workbench.panel.aichat.view"] = "local-chat-history-keep-me",
                ["chat.ChatSessionStore.index"] = "local-session-index-keep-me",
            });
            File.WriteAllText(storagePath, """
                {
                  "telemetry.machineId": "orig-devin-machine-alice",
                  "telemetry.macMachineId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "telemetry.devDeviceId": "11111111-1111-1111-1111-111111111111",
                  "telemetry.sqmId": "{11111111-1111-1111-1111-111111111111}"
                }
                """);

            var svc = VscDbToolAccountService.CreateForTool(ToolPluginRegistry.DevinId, toolDir, gsDir)!;

            // 1. 只读探测 Devin 邮箱、套餐与消息余量
            var info1 = svc.InspectCurrentAccountState();
            Assert.True(info1.IsDatabaseFound);
            Assert.True(info1.HasActiveSession);
            Assert.Equal("alice@devin-test.com", info1.Email);
            Assert.Equal("PRO", info1.PlanTier);
            Assert.Contains("180/500", info1.QuotaSummary);

            // 2. 捕获 Alice 快照（首个账号继承原有机器指纹）
            var (okA, _, snapAlice) = svc.CaptureCurrentAccount("Devin Alice");
            Assert.True(okA);
            Assert.NotNull(snapAlice);
            Assert.Equal("orig-devin-machine-alice", snapAlice!.DeviceProfile!.MachineId);
            Assert.DoesNotContain("workbench.panel.aichat.view", snapAlice.AuthItems.Keys);

            // 3. 模拟用户在 Devin 退出并登录了 Bob 账号
            string bobProto = BuildProtoStringFields("bob@devin-test.com", "Bob");
            SeedSqlite(dbPath, new Dictionary<string, string>
            {
                ["windsurfAuthStatus"] = $$"""{"apiKey":"key-bob","userStatusProtoBinaryBase64":"{{bobProto}}"}""",
                ["windsurf_auth-Bob"] = "bob-session-meta",
                ["windsurf.reactSettings.cachedPlanInfoData:user-2"] = """{"planName":"Teams","remainingMessages":900,"totalMessages":1000}""",
                ["secret://{\"extensionId\":\"codeium.windsurf-auth\",\"key\":\"windsurf_auth.sessions\"}"] = "dpapi-bob-blob",
                ["workbench.panel.aichat.view"] = "local-chat-history-keep-me",
                ["chat.ChatSessionStore.index"] = "local-session-index-keep-me",
            });

            var (okB, _, snapBob) = svc.CaptureCurrentAccount("Devin Bob");
            Assert.True(okB);
            Assert.NotNull(snapBob);
            Assert.Equal("bob@devin-test.com", snapBob!.Email);
            Assert.Equal("TEAMS", snapBob.PlanTier);
            Assert.NotEqual(snapAlice.DeviceProfile.MachineId, snapBob.DeviceProfile!.MachineId);

            // 4. 一键切回 Alice：认证键全量换回 Alice（旧 Bob 键被清除）、机器指纹切回 Alice、聊天历史键 100% 保留
            var (swOk, _) = svc.SwitchAccount(snapAlice.Id);
            Assert.True(swOk);

            var afterMap = ReadAllSqliteItems(dbPath);
            Assert.Contains("key-alice", afterMap["windsurfAuthStatus"]);
            Assert.True(afterMap.ContainsKey("windsurf_auth-Alice"));
            Assert.False(afterMap.ContainsKey("windsurf_auth-Bob"));
            Assert.Equal("local-chat-history-keep-me", afterMap["workbench.panel.aichat.view"]);
            Assert.Equal("local-session-index-keep-me", afterMap["chat.ChatSessionStore.index"]);
            Assert.Equal(snapAlice.DeviceProfile.DevDeviceId, afterMap["telemetry.serviceMachineId"]);

            var storageAfter = JsonNode.Parse(File.ReadAllText(storagePath))!.AsObject();
            Assert.Equal("orig-devin-machine-alice", storageAfter["telemetry.machineId"]?.GetValue<string>());
        }
        finally
        {
            // 同时验证 SQLite Pooling = false 无文件锁残留（能立刻删除）
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void CursorSnapshotService_SupportsFlatJsonTokenImportAndLosslessSwitch()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "cursor");
        var gsDir = Path.Combine(tmp, "Cursor", "User", "globalStorage");
        Directory.CreateDirectory(gsDir);
        try
        {
            var dbPath = Path.Combine(gsDir, "state.vscdb");
            var storagePath = Path.Combine(gsDir, "storage.json");

            SeedSqlite(dbPath, new Dictionary<string, string>
            {
                ["cursorAuth/cachedEmail"] = "old@cursor.dev",
                ["cursorAuth/accessToken"] = "at-old",
                ["cursorAuth/refreshToken"] = "rt-old",
                ["cursorAuth/stripeMembershipType"] = "free",
                ["composer.composerData"] = "user-composer-history-preserve",
            });
            File.WriteAllText(storagePath, """{"theme":"dark"}""");

            var svc = VscDbToolAccountService.CreateForTool(ToolPluginRegistry.CursorId, toolDir, gsDir)!;

            // 1. 直接导入 Cursor 扁平 JSON 数组
            var (impOk, impCount, updCount, _) = svc.ImportFromJsonText("""
                [
                  {
                    "email": "pro1@cursor.dev",
                    "accessToken": "at-pro-1",
                    "refreshToken": "rt-pro-1",
                    "membershipType": "pro"
                  },
                  {
                    "email": "biz2@cursor.dev",
                    "accessToken": "at-biz-2",
                    "refreshToken": "rt-biz-2",
                    "membershipType": "business"
                  }
                ]
                """, defaultDedicatedProxy: "http://127.0.0.1:8888");
            Assert.True(impOk);
            Assert.Equal(2, impCount);
            Assert.Equal(0, updCount);

            var cfg = svc.LoadSettings();
            var pro1 = Assert.Single(cfg.Accounts, a => a.Email == "pro1@cursor.dev");
            var biz2 = Assert.Single(cfg.Accounts, a => a.Email == "biz2@cursor.dev");
            Assert.Equal("PRO", pro1.PlanTier);
            Assert.Equal("BUSINESS", biz2.PlanTier);
            Assert.NotEqual(pro1.DeviceProfile!.MachineId, biz2.DeviceProfile!.MachineId);
            Assert.Equal("http://127.0.0.1:8888", pro1.DedicatedProxyAddress);

            // 2. 切换到 pro1 并验证数据库与聊天记录完好无损
            var (swOk, _) = svc.SwitchAccount(pro1.Id);
            Assert.True(swOk);

            var after = ReadAllSqliteItems(dbPath);
            Assert.Equal("pro1@cursor.dev", after["cursorAuth/cachedEmail"]);
            Assert.Equal("at-pro-1", after["cursorAuth/accessToken"]);
            Assert.Equal("rt-pro-1", after["cursorAuth/refreshToken"]);
            Assert.Equal("pro", after["cursorAuth/stripeMembershipType"]);
            Assert.Equal("user-composer-history-preserve", after["composer.composerData"]);

            var info = svc.InspectCurrentAccountState();
            Assert.True(info.HasActiveSession);
            Assert.Equal("pro1@cursor.dev", info.Email);
            Assert.Equal("PRO", info.PlanTier);

            // 3. 导出备份并导入到空白工具目录验证往返无损
            var backupJson = svc.ExportBackupJson();
            var svc2 = VscDbToolAccountService.CreateForTool(ToolPluginRegistry.CursorId, Path.Combine(tmp, "tools", "cursor-copy"), gsDir)!;
            var (restoreOk, restoredCount, _, _) = svc2.ImportFromJsonText(backupJson);
            Assert.True(restoreOk);
            Assert.Equal(2, restoredCount);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    private static string BuildProtoStringFields(params string[] values)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < values.Length; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(values[i]);
            ms.WriteByte((byte)(((i + 1) << 3) | 2));
            int len = bytes.Length;
            while (len >= 0x80)
            {
                ms.WriteByte((byte)((len & 0x7F) | 0x80));
                len >>= 7;
            }
            ms.WriteByte((byte)len);
            ms.Write(bytes, 0, bytes.Length);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    private static void SeedSqlite(string dbPath, Dictionary<string, string> rows)
    {
        if (File.Exists(dbPath)) File.Delete(dbPath);
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using (var create = new SqliteCommand("CREATE TABLE IF NOT EXISTS ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB);", conn))
            create.ExecuteNonQuery();
        foreach (var (k, v) in rows)
        {
            using var ins = new SqliteCommand("INSERT OR REPLACE INTO ItemTable (key, value) VALUES (@k, @v);", conn);
            ins.Parameters.AddWithValue("@k", k);
            ins.Parameters.AddWithValue("@v", v);
            ins.ExecuteNonQuery();
        }
    }

    private static Dictionary<string, string> ReadAllSqliteItems(string dbPath)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = new SqliteCommand("SELECT key, value FROM ItemTable;", conn);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetValue(1)?.ToString() ?? "";
        return map;
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "agm-vscdb-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
