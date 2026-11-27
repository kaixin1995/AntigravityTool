using System.Text.Json;

namespace Core.Enhancement.Settings;

/// <summary>增强设置的读写入口：应用里由配置文件实现，测试里用内存实现。</summary>
public interface IEnhancementSettingsStore
{
    EnhancementSettings Get();

    /// <summary>应用页面发来的补丁；成功后返回完整设置并触发 <see cref="Changed"/>，失败返回 null 和原因。</summary>
    EnhancementSettings? SetPatch(JsonElement patch, out string? error);

    /// <summary>整体替换（本软件界面修改设置后调用），并触发 <see cref="Changed"/>。</summary>
    void Replace(EnhancementSettings settings);

    event Action? Changed;
}

public sealed class InMemoryEnhancementSettingsStore : IEnhancementSettingsStore
{
    private EnhancementSettings _current;

    public InMemoryEnhancementSettingsStore(EnhancementSettings? initial = null)
    {
        _current = initial ?? new EnhancementSettings();
    }

    public event Action? Changed;

    public EnhancementSettings Get() => _current.Clone();

    public EnhancementSettings? SetPatch(JsonElement patch, out string? error)
    {
        var next = _current.TryApplyPatch(patch, out error);
        if (next is null) return null;
        Replace(next);
        return next.Clone();
    }

    public void Replace(EnhancementSettings settings)
    {
        _current = settings.Clone();
        Changed?.Invoke();
    }
}
