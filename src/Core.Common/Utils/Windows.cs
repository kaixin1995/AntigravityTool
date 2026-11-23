using System.Security.Principal;

namespace Core.Common.Utils;

public static class AdminCheck
{
    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>命名互斥体单实例（对齐 netch SingleInstanceService 语义）。</summary>
public sealed class SingleInstance : IDisposable
{
    private Mutex? _mutex;

    /// <summary>尝试成为首个实例。返回 false 表示已有实例在运行。</summary>
    public bool TryAcquire(string name = @"Global\AntigravityAccountManager")
    {
        _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        if (createdNew) return true;
        _mutex.Dispose();
        _mutex = null;
        return false;
    }

    public void Dispose()
    {
        try { _mutex?.ReleaseMutex(); } catch { /* ignore */ }
        _mutex?.Dispose();
        _mutex = null;
    }
}
