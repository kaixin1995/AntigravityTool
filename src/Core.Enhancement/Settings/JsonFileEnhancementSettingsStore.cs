using System.Text;
using System.Text.Json;

namespace Core.Enhancement.Settings;

/// <summary>
/// 落盘的设置存储：数据目录下的 settings.json（与上游的存储格式相同），临时文件 + 改名的方式原子写入。
/// </summary>
public sealed class JsonFileEnhancementSettingsStore : IEnhancementSettingsStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private EnhancementSettings _current;

    public JsonFileEnhancementSettingsStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "settings.json");
        _current = Load();
    }

    public event Action? Changed;

    public EnhancementSettings Get()
    {
        lock (_gate) return _current.Clone();
    }

    public EnhancementSettings? SetPatch(JsonElement patch, out string? error)
    {
        EnhancementSettings? next;
        lock (_gate) next = _current.TryApplyPatch(patch, out error);
        if (next is null) return null;
        Replace(next);
        return next.Clone();
    }

    public void Replace(EnhancementSettings settings)
    {
        lock (_gate)
        {
            _current = settings.Clone();
            try
            {
                string temp = _path + ".tmp";
                File.WriteAllText(temp, _current.ToJson(), new UTF8Encoding(false));
                File.Move(temp, _path, overwrite: true);
            }
            catch (IOException)
            {
                // 写不进磁盘时设置只在本次运行内生效
            }
            catch (UnauthorizedAccessException)
            {
                // 写不进磁盘时设置只在本次运行内生效
            }
        }
        Changed?.Invoke();
    }

    private EnhancementSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new EnhancementSettings();
            return EnhancementSettings.FromJson(JsonDocument.Parse(File.ReadAllText(_path)).RootElement.Clone()) ?? new EnhancementSettings();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return new EnhancementSettings();
        }
    }
}
