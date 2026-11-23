namespace Core.Common.Utils;

/// <summary>
/// 应用路径解析：默认 %APPDATA%\AntigravityAccountManager，
/// 支持便携模式（exe 同目录存在 portable.flag 时使用 .\data）。
/// </summary>
public static class AppPaths
{
    private static string? _override;

    public static void OverrideDataDirectory(string path) => _override = path;

    public static string DataDirectory
    {
        get
        {
            if (!string.IsNullOrEmpty(_override)) return _override;
            var portableFlag = Path.Combine(AppBaseDirectory, "portable.flag");
            if (File.Exists(portableFlag))
                return Path.Combine(AppBaseDirectory, "data");
            var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appdata, "AntigravityAccountManager");
        }
    }

    /// <summary>当前可执行文件完整路径（例如 D:\Tools\AntigravityManager.exe）；非 .exe 宿主时为 null。</summary>
    public static string? ExecutablePath
    {
        get
        {
            var exe = Environment.ProcessPath;
            return !string.IsNullOrWhiteSpace(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? exe
                : null;
        }
    }

    /// <summary>实际可执行文件（.exe）所在目录——单文件发布时始终指向真实 .exe 目录而非 %TEMP% 解压目录。</summary>
    public static string ExecutableDirectory
    {
        get
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
            var baseDir = AppContext.BaseDirectory;
            return string.IsNullOrEmpty(baseDir)
                ? Environment.CurrentDirectory
                : baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    /// <summary>应用基目录（用于 portable.flag、便携数据与自身绕过规则）。</summary>
    public static string AppBaseDirectory => ExecutableDirectory;

    /// <summary>
    /// 原生二进制目录（兼容常规发布与单文件自解压发布）：
    /// 依次探测 &lt;ExeDir&gt;\bin、&lt;AppContext.BaseDirectory&gt;\bin、&lt;ExeDir&gt;。
    /// </summary>
    public static string NativeBinDirectory
    {
        get
        {
            var exeBin = Path.Combine(ExecutableDirectory, "bin");
            if (File.Exists(Path.Combine(exeBin, "Redirector.bin"))) return exeBin;

            var extractBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(extractBase))
            {
                var extractBin = Path.Combine(extractBase, "bin");
                if (File.Exists(Path.Combine(extractBin, "Redirector.bin"))) return extractBin;
            }

            if (File.Exists(Path.Combine(ExecutableDirectory, "Redirector.bin")))
                return ExecutableDirectory;

            return exeBin;
        }
    }
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public static string AccountsDirectory => Path.Combine(DataDirectory, "accounts");
    public static string AccountsIndexPath => Path.Combine(DataDirectory, "accounts.json");
    public static string ConfigPath => Path.Combine(DataDirectory, "config.json");
    public static string DeviceOriginalPath => Path.Combine(DataDirectory, "device_original.json");

    public static string RedirectorDllPath => Path.Combine(NativeBinDirectory, "Redirector.bin");
    public static string NfDriverSysPath => Path.Combine(NativeBinDirectory, "nfdriver.sys");
    public static string NfApiDllPath => Path.Combine(NativeBinDirectory, "nfapi.dll");

    public static void EnsureAll()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(AccountsDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }
}
