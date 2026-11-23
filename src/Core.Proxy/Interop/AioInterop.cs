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

/// <summary>Redirector.bin 的真实 P/Invoke 绑定。</summary>
public sealed partial class AioInterop : IAioInterop
{
    public const string DriverName = "netfilter2";

    // netch 输出 TargetExt=.bin；LibraryImport 按 DLL 名解析（搜索路径含 exe 目录与 PATH）
    private const string Lib = "Redirector.bin";

    public bool Register(string driverName)
    {
        try { return aio_register(driverName); } catch (DllNotFoundException) { throw; }
    }

    public bool Unregister(string driverName) => aio_unregister(driverName);

    public bool Dial(AioType type, string value) => aio_dial((int)type, value);

    public bool Init() => aio_init();

    public void Free() => aio_free();

    public ulong GetUploadedBytes() => aio_getUP();

    public ulong GetDownloadedBytes() => aio_getDL();

    [System.Runtime.InteropServices.LibraryImport(Lib, EntryPoint = "aio_register", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool aio_register(string name);

    [System.Runtime.InteropServices.LibraryImport(Lib, EntryPoint = "aio_unregister", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool aio_unregister(string name);

    [System.Runtime.InteropServices.LibraryImport(Lib, EntryPoint = "aio_dial", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool aio_dial(int name, string value);

    [System.Runtime.InteropServices.LibraryImport(Lib, EntryPoint = "aio_init")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool aio_init();

    [System.Runtime.InteropServices.LibraryImport(Lib, EntryPoint = "aio_free")]
    private static partial void aio_free();

    [System.Runtime.InteropServices.LibraryImport(Lib, EntryPoint = "aio_getUP")]
    private static partial ulong aio_getUP();

    [System.Runtime.InteropServices.LibraryImport(Lib, EntryPoint = "aio_getDL")]
    private static partial ulong aio_getDL();
}
