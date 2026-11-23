using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Core.Common.Logging;
using Core.Proxy.Interop;

namespace Core.Proxy.Driver;

/// <summary>内核驱动服务抽象（便于单测隔离，绝不触碰宿主机 System32）。</summary>
public interface INetFilterDriverService
{
    bool EnsureInstalled();
    void Uninstall();
    bool IsServiceInstalled();
    bool IsServiceRunning();
}

/// <summary>
/// netfilter2 驱动管理（对齐 netch NFController.CheckDriver / UninstallDriver）：
/// 比较 bin\nfdriver.sys 与 %SystemRoot%\System32\drivers\netfilter2.sys 的文件版本，
/// 缺失/过期/主版本不同则重装，随后 aio_register 注册为内核服务。
/// </summary>
[SupportedOSPlatform("windows")]
public class NetFilterDriverService : INetFilterDriverService
{
    private const string ServiceName = "netfilter2";
    private readonly string _bundledSysPath;
    private readonly IAioInterop _aio;

    public NetFilterDriverService(string bundledSysPath, IAioInterop aio)
    {
        _bundledSysPath = bundledSysPath;
        _aio = aio;
    }

    private static string SystemDriverPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "netfilter2.sys");

    /// <summary>确保驱动已安装且与内置版本一致。返回 true 表示就绪。</summary>
    public bool EnsureInstalled()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("netfilter2 仅支持 Windows");
        if (!File.Exists(_bundledSysPath))
            throw new FileNotFoundException($"缺少内置驱动文件：{_bundledSysPath}", _bundledSysPath);

        var bundledVersion = GetFileVersion(_bundledSysPath);
        var systemVersion = File.Exists(SystemDriverPath) ? GetFileVersion(SystemDriverPath) : null;

        bool needInstall = !File.Exists(SystemDriverPath)
            || systemVersion is null
            || bundledVersion is null
            || bundledVersion != systemVersion;

        if (!needInstall)
        {
            // 版本一致，确保服务存在
            try
            {
                using var sc = new ServiceController(ServiceName);
                _ = sc.Status;
                return true;
            }
            catch (InvalidOperationException)
            {
                needInstall = true; // 服务未注册
            }
        }

        AppLog.Info($"安装 netfilter2 驱动（内置 {bundledVersion?.ToString() ?? "?"} → 系统 {systemVersion?.ToString() ?? "缺失"}）…");

        // 1. 停止并注销旧服务
        try
        {
            using (var sc = new ServiceController(ServiceName))
            {
                if (sc.Status != ServiceControllerStatus.Stopped)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5));
                }
            }
        }
        catch { /* 服务不存在或已停止 */ }
        try { _aio.Unregister(ServiceName); } catch (Exception ex) { AppLog.Warn($"aio_unregister: {ex.Message}"); }

        // 2. 覆盖复制驱动文件
        var systemDir = Path.GetDirectoryName(SystemDriverPath)!;
        Directory.CreateDirectory(systemDir);
        File.Copy(_bundledSysPath, SystemDriverPath, overwrite: true);

        // 3. 注册内核服务（Redirector 内部 CreateService）
        if (!_aio.Register(ServiceName))
            throw new InvalidOperationException("aio_register(netfilter2) 失败：驱动注册被拒绝（检查文件与权限）");

        AppLog.Info("netfilter2 驱动安装完成");
        return true;
    }

    /// <summary>卸载驱动服务（菜单「卸载 NF 服务」）。</summary>
    public void Uninstall()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5));
            }
        }
        catch { /* ignore */ }
        try { _aio.Unregister(ServiceName); } catch { /* ignore */ }
        try { if (File.Exists(SystemDriverPath)) File.Delete(SystemDriverPath); } catch { /* ignore */ }
        AppLog.Info("netfilter2 驱动已卸载");
    }

    /// <summary>驱动是否就绪（服务存在）。</summary>
    public bool IsServiceInstalled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var sc = new ServiceController(ServiceName);
            _ = sc.Status;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>netfilter2 内核服务当前是否处于 Running 状态（供看门狗健康巡检使用）。</summary>
    public bool IsServiceRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var sc = new ServiceController(ServiceName);
            return sc.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            return false;
        }
    }

    internal static Version? GetFileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.FileMajorPart != 0 || info.FileMinorPart != 0 || info.FileBuildPart != 0 || info.FilePrivatePart != 0)
            {
                return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            }
            if (!string.IsNullOrWhiteSpace(info.FileVersion))
            {
                var cleaned = info.FileVersion.Replace(',', '.').Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (Version.TryParse(cleaned, out var parsed)) return parsed;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
