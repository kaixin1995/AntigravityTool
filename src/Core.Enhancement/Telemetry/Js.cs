using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>
/// 移植上游 JavaScript 模块时用到的"按 JS 语义"的小工具。
/// JS 里所有数字都是双精度浮点，JSON 输出时整数不带小数点、NaN 与无穷输出为 null；
/// 这里统一处理这些规则，保证发给页面的数据与上游一致。
/// </summary>
internal static class Js
{
    public static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<char> Whitespace = new(
        "\u0009\u000A\u000B\u000C\u000D\u0020\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF");

    private static readonly Regex IsoDateOnly = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

    /// <summary>非有限值输出为 null（同 JSON.stringify），整数不带小数点。</summary>
    public static JsonNode? Num(double? value) => value is { } number && double.IsFinite(number) ? Normalize(number) : null;

    public static JsonNode? Num(double value) => Num((double?)value);

    public static JsonNode? Str(string? value) => value;

    public static JsonNode? Bool(bool? value) => value;

    /// <summary>把 double 变成 JSON 节点：能精确表示的整数写成整数，与 JSON.stringify 的输出一致。</summary>
    public static JsonNode Normalize(double number) =>
        Math.Truncate(number) == number && Math.Abs(number) < 9_007_199_254_740_992 ? JsonValue.Create((long)number) : JsonValue.Create(number);

    public static JsonObject Obj() => new();

    public static JsonArray Arr() => new();

    public static JsonObject ParseObject(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>读取 JSON 节点里的数字；不是数字或不是有限值时返回 null。</summary>
    public static double? Finite(JsonNode? node)
    {
        return Numeric(node) is { } number && double.IsFinite(number) ? number : null;
    }

    /// <summary>读取 JSON 节点里的数字（节点可能由 long / int / double 或解析得到的 JsonElement 支撑，这里统一取出）。</summary>
    private static double? Numeric(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out double number)) return number;
        if (value.TryGetValue(out long integer)) return integer;
        if (value.TryGetValue(out int small)) return small;
        if (value.TryGetValue(out decimal precise)) return (double)precise;
        if (value.TryGetValue(out float single)) return single;
        return null;
    }

    public static double? Finite(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Number } && element.Value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null;

    /// <summary>JS 的 Number(value)：null 与空串是 0，缺失与非数字文本是 NaN。</summary>
    public static double Number(JsonNode? node)
    {
        if (Numeric(node) is { } number) return number;
        return node switch
        {
            null => double.NaN,
            JsonValue value when value.TryGetValue(out bool flag) => flag ? 1 : 0,
            JsonValue value when value.TryGetValue(out string? text) => double.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out double parsed) ? parsed : text.Trim().Length == 0 ? 0 : double.NaN,
            _ => double.NaN,
        };
    }

    /// <summary>JS 把数字转成文本的形式（整数不带小数点；NaN 与无穷有专门写法）。</summary>
    public static string NumberText(double number) => double.IsNaN(number) ? "NaN"
        : double.IsPositiveInfinity(number) ? "Infinity"
        : double.IsNegativeInfinity(number) ? "-Infinity"
        : Num(number)?.ToJsonString() ?? "null";

    /// <summary>JS 的 String(value)：对象是 "[object Object]"，数组按逗号拼接（null 为空串）。</summary>
    public static string String(JsonNode? node) => node switch
    {
        null => "undefined",
        JsonValue value when value.TryGetValue(out string? text) => text,
        JsonValue value when value.TryGetValue(out bool flag) => flag ? "true" : "false",
        JsonValue value when Numeric(value) is { } number => NumberText(number),
        JsonArray array => ArrayText(array),
        _ => "[object Object]",
    };

    private static string ArrayText(JsonArray array) => string.Join(",", array.Select(item => item switch
    {
        null => "",
        JsonArray nested => ArrayText(nested),
        JsonObject => "[object Object]",
        _ => String(item),
    }));

    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue value when value.TryGetValue(out bool flag) => flag,
        JsonValue value when value.TryGetValue(out string? text) => text.Length > 0,
        JsonValue value when value.TryGetValue(out double number) => number != 0 && !double.IsNaN(number),
        JsonObject => true,
        JsonArray => true,
        _ => true,
    };

    public static JsonArray Array(JsonNode? node) => node as JsonArray ?? new JsonArray();

    public static JsonElement? Element(JsonNode? node) => node is null ? null : JsonSerializer.SerializeToElement(node, Json);

    /// <summary>JS 的 Math.round：对 x + 0.5 向下取整。</summary>
    public static double Round(double value) => double.IsNaN(value) ? value : Math.Floor(value + 0.5);

    /// <summary>JS 的 Number(x.toFixed(1))。</summary>
    public static double ToFixed1(double value) =>
        double.Parse(value.ToString("F1", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    public static double ToFixed(double value, int digits) =>
        double.Parse(value.ToString("F" + digits, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>JS 的 new Date(ms).toISOString()；不是有限值时为 null。</summary>
    public static string? Iso(double? milliseconds)
    {
        if (milliseconds is not { } value || !double.IsFinite(value)) return null;
        long whole = (long)Math.Truncate(value);
        if (whole is < -62135596800000 or > 253402300799999) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(whole).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>JS 的 Date.parse()；解析不了时为 null。纯日期按 UTC，不带时区的时间按本地时间，与 JS 一致。</summary>
    public static double? DateParse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        string trimmed = text.Trim();
        if (IsoDateOnly.IsMatch(trimmed))
        {
            return DateTime.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? new DateTimeOffset(date, TimeSpan.Zero).ToUnixTimeMilliseconds()
                : null;
        }
        if (!DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)) return null;
        return parsed.ToUnixTimeMilliseconds();
    }

    /// <summary>JS 的 String.prototype.trim()（空白字符集合与 ECMAScript 一致）。</summary>
    public static string Trim(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        int start = 0, end = value.Length;
        while (start < end && IsJsWhitespace(value[start])) start++;
        while (end > start && IsJsWhitespace(value[end - 1])) end--;
        return value[start..end];
    }

    /// <summary>JS 的 trimStart()。</summary>
    public static string TrimStart(string value)
    {
        int start = 0;
        while (start < value.Length && IsJsWhitespace(value[start])) start++;
        return value[start..];
    }

    public static string ReplaceWhitespaceRuns(string value, string replacement) =>
        Regex.Replace(value, @"\s+", replacement);

    private static bool IsJsWhitespace(char character) => Whitespace.Contains(character);

    /// <summary>把 JSON 文本解析成对象；不是对象或解析失败时返回 null。</summary>
    public static JsonObject? ParseObjectOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>按 UTF-16 码元截取前 length 个字符，与 JS 的 slice 一致（可能截在代理对中间）。</summary>
    public static string Slice(string value, int start, int length) =>
        start >= value.Length ? "" : value.Substring(start, Math.Min(length, value.Length - start));
}
