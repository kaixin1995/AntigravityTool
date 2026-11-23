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

    public static string AppBaseDirectory
    {
        get
        {
            var baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDir))
                return baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var exe = Environment.ProcessPath;
            return string.IsNullOrEmpty(exe) ? Environment.CurrentDirectory : Path.GetDirectoryName(exe)!;
        }
    }

    public static string NativeBinDirectory => Path.Combine(AppBaseDirectory, "bin");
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
