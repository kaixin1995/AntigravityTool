using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Core.Common.Logging;
using Core.Common.Utils;

namespace Core.Proxy.Interop;

/// <summary>
/// AIO 配置类型（照搬 netch Redirector/Based.h 的 AIO_TYPE 枚举，顺序即数值 0-18）。
/// </summary>
public enum AioType
{
    FilterLoopback = 0,
    FilterIntranet,
    FilterParent,
    FilterIcmp,
    FilterTcp,
    FilterUdp,
    FilterDns,

    Icmping,

    DnsOnly,
    DnsProx,
    DnsHost,
    DnsPort,

    TgtHost,
    TgtPort,
    TgtUser,
    TgtPass,

    ClrName,
    AddName,
    BypName,
}

/// <summary>P/Invoke 接口（抽象以便单测 mock 验证调用序列）。</summary>
public interface IAioInterop
{
    /// <summary>安装内核驱动（nf_registerDriver）。</summary>
    bool Register(string driverName);

    /// <summary>卸载内核驱动（nf_unregisterDriver）。</summary>
    bool Unregister(string driverName);

    /// <summary>下发一项配置。</summary>
    bool Dial(AioType type, string value);

    /// <summary>启动拦截（阻塞式初始化）。</summary>
    bool Init();

    /// <summary>停止并释放。</summary>
    void Free();

    ulong GetUploadedBytes();

    ulong GetDownloadedBytes();
}

/// <summary>Redirector.bin 的真实 P/Invoke 绑定（自动从 bin\ 目录解析 Redirector.bin 及 nfapi.dll）。</summary>
public sealed partial class AioInterop : IAioInterop
{
    public const string DriverName = "netfilter2";

    // netch 输出 TargetExt=.bin；静态构造器注册 DllImportResolver + PATH，确保能找到 bin\Redirector.bin 与 bin\nfapi.dll
    private const string Lib = "Redirector.bin";

    private static int _resolverRegistered;

    static AioInterop()
    {
        EnsureNativeSearchPath();
    }

    public static void EnsureNativeSearchPath()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0) return;

        // 兼容常规发布与单文件自解压：将所有候选 bin 目录加入 PATH
        var candidateDirs = new[]
        {
            AppPaths.NativeBinDirectory,
            Path.Combine(AppPaths.ExecutableDirectory, "bin"),
            Path.Combine(AppContext.BaseDirectory, "bin"),
        }
        .Where(d => !string.IsNullOrWhiteSpace(d))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

        try
        {
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in candidateDirs)
            {
                if (Directory.Exists(dir) && !currentPath.Contains(dir, StringComparison.OrdinalIgnoreCase))
                    currentPath = $"{dir};{currentPath}";
            }
            Environment.SetEnvironmentVariable("PATH", currentPath);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"追加原生组件 PATH 失败：{ex.Message}");
        }

        NativeLibrary.SetDllImportResolver(typeof(AioInterop).Assembly, (libraryName, assembly, searchPath) =>
        {
            if (!string.Equals(libraryName, Lib, StringComparison.OrdinalIgnoreCase))
                return IntPtr.Zero;

            var nfApi = AppPaths.NfApiDllPath;
            if (File.Exists(nfApi))
                NativeLibrary.TryLoad(nfApi, out _);

            var redirector = AppPaths.RedirectorDllPath;
            if (File.Exists(redirector) && NativeLibrary.TryLoad(redirector, out var handle))
                return handle;

            return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var fallback) ? fallback : IntPtr.Zero;
        });
    }

    public bool Register(string driverName) => aio_register(driverName);

    public bool Unregister(string driverName) => aio_unregister(driverName);

    public bool Dial(AioType type, string value) => aio_dial((int)type, value);

    public bool Init() => aio_init();

    public void Free() => aio_free();

    public ulong GetUploadedBytes() => aio_getUP();

    public ulong GetDownloadedBytes() => aio_getDL();

    [LibraryImport(Lib, EntryPoint = "aio_register", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool aio_register(string name);

    [LibraryImport(Lib, EntryPoint = "aio_unregister", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool aio_unregister(string name);

    [LibraryImport(Lib, EntryPoint = "aio_dial", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool aio_dial(int name, string value);

    [LibraryImport(Lib, EntryPoint = "aio_init")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool aio_init();

    [LibraryImport(Lib, EntryPoint = "aio_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void aio_free();

    [LibraryImport(Lib, EntryPoint = "aio_getUP")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial ulong aio_getUP();

    [LibraryImport(Lib, EntryPoint = "aio_getDL")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial ulong aio_getDL();
}
