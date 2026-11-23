namespace Core.Common.Protobuf;

/// <summary>
/// 手写 Protobuf 编解码（照搬 AM `utils/protobuf.rs` 的字节格式）。
/// 用于 Antigravity IDE state.vscdb 的 OAuthInfo / unified-state 条目。
/// </summary>
public static class Protobuf
{
    // ---------- varint ----------

    public static byte[] EncodeVarint(ulong value)
    {
        var buf = new List<byte>(10);
        while (value >= 0x80)
        {
            buf.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        buf.Add((byte)value);
        return buf.ToArray();
    }

    public static (ulong Value, int NextOffset) ReadVarint(byte[] data, int offset)
    {
        ulong result = 0;
        int shift = 0, pos = offset;
        while (true)
        {
            if (pos >= data.Length) throw new FormatException("incomplete_data");
            if (shift >= 64) throw new FormatException("varint_overflow");
            byte b = data[pos];
            result |= (ulong)(b & 0x7F) << shift;
            pos++;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        return (result, pos);
    }

    // ---------- field helpers ----------

    public static byte[] EncodeLenDelimField(uint fieldNumber, byte[] data)
    {
        ulong tag = ((ulong)fieldNumber << 3) | 2;
        return EncodeVarint(tag).Concat(EncodeVarint((ulong)data.Length)).Concat(data).ToArray();
    }

    public static byte[] EncodeStringField(uint fieldNumber, string value)
        => EncodeLenDelimField(fieldNumber, System.Text.Encoding.UTF8.GetBytes(value));

    public static byte[] EncodeVarintField(uint fieldNumber, ulong value)
    {
        ulong tag = ((ulong)fieldNumber << 3) | 0;
        return EncodeVarint(tag).Concat(EncodeVarint(value)).ToArray();
    }

    public static int SkipField(byte[] data, int offset, byte wireType)
    {
        switch (wireType)
        {
            case 0: return ReadVarint(data, offset).NextOffset;
            case 1:
                if (offset + 8 > data.Length) throw new FormatException("incomplete_data");
                return offset + 8;
            case 2:
                var (length, contentOffset) = ReadVarint(data, offset);
                if (length > (ulong)(data.Length - contentOffset))
                    throw new FormatException("incomplete_data");
                return contentOffset + (int)length;
            case 5:
                if (offset + 4 > data.Length) throw new FormatException("incomplete_data");
                return offset + 4;
            default: throw new FormatException($"unknown_wire_type: {wireType}");
        }
    }

    /// <summary>查找第一个指定字段的 length-delimited 内容。</summary>
    public static byte[]? FindField(byte[] data, uint targetField)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            var (tag, afterTag) = ReadVarint(data, offset);
            byte wireType = (byte)(tag & 7);
            uint fieldNum = (uint)(tag >> 3);

            if (fieldNum == targetField && wireType == 2)
            {
                var (length, contentOffset) = ReadVarint(data, afterTag);
                int len = (int)length;
                if (contentOffset + len > data.Length) return null;
                var result = new byte[len];
                Array.Copy(data, contentOffset, result, 0, len);
                return result;
            }
            offset = SkipField(data, afterTag, wireType);
        }
        return null;
    }

    public static List<byte[]> FindAllFields(byte[] data, uint targetField)
    {
        var results = new List<byte[]>();
        int offset = 0;
        while (offset < data.Length)
        {
            var (tag, afterTag) = ReadVarint(data, offset);
            byte wireType = (byte)(tag & 7);
            uint fieldNum = (uint)(tag >> 3);

            if (fieldNum == targetField && wireType == 2)
            {
                var (length, contentOffset) = ReadVarint(data, afterTag);
                int end = contentOffset + (int)length;
                if (end > data.Length) break;
                var chunk = new byte[end - contentOffset];
                Array.Copy(data, contentOffset, chunk, 0, chunk.Length);
                results.Add(chunk);
                offset = end;
            }
            else
            {
                offset = SkipField(data, afterTag, wireType);
            }
        }
        return results;
    }

    public static ulong? FindVarintField(byte[] data, uint targetField)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            var (tag, afterTag) = ReadVarint(data, offset);
            byte wireType = (byte)(tag & 7);
            uint fieldNum = (uint)(tag >> 3);
            if (fieldNum == targetField && wireType == 0)
                return ReadVarint(data, afterTag).Value;
            offset = SkipField(data, afterTag, wireType);
        }
        return null;
    }

    // ---------- Antigravity 专用消息 ----------

    /// <summary>智能纠正 is_gcp_tos：个人邮箱后缀强制关闭 GCP 标志。</summary>
    public static bool NormalizeIsGcpTos(bool isGcpTos, string? email)
    {
        if (!isGcpTos || string.IsNullOrEmpty(email)) return isGcpTos;
        var lower = email.ToLowerInvariant();
        bool personal = lower.EndsWith("@gmail.com") || lower.EndsWith("@outlook.com")
            || lower.EndsWith("@hotmail.com") || lower.EndsWith("@qq.com")
            || lower.EndsWith("@163.com");
        return !personal;
    }

    /// <summary>
    /// 创建 OAuthTokenInfo 消息（AM `create_oauth_info`）：
    /// F1 access_token, F2 "Bearer", F3 refresh_token,
    /// F4 expiry(Timestamp{F1 seconds, F2 nanos}), F5 id_token, F6 is_gcp_tos(varint 1)。
    /// 个人邮箱账号自动纠正 is_gcp_tos=false（兼容性核心逻辑）。
    /// </summary>
    public static byte[] CreateOauthInfo(
        string accessToken, string refreshToken, long expirySeconds,
        bool isGcpTos, string? idToken, string? email)
    {
        isGcpTos = NormalizeIsGcpTos(isGcpTos, email);

        var msg = new List<byte>();
        msg.AddRange(EncodeStringField(1, accessToken));
        msg.AddRange(EncodeStringField(2, "Bearer"));
        msg.AddRange(EncodeStringField(3, refreshToken));

        // Timestamp: F1 seconds(varint), F2 nanos(varint=0)
        var ts = EncodeVarintField(1, (ulong)expirySeconds)
            .Concat(EncodeVarintField(2, 0)).ToArray();
        msg.AddRange(EncodeLenDelimField(4, ts));

        if (!string.IsNullOrEmpty(idToken))
            msg.AddRange(EncodeStringField(5, idToken));
        if (isGcpTos)
            msg.AddRange(EncodeVarintField(6, 1));

        return msg.ToArray();
    }

    /// <summary>创建 unified-state Topic.data entry（F1 key + F2 Row{F1 base64(payload)}）。</summary>
    public static byte[] CreateUnifiedTopicEntry(string sentinelKey, byte[] payload)
    {
        string b64 = Convert.ToBase64String(payload);
        var row = EncodeStringField(1, b64);
        var entry = EncodeStringField(1, sentinelKey).Concat(EncodeLenDelimField(2, row)).ToArray();
        return EncodeLenDelimField(1, entry);
    }

    /// <summary>创建 unified-state 完整条目（旧接口：返回 base64(topic)）。</summary>
    public static string CreateUnifiedStateEntry(string sentinelKey, byte[] payload)
        => Convert.ToBase64String(CreateUnifiedTopicEntry(sentinelKey, payload));

    /// <summary>从 Topic.data 中移除指定 sentinel key 的 map entry，保留其他条目。</summary>
    public static byte[] RemoveUnifiedTopicEntry(byte[] data, string targetKey)
    {
        var result = new List<byte>();
        int offset = 0;
        while (offset < data.Length)
        {
            int start = offset;
            var (tag, afterTag) = ReadVarint(data, offset);
            byte wireType = (byte)(tag & 7);
            uint fieldNum = (uint)(tag >> 3);
            int next = SkipField(data, afterTag, wireType);

            bool shouldRemove = false;
            if (fieldNum == 1 && wireType == 2)
            {
                var (length, contentOffset) = ReadVarint(data, afterTag);
                int len = (int)length;
                if (contentOffset + len > data.Length) throw new FormatException("Topic.data entry 数据不完整");
                var entry = new byte[len];
                Array.Copy(data, contentOffset, entry, 0, len);
                shouldRemove = UnifiedTopicEntryKey(entry) == targetKey;
            }

            if (!shouldRemove)
                for (int i = start; i < next; i++) result.Add(data[i]);
            offset = next;
        }
        return result.ToArray();
    }

    private static string? UnifiedTopicEntryKey(byte[] data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            var (tag, afterTag) = ReadVarint(data, offset);
            byte wireType = (byte)(tag & 7);
            uint fieldNum = (uint)(tag >> 3);
            if (fieldNum == 1 && wireType == 2)
            {
                var (length, contentOffset) = ReadVarint(data, afterTag);
                int len = (int)length;
                if (contentOffset + len > data.Length) return null;
                return System.Text.Encoding.UTF8.GetString(data, contentOffset, len);
            }
            offset = SkipField(data, afterTag, wireType);
        }
        return null;
    }

    /// <summary>unified-state stringValue payload（对齐上游 fs 消息 F3）。</summary>
    public static byte[] CreateStringValuePayload(string value) => EncodeStringField(3, value);

    /// <summary>最小可用 UserStatus payload（F3 email + F7 email）。</summary>
    public static byte[] CreateMinimalUserStatusPayload(string email)
        => EncodeStringField(3, email).Concat(EncodeStringField(7, email)).ToArray();
}
