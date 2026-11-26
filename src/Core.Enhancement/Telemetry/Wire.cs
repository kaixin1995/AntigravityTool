using System.Text;

namespace Core.Enhancement.Telemetry;

/// <summary>protobuf 字段的一个取值：varint（整数），或长度前缀 / 定长的字节串。</summary>
internal readonly record struct WireValue(long? Number, byte[]? Bytes)
{
    public bool IsNumber => Number.HasValue;
}

/// <summary>
/// 会话库用的 protobuf 线格式读取（移植上游 protobuf.mjs）：按字段号归组，未知字段跳过。
/// 只读取 Antigravity 自己写在本地的数据，不涉及任何网络。
/// </summary>
internal static class Wire
{
    /// <summary>解析一条消息；字段号 → 按出现顺序排列的取值列表。</summary>
    public static Dictionary<int, List<WireValue>> Fields(byte[]? bytes)
    {
        var data = bytes ?? Array.Empty<byte>();
        var result = new Dictionary<int, List<WireValue>>();
        int offset = 0;
        while (offset < data.Length)
        {
            ulong key = ReadVarint(data, ref offset);
            int number = (int)(uint)(key >> 3);
            int wireType = (int)(key & 7);
            if (number == 0) throw new FormatException("Invalid protobuf field");

            WireValue value;
            if (wireType == 0)
            {
                value = new WireValue(unchecked((long)ReadVarint(data, ref offset)), null);
            }
            else if (wireType is 1 or 2 or 5)
            {
                long length = wireType == 2 ? (long)ReadVarint(data, ref offset) : wireType == 1 ? 8 : 4;
                if (length < 0 || length > data.Length - offset) throw new FormatException("Truncated protobuf");
                value = new WireValue(null, data.AsSpan(offset, (int)length).ToArray());
                offset += (int)length;
            }
            else
            {
                throw new FormatException("Unsupported protobuf wire type");
            }

            if (!result.TryGetValue(number, out var list)) result[number] = list = new List<WireValue>();
            list.Add(value);
        }
        return result;
    }

    /// <summary>第一个取值；没有时为 null。</summary>
    public static WireValue? First(Dictionary<int, List<WireValue>> fields, int number) =>
        fields.TryGetValue(number, out var list) && list.Count > 0 ? list[0] : null;

    /// <summary>按数字读取第一个取值；缺失或不是数字时返回 fallback（对应上游 first(map, n, fallback) 的数值用法）。</summary>
    public static double FirstNumber(Dictionary<int, List<WireValue>> fields, int number, double fallback = 0) =>
        First(fields, number) is { IsNumber: true } value ? value.Number!.Value : fallback;

    /// <summary>把第一个取值当作子消息解析；缺失时得到空消息。</summary>
    public static Dictionary<int, List<WireValue>> Nested(Dictionary<int, List<WireValue>> fields, int number) =>
        Fields(First(fields, number)?.Bytes);

    /// <summary>把第一个取值当作 UTF-8 文本；缺失时为空串。</summary>
    public static string String(Dictionary<int, List<WireValue>> fields, int number) =>
        Encoding.UTF8.GetString(First(fields, number)?.Bytes ?? Array.Empty<byte>());

    /// <summary>该字段下所有字节串取值（整数取值跳过）。</summary>
    public static IEnumerable<byte[]> ByteLists(Dictionary<int, List<WireValue>> fields, int number) =>
        fields.TryGetValue(number, out var list) ? list.Where(value => !value.IsNumber).Select(value => value.Bytes ?? Array.Empty<byte>()) : Enumerable.Empty<byte[]>();

    /// <summary>Timestamp 消息 → 毫秒（秒 × 1000 + 纳秒 ÷ 1e6）；字段缺失时为 null，存在但内容为空时是 0。</summary>
    public static double? Milliseconds(byte[]? bytes)
    {
        if (bytes is null) return null;
        var map = Fields(bytes);
        return FirstNumber(map, 1) * 1000 + FirstNumber(map, 2) / 1e6;
    }

    private static ulong ReadVarint(byte[] data, ref int offset)
    {
        ulong value = 0;
        for (int shift = 0; shift < 70 && offset < data.Length; shift += 7)
        {
            byte current = data[offset++];
            value |= (ulong)(current & 0x7F) << (shift & 63);
            if ((current & 0x80) == 0) return value;
        }
        throw new FormatException("Invalid protobuf varint");
    }
}
