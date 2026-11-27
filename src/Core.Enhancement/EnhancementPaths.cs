namespace Core.Enhancement;

/// <summary>
/// Antigravity 客户端与增强组件相关的路径（移植上游 paths.mjs 的 Windows 部分，支持同样的环境变量覆盖）。
/// </summary>
public static class EnhancementPaths
{
    /// <summary>客户端用户数据目录：%APPDATA%\Antigravity，可用 ANTIGRAVITY_USER_DATA_DIR 覆盖。</summary>
    public static string AntigravityUserDataDirectory()
    {
        Func<string, string?> env = Environment.GetEnvironmentVariable;
        var overrideDir = env("ANTIGRAVITY_USER_DATA_DIR");
        if (!string.IsNullOrEmpty(overrideDir)) return overrideDir;
        var appData = env("APPDATA");
        if (string.IsNullOrEmpty(appData))
            appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming");
        return Path.Combine(appData, "Antigravity");
    }

    /// <summary>
    /// 调试端口文件（内容第一行是端口号）。带 --remote-debugging-port=0 启动的 Chromium 系应用会写入这个文件；
    /// 可用 ANTIGRAVITY_CDP_PORT_FILE / AGY_BROWSER_ACTIVE_PORT_FILE 覆盖路径。
    /// </summary>
    public static string DevToolsPortFile()
    {
        Func<string, string?> env = Environment.GetEnvironmentVariable;
        var overrideFile = env("ANTIGRAVITY_CDP_PORT_FILE");
        if (string.IsNullOrEmpty(overrideFile)) overrideFile = env("AGY_BROWSER_ACTIVE_PORT_FILE");
        return !string.IsNullOrEmpty(overrideFile) ? overrideFile : Path.Combine(AntigravityUserDataDirectory(), "DevToolsActivePort");
    }

    /// <summary>客户端本地会话数据目录：~\.gemini\antigravity，可用 ANTIGRAVITY_APP_DATA_DIR 覆盖。</summary>
    public static string AntigravityDataDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable("ANTIGRAVITY_APP_DATA_DIR");
        if (!string.IsNullOrEmpty(overrideDir)) return overrideDir;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity");
    }
}
