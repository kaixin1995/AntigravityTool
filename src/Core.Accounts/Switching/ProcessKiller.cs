using System.Diagnostics;
using System.Runtime.InteropServices;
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

/// <summary>进程管理：识别 Antigravity 客户端（排除自身 Manager）、基于进程树精确热切 language_server/agy 子进程及安全重启兜底。</summary>
public static class ProcessKiller
{
    public record ClientStatus(bool IdeRunning, bool ClassicRunning, string? IdeUserDataDir, string? IdeExePath = null, string? ClassicExePath = null);

    public record ProcessNode(int Pid, int ParentPid, string Name, string? ExePath);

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

    private static readonly string[] HelperKeywords =
    {
        "language_server", "crashpad", "helper", "renderer", "gpu-process", "utility", "sandbox", "plugin",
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

    /// <summary>窄判定：仅匹配语言服务 / agy 后台子进程（绝不匹配 renderer/gpu/crashpad 等渲染进程）。</summary>
    public static bool IsLanguageServerOrAgySubprocess(string name, string? exePath = null)
    {
        var n = Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
        var e = (exePath ?? "").ToLowerInvariant();
        return n.Contains("language_server")
            || e.Contains("language_server")
            || n == "agy"
            || e.EndsWith("\\agy.exe")
            || e.EndsWith("/agy");
    }

    /// <summary>判断是否为辅助/语言服务子进程（用于把主进程从后代中分离出来作为 BFS 根）。</summary>
    public static bool IsHelperOrSubprocess(string name, string? exePath = null)
    {
        if (IsLanguageServerOrAgySubprocess(name, exePath)) return true;
        var n = name.ToLowerInvariant();
        return HelperKeywords.Any(k => n.Contains(k));
    }

    public static ClientStatus Detect()
    {
        bool ide = false, classic = false;
        string? ideExe = null, classicExe = null;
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

                    if (IsIdeProcess(name, exePath))
                    {
                        ide = true;
                        if (ideExe is null && !string.IsNullOrEmpty(exePath) && !IsHelperOrSubprocess(name, exePath))
                            ideExe = exePath;
                    }
                    else
                    {
                        classic = true;
                        if (classicExe is null && !string.IsNullOrEmpty(exePath) && !IsHelperOrSubprocess(name, exePath))
                            classicExe = exePath;
                    }
                }
            }
        }
        catch { /* ignore */ }
        return new ClientStatus(ide, classic, null, ideExe, classicExe);
    }

    /// <summary>
    /// 纯逻辑后代查找（可单测）：从匹配目标（IDE / 经典版）的 Antigravity 主进程出发做 BFS，
    /// 仅返回后代中的 language_server / agy 子进程 PID（天然隔离 IDE、经典版与独立终端 agy 会话）。
    /// </summary>
    public static List<int> FindTargetLanguageServerSubprocesses(
        IReadOnlyList<ProcessNode> snapshot, bool ideTarget, int selfPid)
    {
        var byPid = new Dictionary<int, ProcessNode>(snapshot.Count);
        var childrenByParent = new Dictionary<int, List<int>>();
        foreach (var node in snapshot)
        {
            byPid[node.Pid] = node;
            if (!childrenByParent.TryGetValue(node.ParentPid, out var list))
            {
                list = new List<int>();
                childrenByParent[node.ParentPid] = list;
            }
            list.Add(node.Pid);
        }

        // 1. 找目标客户端的非 helper 主进程作为根
        var roots = new List<int>();
        foreach (var node in snapshot)
        {
            if (node.Pid == selfPid) continue;
            if (!node.Name.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                && (node.ExePath is null || !node.ExePath.Contains("antigravity", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (IsManagerProcess(node.Name, node.ExePath)) continue;
            if (IsHelperOrSubprocess(node.Name, node.ExePath)) continue;

            bool isIde = IsIdeProcess(node.Name, node.ExePath);
            if (isIde == ideTarget)
                roots.Add(node.Pid);
        }

        if (roots.Count == 0) return new List<int>();

        // 2. BFS 展开所有后代并筛选 language_server / agy
        var visited = new HashSet<int>(roots);
        var queue = new Queue<int>(roots);
        var targets = new List<int>();

        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (!childrenByParent.TryGetValue(cur, out var kids)) continue;
            foreach (var kid in kids)
            {
                if (!visited.Add(kid)) continue;
                queue.Enqueue(kid);
                if (byPid.TryGetValue(kid, out var childNode)
                    && !IsManagerProcess(childNode.Name, childNode.ExePath)
                    && IsLanguageServerOrAgySubprocess(childNode.Name, childNode.ExePath))
                {
                    targets.Add(kid);
                }
            }
        }

        return targets;
    }

    /// <summary>收集目标客户端（IDE 或经典版）的主进程 PID 列表（不含自身 Manager）。</summary>
    public static List<int> FindTargetClientPids(IReadOnlyList<ProcessNode> snapshot, bool ideTarget, int selfPid)
    {
        var pids = new List<int>();
        foreach (var node in snapshot)
        {
            if (node.Pid == selfPid) continue;
            if (!node.Name.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                && (node.ExePath is null || !node.ExePath.Contains("antigravity", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (IsManagerProcess(node.Name, node.ExePath)) continue;
            if (IsIdeProcess(node.Name, node.ExePath) == ideTarget)
                pids.Add(node.Pid);
        }
        return pids;
    }

    /// <summary>
    /// 按目标精准终止 language_server / agy 子进程（热切号核心）。
    /// 返回被终止的子进程数与被杀 PID 集合（供后续轮询确认是否拉起新 PID）。
    /// </summary>
    public static (int KilledCount, HashSet<int> KilledPids) KillLanguageServerSubprocesses(bool ideTarget)
    {
        var snapshot = CaptureProcessSnapshot();
        var pids = FindTargetLanguageServerSubprocesses(snapshot, ideTarget, Environment.ProcessId);

        // 若进程树未命中（例如父进程受限或脱离父链），兜底扫描路径归属目标客户端的 language_server
        if (pids.Count == 0)
        {
            foreach (var node in snapshot)
            {
                if (node.Pid == Environment.ProcessId) continue;
                if (IsManagerProcess(node.Name, node.ExePath)) continue;
                if (!node.Name.Contains("language_server", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(node.ExePath)) continue;
                if (!node.ExePath.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                    && !node.ExePath.Contains("agy", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (IsIdeProcess(node.Name, node.ExePath) == ideTarget)
                    pids.Add(node.Pid);
            }
        }

        var killed = new HashSet<int>();
        foreach (var pid in pids.Distinct())
        {
            if (TryKillPid(pid, entireTree: false))
            {
                killed.Add(pid);
                AppLog.Info($"[热切号] 已终止子进程 PID={pid}（目标：{(ideTarget ? "IDE" : "经典款")}）");
            }
        }
        return (killed.Count, killed);
    }

    /// <summary>等待宿主 supervisor 拉起新的 language_server / agy 子进程（需出现与旧 PID 不同的新 PID）。</summary>
    public static async Task<bool> WaitForLanguageServerRespawnAsync(
        bool ideTarget, IReadOnlySet<int> previousPids, int timeoutSeconds = 12, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(timeoutSeconds, 2, 30));
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try { await Task.Delay(450, ct); }
            catch (OperationCanceledException) { return false; }

            var snapshot = CaptureProcessSnapshot();
            var current = FindTargetLanguageServerSubprocesses(snapshot, ideTarget, Environment.ProcessId);
            if (current.Any(pid => !previousPids.Contains(pid)))
                return true;
        }
        return false;
    }

    /// <summary>完整关闭目标客户端主进程及归属的孤儿 language_server（仅在热切失败降级重启时调用）。</summary>
    public static async Task<int> CloseTargetClientAsync(bool ideTarget, CancellationToken ct = default)
    {
        var snapshot = CaptureProcessSnapshot();
        var pids = FindTargetClientPids(snapshot, ideTarget, Environment.ProcessId);
        int closed = 0;

        foreach (var pid in pids)
        {
            if (TryKillPid(pid, entireTree: true))
                closed++;
        }

        // 清扫归属目标客户端的孤儿 language_server
        var orphanLs = FindTargetLanguageServerSubprocesses(snapshot, ideTarget, Environment.ProcessId);
        foreach (var pid in orphanLs)
            TryKillPid(pid, entireTree: false);

        if (closed > 0)
        {
            // 等待进程彻底退出释放文件锁/vscdb 锁
            var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
            while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                try { await Task.Delay(250, ct); }
                catch (OperationCanceledException) { break; }
                var stillAlive = FindTargetClientPids(CaptureProcessSnapshot(), ideTarget, Environment.ProcessId);
                if (stillAlive.Count == 0) break;
            }
            AppLog.Info($"已关闭 {(ideTarget ? "Antigravity IDE" : "经典款 Antigravity")}（共 {closed} 个进程）");
        }
        return closed;
    }

    /// <summary>
    /// 重新拉起客户端时要附加的命令行参数（入参是客户端 exe 路径），由宿主在启动时设置。
    /// 切号会关闭并重新拉起客户端，附加参数让拉起的客户端保持切号前的状态——
    /// 目前用于 Antigravity Desktop 在增强开启时继续带调试端口启动。
    /// </summary>
    public static Func<string?, string>? LaunchArgumentsProvider { get; set; }

    /// <summary>只组装启动信息、不启动进程，便于验证附加参数。</summary>
    public static ProcessStartInfo CreateClientStartInfo(string exePath) => new()
    {
        FileName = exePath,
        Arguments = LaunchArgumentsProvider?.Invoke(exePath) ?? "",
        WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
        UseShellExecute = true,
    };

    /// <summary>启动目标客户端可执行文件（用于统一切号与热切降级后的自动重启）。</summary>
    public static bool TryLaunchClient(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;
        try
        {
            var startInfo = CreateClientStartInfo(exePath);
            Process.Start(startInfo);
            AppLog.Info($"已重新启动客户端：{exePath}{(string.IsNullOrEmpty(startInfo.Arguments) ? "" : $"（参数 {startInfo.Arguments}）")}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"重启客户端失败 {exePath}：{ex.Message}");
            return false;
        }
    }

    /// <summary>兼容旧签名：重启所有 Antigravity 归属的 language_server。</summary>
    public static int RestartLanguageServers()
    {
        var a = KillLanguageServerSubprocesses(ideTarget: true).KilledCount;
        var b = KillLanguageServerSubprocesses(ideTarget: false).KilledCount;
        return a + b;
    }

    /// <summary>使用 Win32 Toolhelp32 快照枚举全系统进程父子关系（毫秒级、零外部依赖）。</summary>
    public static List<ProcessNode> CaptureProcessSnapshot()
    {
        var nodes = new List<ProcessNode>();
        if (!OperatingSystem.IsWindows()) return nodes;

        var parentMap = ReadParentPidMap();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                int pid;
                string name;
                try
                {
                    pid = p.Id;
                    name = p.ProcessName;
                }
                catch { continue; }

                string? exe = null;
                // 仅对可能相关的进程尝试读 MainModule，避免对大量系统进程触发访问拒绝开销
                if (name.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("language_server", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("agy", StringComparison.OrdinalIgnoreCase))
                {
                    try { exe = p.MainModule?.FileName; } catch { /* 权限不足忽略 */ }
                }

                parentMap.TryGetValue(pid, out int ppid);
                nodes.Add(new ProcessNode(pid, ppid, name, exe));
            }
        }
        return nodes;
    }

    private static bool TryKillPid(int pid, bool entireTree)
    {
        if (pid == Environment.ProcessId || pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: entireTree);
            return true;
        }
        catch (ArgumentException) { return false; } // 已退出
        catch (Exception ex)
        {
            AppLog.Debug($"结束进程 PID={pid} 失败：{ex.Message}");
            return false;
        }
    }

    // ---------- Win32 CreateToolhelp32Snapshot 读取父 PID ----------

    private const uint Th32csSnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static Dictionary<int, int> ReadParentPidMap()
    {
        var map = new Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == IntPtr.Zero || snap == InvalidHandleValue)
            return map;
        try
        {
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
                }
                while (Process32NextW(snap, ref entry));
            }
        }
        catch { /* ignore */ }
        finally
        {
            CloseHandle(snap);
        }
        return map;
    }
}
