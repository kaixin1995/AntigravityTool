using System.Text;
using System.Text.Json;

namespace Core.Common.Io;

/// <summary>
/// 原子文件写入：临时文件 + File.Replace（保留 .bak 备份）。
/// 对齐 AM `utils::fs::write_atomic` 与 netch `Configuration.SaveAsync` 的可靠性语义。
/// </summary>
public static class AtomicFile
{
    public static void WriteText(string path, string content)
        => WriteBytes(path, Encoding.UTF8.GetBytes(content));

    public static void WriteJson<T>(string path, T value, System.Text.Json.JsonSerializerOptions? options = null)
        => WriteText(path, System.Text.Json.JsonSerializer.Serialize(value, options ?? JsonOpts.Default));

    public static void WriteBytes(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = path + ".tmp";
        var backup = path + ".bak";
        File.WriteAllBytes(tmp, bytes);

        if (File.Exists(path))
        {
            // File.Replace 目标存在：tmp -> path，原 path -> backup（原子交换 + 留备份）
            File.Replace(tmp, path, backup, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tmp, path);
        }
    }

    public static string? ReadTextIf(string path, Func<string, bool> predicate)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var text = File.ReadAllText(path);
            return predicate(text) ? text : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>全局 JSON 序列化选项（与 netch Global.NewCustomJsonSerializerOptions 对齐）。</summary>
public static class JsonOpts
{
    public static readonly JsonSerializerOptions Default = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}
