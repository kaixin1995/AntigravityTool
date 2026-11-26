using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Rpc;

/// <summary>右键"打开方式"里的一个应用。</summary>
internal sealed record OpenWithApp(string Id, string Label, string Kind, string Icon, string Style, string Command);

/// <summary>
/// 页面右键文件菜单背后的本机文件操作（移植上游 launcher.mjs 中与 Windows 有关的部分）：
/// 校验 file:// 链接只指向本机或局域网、用资源管理器打开或定位、复制路径、按应用打开、读取附件。
/// 这些操作由页面发起，所以每一步都先校验路径，拦截可执行文件与任意外部主机。
/// </summary>
internal sealed class LocalFiles
{
    private static readonly HashSet<string> WindowsRunnableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".msi", ".msp", ".scr", ".pif", ".reg", ".msc", ".cpl", ".lnk", ".url", ".jar",
    };

    private static readonly Regex DriveRoot = new(@"^[a-zA-Z]:\\?$", RegexOptions.Compiled);
    private static readonly Regex DrivePath = new(@"^[a-zA-Z]:[\\/]", RegexOptions.Compiled);
    private static readonly Regex CmdUnsafe = new(@"[\r\n""&|<>^%!]", RegexOptions.Compiled);
    private static readonly Regex QuadrupleSlashUnc = new(@"^file:\/\/\/([^/\\]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TripleSlashBackslashUnc = new(@"^file:\/\/\/(?:\\\\|%5c%5c)([^/\\]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EncodedSlash = new(@"%2f", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EncodedBackslash = new(@"%5c", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LineAnchor = new(@"^(?:L\d+(?:(?:C|:)\d+)?(?:-L?\d+(?:(?:C|:)\d+)?)?|\d+(?:-\d+)?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DocumentExtension = new(@"\.(?:md|markdown|html?|rst|adoc|pdf)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PlainHeading = new(@"^[^/\\#?.]+$", RegexOptions.Compiled);
    private static readonly Regex TrailingAnchor = new(@"(?:#|%23)(?:L\d+(?:(?:C|:)\d+)?(?:-L?\d+(?:(?:C|:)\d+)?)?|\d+(?:-\d+)?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HeadingAfterExtension = new(@"(\.(?:md|markdown|html?|rst|adoc|pdf))(?:#|%23)[^/\\#?.]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AnchorInFragment = new(@"(?:^|#)(?:L(\d+)(?:(?:C|:)(\d+))?(?:-L?\d+(?:(?:C|:)\d+)?)?|(\d+)(?:-\d+)?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Ipv4 = new(@"^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$", RegexOptions.Compiled);
    private static readonly Regex Ipv4MappedIpv6 = new(@"^::ffff:(\d{1,3}(?:\.\d{1,3}){3})$", RegexOptions.Compiled);
    private static readonly Regex UniqueLocalIpv6 = new(@"^f[cd][0-9a-f]{2}:", RegexOptions.Compiled);
    private static readonly Regex LinkLocalIpv6 = new(@"^fe[89ab][0-9a-f]:", RegexOptions.Compiled);

    private readonly object _gate = new();
    private List<OpenWithApp>? _openWithCache;
    private double _openWithCachedAtMs;

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";

    /// <summary>同 Node 的 join：任何一段缺失（环境变量不存在）时整体视为不存在。</summary>
    private static string Combine(params string[] parts) =>
        parts.Any(part => part.Length == 0) ? "" : Path.Combine(parts);

    public static bool IsWindowsRunnableFile(string? filePath) =>
        WindowsRunnableExtensions.Contains(Path.GetExtension(filePath ?? ""));

    /// <summary>把各种写法的 file:// 链接规范化（四斜杠的 UNC、把行号锚点从路径里摘出来等）。</summary>
    private static string NormalizeFileUri(string uri)
    {
        string value = Js.Trim(uri);
        value = QuadrupleSlashUnc.Replace(value, "file://$1");
        value = TripleSlashBackslashUnc.Replace(value, "file://$1");
        int hashIndex = value.IndexOf('#');
        if (hashIndex < 0) return value;

        string before = value[..hashIndex];
        string fragment = EncodedBackslash.Replace(EncodedSlash.Replace(value[(hashIndex + 1)..], "/"), "/");
        bool isLineAnchor = LineAnchor.IsMatch(fragment);
        bool isDocumentHeading = DocumentExtension.IsMatch(before) && PlainHeading.IsMatch(fragment);
        if (isLineAnchor || isDocumentHeading) return before;

        string tail = TrailingAnchor.Replace(fragment, "");
        tail = HeadingAfterExtension.Replace(tail, "$1");
        return before + "%23" + tail.Replace("#", "%23");
    }

    /// <summary>解析 file:// 链接；不是本地文件链接时抛异常。</summary>
    private static (Uri Parsed, string Hostname) ParseFileUri(string? uri)
    {
        if (uri is null || Js.Trim(uri).Length == 0) throw new InvalidOperationException("文件路径无效");
        if (!Uri.TryCreate(NormalizeFileUri(uri), UriKind.Absolute, out Uri? parsed)) throw new InvalidOperationException("文件路径格式无效");
        if (!string.Equals(parsed.Scheme, "file", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("仅支持本地文件链接");
        // 查询串与片段不参与定位文件
        var builder = new UriBuilder(parsed) { Query = "", Fragment = "" };
        return (builder.Uri, parsed.Host.Trim('[', ']'));
    }

    private static string ToLocalFilePath(Uri parsed)
    {
        try
        {
            return parsed.LocalPath;
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("文件路径格式无效");
        }
    }

    private static bool IsNonGlobalIpv4(string host)
    {
        Match match = Ipv4.Match(host);
        if (!match.Success) return false;
        int a = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        int b = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (a is 10 or 127) return true;
        if (a == 192 && b == 168) return true;
        if (a == 172 && b is >= 16 and <= 31) return true;
        if (a == 169 && b == 254) return true;
        if (a == 100 && b is >= 64 and <= 127) return true;
        return false;
    }

    private static bool IsNonGlobalIp(string address)
    {
        string value = address.Trim().ToLowerInvariant().Trim('[', ']');
        int zone = value.IndexOf('%');
        if (zone >= 0) value = value[..zone];
        if (IPAddress.TryParse(value, out var parsed))
        {
            if (parsed.AddressFamily == AddressFamily.InterNetwork) return IsNonGlobalIpv4(value);
            if (value == "::1") return true;
            Match mapped = Ipv4MappedIpv6.Match(value);
            if (mapped.Success) return IsNonGlobalIpv4(mapped.Groups[1].Value);
            return UniqueLocalIpv6.IsMatch(value) || LinkLocalIpv6.IsMatch(value);
        }
        return false;
    }

    private static bool IsLoopbackOrKernelHost(string hostname)
    {
        string host = hostname.Trim().ToLowerInvariant().Trim('[', ']');
        if (host.Length == 0 || host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)) return true;
        return host == "wsl$";
    }

    /// <summary>
    /// 把 file:// 链接换成本机路径。只接受本机、回环名与局域网主机：
    /// 页面内容不可信，不能让它诱导本软件去访问任意外部主机上的共享（会泄露本机凭据）。
    /// </summary>
    public static async Task<string> ResolveVerifiedLocalFilePathAsync(string? uri, CancellationToken ct)
    {
        var (parsed, hostname) = ParseFileUri(uri);
        if (IsLoopbackOrKernelHost(hostname)) return ToLocalFilePath(parsed);
        string host = hostname.Trim().ToLowerInvariant().Trim('[', ']');
        if (IPAddress.TryParse(host, out _))
        {
            if (IsNonGlobalIp(host)) return ToLocalFilePath(parsed);
            throw new InvalidOperationException("仅支持本机或局域网文件路径");
        }

        IPAddress[] records;
        try
        {
            records = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("无法解析局域网主机路径");
        }
        if (records.Length == 0 || !records.All(record => IsNonGlobalIp(record.ToString())))
            throw new InvalidOperationException("仅支持本机或局域网文件路径");
        return ToLocalFilePath(parsed);
    }

    /// <summary>用系统默认方式打开，或在资源管理器里定位。</summary>
    public static async Task<JsonObject> OpenAsync(string? uri, string action, CancellationToken ct)
    {
        if (action is not ("open" or "reveal")) throw new InvalidOperationException("不支持的文件操作");
        string filePath = await ResolveVerifiedLocalFilePathAsync(uri, ct).ConfigureAwait(false);
        if (!File.Exists(filePath) && !Directory.Exists(filePath)) throw new InvalidOperationException("文件或文件夹不存在");
        bool isDirectory = Directory.Exists(filePath);
        if (action == "open" && !isDirectory && IsWindowsRunnableFile(filePath))
            throw new InvalidOperationException("该文件类型在 Windows 下可能直接执行，已拦截；请使用“打开所在文件夹”或“复制路径”");

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Env("SystemRoot") is { Length: > 0 } systemRoot ? systemRoot : @"C:\Windows", "explorer.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (action == "reveal")
        {
            string normalized = DrivePath.IsMatch(filePath) ? filePath.Replace('/', '\\') : filePath;
            if (DriveRoot.IsMatch(normalized))
            {
                startInfo.Arguments = normalized.EndsWith('\\') ? normalized : normalized + "\\";
            }
            else
            {
                string clean = normalized.TrimEnd('\\').Replace("\"", "", StringComparison.Ordinal);
                startInfo.Arguments = "/select,\"" + clean + "\"";
            }
        }
        else if (DriveRoot.IsMatch(filePath))
        {
            // 盘符根目录不能加引号：结尾的反斜杠会把引号转义掉
            startInfo.Arguments = filePath;
        }
        else
        {
            startInfo.Arguments = "\"" + filePath.TrimEnd('\\').Replace("\"", "", StringComparison.Ordinal) + "\"";
        }
        StartDetached(startInfo);
        return new JsonObject { ["ok"] = true, ["path"] = filePath };
    }

    /// <summary>把文件路径复制到剪贴板（以文件的形式，可直接粘贴到资源管理器）。</summary>
    public static async Task<JsonObject> CopyAsync(string? uri, CancellationToken ct)
    {
        string filePath = await ResolveVerifiedLocalFilePathAsync(uri, ct).ConfigureAwait(false);
        if (!File.Exists(filePath) && !Directory.Exists(filePath)) throw new InvalidOperationException("文件或文件夹不存在");

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -Command \"Set-Clipboard -LiteralPath $env:AGY_CLIPBOARD_PATH\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        startInfo.Environment["AGY_CLIPBOARD_PATH"] = filePath;
        string stderr = "";
        int status;
        using (var process = Process.Start(startInfo)!)
        {
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 进程可能刚好已退出 */ }
                throw new InvalidOperationException("操作超时");
            }
            status = process.ExitCode;
            stderr = await stderrTask.ConfigureAwait(false);
        }
        if (status != 0) throw new InvalidOperationException(Js.Trim(stderr).Length > 0 ? Js.Trim(stderr) : "复制文件失败");
        return new JsonObject { ["ok"] = true, ["path"] = filePath };
    }

    /// <summary>右键"打开方式"里可选的应用：本机检测到的编辑器、系统项和终端。</summary>
    public List<OpenWithApp> DiscoverOpenWithApps()
    {
        lock (_gate)
        {
            double nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_openWithCache is null || nowMs - _openWithCachedAtMs > 60000)
            {
                _openWithCache = ScanOpenWithApps();
                _openWithCachedAtMs = nowMs;
            }
            return _openWithCache;
        }
    }

    private static List<OpenWithApp> ScanOpenWithApps()
    {
        var editors = new List<OpenWithApp>();
        var terminals = new List<OpenWithApp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Push(List<OpenWithApp> list, OpenWithApp? item)
        {
            if (item is null || item.Id.Length == 0 || !seen.Add(item.Id)) return;
            list.Add(item);
        }

        string localAppData = Env("LOCALAPPDATA"), programFiles = Env("PROGRAMFILES"), programFilesX86 = Env("PROGRAMFILES(X86)");
        // Style 决定打开文件时用什么参数格式：VS Code 系都用 -g 文件:行:列
        (string Id, string Label, string Icon, string Style, string WinExeName, string[] CliNames, string[] Paths)[] winEditors =
        [
            ("vscode", "VS Code", "vscode", "vscode", "Code.exe", ["code"], [Combine(localAppData, "Programs", "Microsoft VS Code", "Code.exe"), Combine(programFiles, "Microsoft VS Code", "Code.exe")]),
            ("vscode-insiders", "VS Code Insiders", "vscode", "vscode", "Code - Insiders.exe", ["code-insiders"], [Combine(localAppData, "Programs", "Microsoft VS Code Insiders", "Code - Insiders.exe"), Combine(programFiles, "Microsoft VS Code Insiders", "Code - Insiders.exe")]),
            ("cursor", "Cursor", "cursor", "vscode", "Cursor.exe", ["cursor"], [Combine(localAppData, "Programs", "cursor", "Cursor.exe"), Combine(programFiles, "cursor", "Cursor.exe")]),
            ("windsurf", "Windsurf", "windsurf", "vscode", "Windsurf.exe", ["windsurf"], [Combine(localAppData, "Programs", "Windsurf", "Windsurf.exe"), Combine(programFiles, "Windsurf", "Windsurf.exe")]),
            ("trae", "Trae", "editor", "vscode", "Trae.exe", ["trae"], [Combine(localAppData, "Programs", "Trae", "Trae.exe"), Combine(programFiles, "Trae", "Trae.exe")]),
            ("zed", "Zed", "zed", "zed", "Zed.exe", ["zed"], [Combine(localAppData, "Programs", "Zed", "Zed.exe"), Combine(localAppData, "Programs", "Zed", "bin", "zed.exe")]),
            ("antigravity", "Antigravity", "antigravity", "vscode", "Antigravity.exe", ["antigravity"], [Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe"), Combine(localAppData, "Programs", "antigravity", "Antigravity.exe"), Combine(programFiles, "Antigravity", "Antigravity.exe")]),
            ("sublime", "Sublime Text", "sublime", "sublime", "sublime_text.exe", ["subl"], [Combine(programFiles, "Sublime Text", "sublime_text.exe"), Combine(programFiles, "Sublime Text 3", "sublime_text.exe")]),
            ("notepadpp", "Notepad++", "editor", "notepadpp", "notepad++.exe", ["notepad++"], [Combine(programFiles, "Notepad++", "notepad++.exe"), Combine(programFilesX86, "Notepad++", "notepad++.exe")]),
        ];
        foreach (var (id, label, icon, style, winExeName, cliNames, paths) in winEditors)
        {
            string command = FirstExisting(paths);
            if (command.Length == 0) command = FindInPath(cliNames, winExeName);
            if (command.Length > 0) Push(editors, new OpenWithApp(id, label, "editor", icon, style, command));
        }

        string visualStudio = ScanVisualStudio();
        if (visualStudio.Length > 0) Push(editors, new OpenWithApp("visualstudio", "Visual Studio", "editor", "visualstudio", "vs", visualStudio));
        foreach (var jetBrains in ScanJetBrains()) Push(editors, jetBrains);

        string windowsApps = Combine(localAppData, "Microsoft", "WindowsApps");
        string terminal = FirstExisting([Combine(windowsApps, "wt.exe")]);
        if (terminal.Length == 0) terminal = FindInPath(["wt"], "");
        if (terminal.Length == 0 && windowsApps.Length > 0)
        {
            try
            {
                if (Directory.GetFiles(windowsApps, "wt.exe").Length > 0) terminal = Combine(windowsApps, "wt.exe");
            }
            catch (UnauthorizedAccessException) { }
            catch (DirectoryNotFoundException) { }
        }
        if (terminal.Length > 0) Push(terminals, new OpenWithApp("terminal", "Terminal", "terminal", "terminal", "terminal-wt", terminal));

        string gitBash = FirstExisting([
            Combine(programFiles, "Git", "git-bash.exe"),
            Combine(programFilesX86, "Git", "git-bash.exe"),
            Combine(localAppData, "Programs", "Git", "git-bash.exe"),
        ]);
        if (gitBash.Length > 0) Push(terminals, new OpenWithApp("git-bash", "Git Bash", "terminal", "gitbash", "terminal-gitbash", gitBash));
        string wsl = FirstExisting([Combine(Env("SystemRoot") is { Length: > 0 } root ? root : @"C:\Windows", "System32", "wsl.exe")]);
        if (wsl.Length > 0) Push(terminals, new OpenWithApp("wsl", "WSL", "terminal", "wsl", "terminal-wsl", wsl));

        return
        [
            .. editors,
            new OpenWithApp("default", "Default app", "system", "default", "default", ""),
            new OpenWithApp("explorer", "File Explorer", "system", "explorer", "explorer", ""),
            .. terminals,
        ];
    }

    private static string FirstExisting(IEnumerable<string> paths) => paths.FirstOrDefault(path => path.Length > 0 && File.Exists(path)) ?? "";

    private static string FindInPath(string[] cliNames, string winExeName)
    {
        var directories = (Env("PATH") is { Length: > 0 } path ? path : Env("Path"))
            .Split(';', StringSplitOptions.RemoveEmptyEntries).Select(Js.Trim).Where(dir => dir.Length > 0);
        string commandFallback = "";
        foreach (string directory in directories)
        {
            foreach (string cli in cliNames)
            {
                string exePath = Path.Combine(directory, cli + ".exe");
                if (File.Exists(exePath)) return exePath;
                string cmdPath = Path.Combine(directory, cli + ".cmd");
                if (!File.Exists(cmdPath)) continue;
                if (winExeName.Length > 0)
                {
                    string parentExe = FirstExisting([Path.Combine(directory, "..", winExeName), Path.Combine(directory, "..", "..", "..", "..", winExeName)]);
                    if (parentExe.Length > 0) return parentExe;
                }
                if (commandFallback.Length == 0) commandFallback = cmdPath;
            }
        }
        return commandFallback;
    }

    private static string ScanVisualStudio()
    {
        foreach (string programFiles in new[] { Env("PROGRAMFILES"), Env("PROGRAMFILES(X86)") }.Where(part => part.Length > 0))
        {
            string basePath = Path.Combine(programFiles, "Microsoft Visual Studio");
            if (!Directory.Exists(basePath)) continue;
            string[] years;
            try { years = [.. Directory.GetDirectories(basePath).Select(Path.GetFileName).Where(name => name is not null).OrderByDescending(name => name, StringComparer.Ordinal).Cast<string>()]; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (string year in years)
            {
                string[] editions;
                try { editions = [.. Directory.GetDirectories(Path.Combine(basePath, year)).Select(Path.GetFileName).Where(name => name is not null).Cast<string>()]; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (string edition in editions)
                {
                    string devenv = Path.Combine(basePath, year, edition, "Common7", "IDE", "devenv.exe");
                    if (File.Exists(devenv)) return devenv;
                }
            }
        }
        return "";
    }

    private static List<OpenWithApp> ScanJetBrains()
    {
        (string Id, string Label, string Exe, Regex Pattern)[] specs =
        [
            ("idea", "IntelliJ IDEA", "idea64.exe", new Regex(@"intellij\s*idea", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("pycharm", "PyCharm", "pycharm64.exe", new Regex(@"pycharm", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("webstorm", "WebStorm", "webstorm64.exe", new Regex(@"webstorm", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("goland", "GoLand", "goland64.exe", new Regex(@"goland", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("rider", "Rider", "rider64.exe", new Regex(@"rider", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("clion", "CLion", "clion64.exe", new Regex(@"clion", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("phpstorm", "PhpStorm", "phpstorm64.exe", new Regex(@"phpstorm", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("datagrip", "DataGrip", "datagrip64.exe", new Regex(@"datagrip", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ];
        string localAppData = Env("LOCALAPPDATA"), programFiles = Env("PROGRAMFILES");
        var roots = new[] { Combine(localAppData, "Programs"), Combine(programFiles, "JetBrains") }.Where(root => root.Length > 0);
        var found = new List<OpenWithApp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            string[] entries;
            try { entries = [.. Directory.GetDirectories(root).Select(Path.GetFileName).Where(name => name is not null).Cast<string>()]; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (string entry in entries)
            {
                foreach (var (id, label, exe, pattern) in specs)
                {
                    if (seen.Contains(id) || !pattern.IsMatch(entry)) continue;
                    string binary = Path.Combine(root, entry, "bin", exe);
                    if (!File.Exists(binary)) continue;
                    seen.Add(id);
                    found.Add(new OpenWithApp(id, label, "editor", "jetbrains", "jetbrains", binary));
                }
            }
        }
        return found;
    }

    /// <summary>用指定应用打开文件（可带行列号），默认应用与资源管理器走 <see cref="OpenAsync"/>。</summary>
    public async Task<JsonObject> OpenWithAsync(string? uri, string? appId, double? line, double? column, CancellationToken ct)
    {
        string id = Js.Trim(appId ?? "");
        if (id.Length == 0 || id == "default")
        {
            JsonObject opened = await OpenAsync(uri, "open", ct).ConfigureAwait(false);
            opened["appId"] = "default";
            opened["label"] = "Default app";
            return opened;
        }
        if (id == "explorer")
        {
            JsonObject revealed = await OpenAsync(uri, "reveal", ct).ConfigureAwait(false);
            revealed["appId"] = "explorer";
            revealed["label"] = "File Explorer";
            return revealed;
        }

        OpenWithApp? app = DiscoverOpenWithApps().FirstOrDefault(candidate => candidate.Id == id);
        if (app is null || app.Command.Length == 0) throw new InvalidOperationException("未在本机检测到所选应用");

        (double? AnchorLine, double? AnchorColumn) anchor = ParseFileUriAnchor(uri);
        double? targetLine = line is { } requestedLine && double.IsFinite(requestedLine) && Math.Truncate(requestedLine) == requestedLine && requestedLine > 0 ? requestedLine : anchor.AnchorLine;
        double? targetColumn = column is { } requestedColumn && double.IsFinite(requestedColumn) && Math.Truncate(requestedColumn) == requestedColumn && requestedColumn > 0 ? requestedColumn : anchor.AnchorColumn;
        string filePath = await ResolveVerifiedLocalFilePathAsync(uri, ct).ConfigureAwait(false);
        if (!File.Exists(filePath) && !Directory.Exists(filePath)) throw new InvalidOperationException("文件或文件夹不存在");
        bool isDirectory = Directory.Exists(filePath);
        string targetDirectory = isDirectory ? filePath : Path.GetDirectoryName(filePath) ?? "";

        string command = app.Command;
        List<string> arguments = [filePath];
        switch (app.Style)
        {
            case "vscode":
                arguments = isDirectory || targetLine is null ? [filePath] : ["-g", $"{filePath}:{Js.NumberText(targetLine.Value)}:{targetColumn ?? 1}"];
                break;
            case "zed":
            case "sublime":
                arguments = isDirectory || targetLine is null ? [filePath] : [$"{filePath}:{Js.NumberText(targetLine.Value)}" + (targetColumn is { } columnValue ? ":" + Js.NumberText(columnValue) : "")];
                break;
            case "notepadpp":
                arguments = isDirectory ? [filePath]
                    : targetLine is { } notepadLine ? [.. (targetColumn is { } notepadColumn ? new[] { $"-n{Js.NumberText(notepadLine)}", $"-c{Js.NumberText(notepadColumn)}" } : new[] { $"-n{Js.NumberText(notepadLine)}" }), filePath]
                    : [filePath];
                break;
            case "jetbrains":
                arguments = isDirectory ? [filePath]
                    : targetLine is { } jetbrainsLine ? [.. (targetColumn is { } jetbrainsColumn ? new[] { "--line", Js.NumberText(jetbrainsLine), "--column", Js.NumberText(jetbrainsColumn) } : new[] { "--line", Js.NumberText(jetbrainsLine) }), filePath]
                    : [filePath];
                break;
            case "vs":
                arguments = isDirectory ? [filePath] : ["/Edit", filePath];
                break;
            case "terminal-wt":
                arguments = ["-d", targetDirectory];
                break;
            case "terminal-gitbash":
                arguments = ["--cd=" + targetDirectory];
                break;
            case "terminal-wsl":
                arguments = ["--cd", targetDirectory];
                break;
        }

        var startInfo = new ProcessStartInfo { FileName = command, UseShellExecute = false, CreateNoWindow = app.Kind != "terminal" };
        if (command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // .cmd 经 cmd.exe 解释，参数里的敏感字符会被当成命令，含这类字符的路径一律拦截
            if (CmdUnsafe.IsMatch(command) || arguments.Any(CmdUnsafe.IsMatch))
                throw new InvalidOperationException("当前文件路径包含 Windows 批处理敏感字符，已拦截 .cmd 启动；请使用可执行程序或“打开所在文件夹”");
            arguments = ["/d", "/s", "/c", command, .. arguments];
            startInfo.FileName = Env("ComSpec") is { Length: > 0 } comSpec ? comSpec : "cmd.exe";
        }
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        StartDetached(startInfo);
        return new JsonObject
        {
            ["ok"] = true,
            ["path"] = filePath,
            ["appId"] = app.Id,
            ["label"] = app.Label,
            ["line"] = Js.Num(targetLine),
            ["column"] = Js.Num(targetColumn),
        };
    }

    /// <summary>从链接的片段里读出行列号（#L10、#L10C5、#10-20 等）。</summary>
    private static (double? Line, double? Column) ParseFileUriAnchor(string? uri)
    {
        string value = Js.Trim(uri ?? "");
        int hashIndex = value.IndexOf('#');
        if (hashIndex < 0) return (null, null);
        string tail;
        try
        {
            tail = Uri.UnescapeDataString(value[(hashIndex + 1)..]);
        }
        catch (UriFormatException)
        {
            tail = value[(hashIndex + 1)..];
        }
        Match match = AnchorInFragment.Match(tail);
        if (!match.Success) return (null, null);
        double? Parsed(string text) => double.TryParse(text, out double number) && double.IsFinite(number) && Math.Truncate(number) == number && number > 0 ? number : null;
        return (Parsed(match.Groups[1].Value.Length > 0 ? match.Groups[1].Value : match.Groups[3].Value), match.Groups[2].Success ? Parsed(match.Groups[2].Value) : null);
    }

    private static void StartDetached(ProcessStartInfo startInfo)
    {
        try
        {
            using Process? process = Process.Start(startInfo);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 目标程序启动失败时不在页面里报错，与上游一致（静默忽略）
        }
    }

    private static readonly Dictionary<string, (string Kind, string MimeType)> AttachMedia = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = ("media", "image/png"), [".jpg"] = ("media", "image/jpeg"), [".jpeg"] = ("media", "image/jpeg"),
        [".gif"] = ("media", "image/gif"), [".webp"] = ("media", "image/webp"), [".bmp"] = ("media", "image/bmp"),
        [".pdf"] = ("doc", "application/pdf"),
        [".docx"] = ("doc", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        [".doc"] = ("doc", "application/msword"),
        [".xlsx"] = ("doc", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        [".xls"] = ("doc", "application/vnd.ms-excel"),
        [".pptx"] = ("doc", "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        [".ppt"] = ("doc", "application/vnd.ms-powerpoint"),
        [".odt"] = ("doc", "application/vnd.oasis.opendocument.text"),
        [".ods"] = ("doc", "application/vnd.oasis.opendocument.spreadsheet"),
        [".odp"] = ("doc", "application/vnd.oasis.opendocument.presentation"),
        [".rtf"] = ("doc", "application/rtf"),
        [".zip"] = ("media", "application/zip"), [".mp4"] = ("media", "video/mp4"), [".webm"] = ("media", "video/webm"),
        [".wav"] = ("media", "audio/wav"), [".mp3"] = ("media", "audio/mp3"), [".m4a"] = ("media", "audio/m4a"),
        [".aac"] = ("media", "audio/aac"), [".ogg"] = ("media", "audio/ogg"), [".flac"] = ("media", "audio/flac"),
        [".opus"] = ("media", "audio/opus"), [".weba"] = ("media", "audio/webm"),
    };

    /// <summary>读取要附加到对话里的文件：图片与文档（10MB 以内）直接给出内容，其余只给出引用。</summary>
    public static async Task<JsonObject> ReadForAttachAsync(string? uri, CancellationToken ct)
    {
        string filePath = await ResolveVerifiedLocalFilePathAsync(uri, ct).ConfigureAwait(false);
        if (!File.Exists(filePath) && !Directory.Exists(filePath)) throw new InvalidOperationException("文件或文件夹不存在");
        var info = new FileInfo(filePath);
        string name = Path.GetFileName(filePath);
        string normalizedUri = new Uri(filePath).AbsoluteUri;
        if (Directory.Exists(filePath))
            return new JsonObject { ["ok"] = true, ["mode"] = "mention", ["kind"] = "directory", ["uri"] = normalizedUri, ["path"] = filePath, ["name"] = name, ["isDirectory"] = true };

        const long limit = 10 * 1024 * 1024;
        long size = info.Length;
        if (AttachMedia.TryGetValue(Path.GetExtension(filePath), out var spec) && size is >= 0 and <= limit)
        {
            byte[] buffer = File.ReadAllBytes(filePath);
            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "media",
                ["kind"] = "file",
                ["uri"] = normalizedUri,
                ["path"] = filePath,
                ["name"] = name,
                ["mimeType"] = spec.MimeType,
                ["size"] = buffer.Length,
                ["base64"] = Convert.ToBase64String(buffer),
                ["isDirectory"] = false,
            };
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = "mention",
            ["kind"] = "file",
            ["uri"] = normalizedUri,
            ["path"] = filePath,
            ["name"] = name,
            ["size"] = size,
            ["oversized"] = AttachMedia.ContainsKey(Path.GetExtension(filePath)) && size > limit,
            ["isDirectory"] = false,
        };
    }
}
