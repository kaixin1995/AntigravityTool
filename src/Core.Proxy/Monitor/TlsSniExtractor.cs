using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Core.Proxy.Monitor;

/// <summary>
/// 零拷贝协议嗅探辅助：
/// 1. 从客户端首包 TLS ClientHello 中提取真实目标域名（SNI），不消费、不篡改原始字节流；
/// 2. 从 RFC 1035 DNS 响应报文中提取查询域名与 A / AAAA 记录 IP 映射，用于将纯 IP 连接还原为可读域名。
/// </summary>
public static class TlsSniExtractor
{
    /// <summary>尝试从 TCP 首包字节序列中解析 TLS ClientHello 的 Server Name (SNI)。</summary>
    public static string? TryExtractSni(ReadOnlySpan<byte> buffer)
    {
        // TLS Record Header: ContentType(1)=0x16 (Handshake), Version(2)=0x03xx, Length(2)
        if (buffer.Length < 43 || buffer[0] != 0x16 || buffer[1] != 0x03)
            return null;

        int recordLen = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(3, 2));
        int pos = 5;
        int recordEnd = Math.Min(buffer.Length, 5 + recordLen);

        // Handshake Header: HandshakeType(1)=0x01 (ClientHello), Length(3)
        if (pos + 4 > recordEnd || buffer[pos] != 0x01)
            return null;

        int hsLen = (buffer[pos + 1] << 16) | (buffer[pos + 2] << 8) | buffer[pos + 3];
        pos += 4;
        int hsEnd = Math.Min(recordEnd, pos + hsLen);

        // ClientVersion(2) + Random(32)
        if (pos + 34 > hsEnd) return null;
        pos += 34;

        // Session ID
        if (pos + 1 > hsEnd) return null;
        int sessionIdLen = buffer[pos];
        pos += 1 + sessionIdLen;

        // Cipher Suites
        if (pos + 2 > hsEnd) return null;
        int cipherSuitesLen = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(pos, 2));
        pos += 2 + cipherSuitesLen;

        // Compression Methods
        if (pos + 1 > hsEnd) return null;
        int compMethodsLen = buffer[pos];
        pos += 1 + compMethodsLen;

        // Extensions Length
        if (pos + 2 > hsEnd) return null;
        int extensionsLen = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(pos, 2));
        pos += 2;
        int extEnd = Math.Min(hsEnd, pos + extensionsLen);

        while (pos + 4 <= extEnd)
        {
            ushort extType = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(pos, 2));
            ushort extLen = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(pos + 2, 2));
            pos += 4;
            if (pos + extLen > extEnd) return null;

            // Extension: server_name (0x0000)
            if (extType == 0x0000 && extLen >= 5)
            {
                var extData = buffer.Slice(pos, extLen);
                int listLen = BinaryPrimitives.ReadUInt16BigEndian(extData.Slice(0, 2));
                int listPos = 2;
                int listEnd = Math.Min(extData.Length, 2 + listLen);
                while (listPos + 3 <= listEnd)
                {
                    byte nameType = extData[listPos];
                    int nameLen = BinaryPrimitives.ReadUInt16BigEndian(extData.Slice(listPos + 1, 2));
                    listPos += 3;
                    if (nameLen <= 0 || listPos + nameLen > listEnd) break;
                    if (nameType == 0x00) // host_name
                    {
                        var nameSpan = extData.Slice(listPos, nameLen);
                        if (IsSafeHostnameAscii(nameSpan))
                            return Encoding.ASCII.GetString(nameSpan).ToLowerInvariant();
                        return null;
                    }
                    listPos += nameLen;
                }
                return null;
            }

            pos += extLen;
        }

        return null;
    }

    /// <summary>从 RFC 1035 DNS 响应报文中提取查询域名及所有 A/AAAA 记录对应的 IP 字符串列表。</summary>
    public static (string? Domain, List<string> IpAddresses) ExtractDnsAnswers(ReadOnlySpan<byte> packet)
    {
        var ips = new List<string>();
        if (packet.Length < 12) return (null, ips);

        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2));
        ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6, 2));
        if (qdCount == 0) return (null, ips);

        int offset = 12;
        string? queryDomain = ReadDnsName(packet, ref offset, depth: 0);
        if (string.IsNullOrWhiteSpace(queryDomain) || offset + 4 > packet.Length)
            return (null, ips);

        // 跳过第 1 个 Question 的 QTYPE(2) + QCLASS(2)
        offset += 4;

        // 跳过可能存在的额外 Question
        for (int q = 1; q < qdCount; q++)
        {
            if (SkipDnsName(packet, ref offset) == false || offset + 4 > packet.Length)
                return (queryDomain.ToLowerInvariant(), ips);
            offset += 4;
        }

        // 解析 Answer RRs
        for (int a = 0; a < anCount && offset < packet.Length; a++)
        {
            if (!SkipDnsName(packet, ref offset) || offset + 10 > packet.Length)
                break;

            ushort rtype = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            ushort rdLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 8, 2));
            offset += 10;
            if (offset + rdLength > packet.Length)
                break;

            if (rtype == 1 && rdLength == 4) // A (IPv4)
            {
                ips.Add(new IPAddress(packet.Slice(offset, 4)).ToString());
            }
            else if (rtype == 28 && rdLength == 16) // AAAA (IPv6)
            {
                ips.Add(new IPAddress(packet.Slice(offset, 16)).ToString());
            }

            offset += rdLength;
        }

        return (queryDomain.TrimEnd('.').ToLowerInvariant(), ips);
    }

    private static bool IsSafeHostnameAscii(ReadOnlySpan<byte> span)
    {
        if (span.Length is 0 or > 253) return false;
        foreach (byte b in span)
        {
            bool valid = (b >= (byte)'a' && b <= (byte)'z')
                         || (b >= (byte)'A' && b <= (byte)'Z')
                         || (b >= (byte)'0' && b <= (byte)'9')
                         || b == (byte)'-' || b == (byte)'.' || b == (byte)'_';
            if (!valid) return false;
        }
        return true;
    }

    private static string? ReadDnsName(ReadOnlySpan<byte> packet, ref int offset, int depth)
    {
        if (depth > 8 || offset >= packet.Length) return null;
        var sb = new StringBuilder(64);
        int pos = offset;
        bool jumped = false;
        int jumpCount = 0;

        while (pos < packet.Length)
        {
            byte len = packet[pos];
            if (len == 0)
            {
                if (!jumped) offset = pos + 1;
                break;
            }

            // 压缩指针 11xxxxxx
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= packet.Length || ++jumpCount > 8) return null;
                int ptr = ((len & 0x3F) << 8) | packet[pos + 1];
                if (!jumped) offset = pos + 2;
                jumped = true;
                pos = ptr;
                continue;
            }

            if ((len & 0xC0) != 0) return null;
            pos++;
            if (pos + len > packet.Length) return null;

            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(packet.Slice(pos, len)));
            pos += len;
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static bool SkipDnsName(ReadOnlySpan<byte> packet, ref int offset)
    {
        while (offset < packet.Length)
        {
            byte len = packet[offset];
            if (len == 0)
            {
                offset++;
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= packet.Length) return false;
                offset += 2;
                return true;
            }
            if ((len & 0xC0) != 0) return false;
            offset += 1 + len;
        }
        return false;
    }
}
