using System.Diagnostics;
using Core.Accounts.Models;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.Switching;

/// <summary>文件凭据回退（~/.gemini 系，照搬 AM write_to_file_credentials 的路径语义）。</summary>
public static class FileCredentialStore
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static readonly string JetskiStandalonePath = Path.Combine(Home, ".gemini", "jetski-standalone-oauth-token");
    public static readonly string OauthCredsPath = Path.Combine(Home, ".gemini", "oauth_creds.json");
    public static readonly string AgyCliPath = Path.Combine(Home, ".gemini", "antigravity-cli", "antigravity-oauth-token");

    /// <summary>写入 agy CLI 文件凭据并回读校验（照搬 AM verify_agy_credentials 语义）。</summary>
    public static bool WriteAgyCli(string payloadJson)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AgyCliPath)!);
            AtomicFile.WriteText(AgyCliPath, payloadJson);
            var readBack = File.ReadAllText(AgyCliPath);
            return readBack == payloadJson;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"agy CLI 文件凭据写入失败：{ex.Message}");
            return false;
        }
    }

    public static bool WriteAll(TokenData token, string keyringPayload)
    {
        bool ok = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(JetskiStandalonePath)!);
            AtomicFile.WriteText(JetskiStandalonePath, keyringPayload);
        }
        catch (Exception ex) { AppLog.Debug($"jetski-standalone 写入失败：{ex.Message}"); ok = false; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(OauthCredsPath)!);
            var creds = System.Text.Json.JsonSerializer.Serialize(new
            {
                access_token = token.AccessToken,
                refresh_token = token.RefreshToken,
                token_type = "Bearer",
                id_token = token.IdToken,
                expiry_timestamp = token.ExpiryTimestamp,
            }, JsonOpts.Compact);
            AtomicFile.WriteText(OauthCredsPath, creds);
        }
        catch (Exception ex) { AppLog.Debug($"oauth_creds 写入失败：{ex.Message}"); ok = false; }
        return ok;
    }

    /// <summary>读取本地 agy CLI 凭据中的 refresh_token（客户端状态探测）。</summary>
    public static string? ReadAgyRefreshToken()
    {
        try
        {
            if (!File.Exists(AgyCliPath)) return null;
            var json = File.ReadAllText(AgyCliPath);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("token", out var t)
                && t.TryGetProperty("refresh_token", out var rt))
                return rt.GetString();
            if (doc.RootElement.TryGetProperty("refresh_token", out var rt2))
                return rt2.GetString();
        }
        catch { /* ignore */ }
        return null;
    }
}

/// <summary>进程管理：识别 Antigravity 客户端（排除自身 Manager）与 language_server 子进程热切重启。</summary>
public static class ProcessKiller
{
    public record ClientStatus(bool IdeRunning, bool ClassicRunning, string? IdeUserDataDir);

    private static readonly string[] ManagerPatterns =
    {
        "antigravitymanager", "antigravity-manager", "antigravity_manager", "antigravity manager",
        "antigravitytools", "antigravity-tools", "antigravity_tools", "antigravity tools",
        "antigravitytool",
    };

    private static readonly string[] IdePatterns =
    {
        "antigravity ide", "antigravity-ide", "antigravity_ide", "antigravityide", "antigravity.ide",
    };

    /// <summary>判断是否为 Manager/Tools 自身进程（绝不误判为客户端）。</summary>
    public static bool IsManagerProcess(string name, string? exePath = null)
    {
        var n = name.ToLowerInvariant();
        if (ManagerPatterns.Any(p => n.Contains(p))) return true;
        if ((n.Contains("antigravity") || n.Contains("agy")) && (n.Contains("manager") || n.Contains("tool")))
            return true;
        if (!string.IsNullOrEmpty(exePath))
        {
            var e = exePath.ToLowerInvariant();
            if (ManagerPatterns.Any(p => e.Contains(p))) return true;
        }
        return false;
    }

    public static bool IsIdeProcess(string name, string? exePath = null)
    {
        var n = name.ToLowerInvariant();
        if (IdePatterns.Any(p => n.Contains(p))) return true;
        if (!string.IsNullOrEmpty(exePath))
        {
            var e = exePath.ToLowerInvariant();
            if (IdePatterns.Any(p => e.Contains(p))) return true;
        }
        return false;
    }

    public static ClientStatus Detect()
    {
        bool ide = false, classic = false;
        int selfPid = Environment.ProcessId;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == selfPid) continue;
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    if (!name.Contains("antigravity", StringComparison.OrdinalIgnoreCase)) continue;

                    string? exePath = null;
                    try { exePath = p.MainModule?.FileName; } catch { /* 权限不足时忽略 */ }

                    if (IsManagerProcess(name, exePath)) continue;

                    if (IsIdeProcess(name, exePath)) ide = true;
                    else classic = true;
                }
            }
        }
        catch { /* ignore */ }
        return new ClientStatus(ide, classic, null);
    }

    /// <summary>杀掉 Antigravity 下的 language_server* 子进程（宿主 supervisor 自动拉起挂新凭据）。</summary>
    public static int RestartLanguageServers()
    {
        int killed = 0;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    if (!name.Contains("language_server", StringComparison.OrdinalIgnoreCase)) continue;

                    // 尽量校验归属路径含 antigravity，避免误杀其他 IDE 的 language_server
                    try
                    {
                        var exe = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exe)
                            && !exe.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                            && !exe.Contains("agy", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    catch { /* 无权读路径时按进程名放行 */ }

                    try
                    {
                        p.Kill(entireProcessTree: false);
                        killed++;
                        AppLog.Info($"已重启 {name} (PID {p.Id})，等待 supervisor 拉起");
                    }
                    catch (Exception ex)
                    {
                        AppLog.Debug($"{name} (PID {p.Id}) 结束失败：{ex.Message}");
                    }
                }
            }
        }
        catch { /* ignore */ }
        return killed;
    }
}
