using Xunit;
using Proto = Core.Common.Protobuf.Protobuf;

namespace Core.Common.Tests;

public class ProtobufTests
{
    [Fact]
    public void EncodeVarint_SmallValues()
    {
        Assert.Equal(new byte[] { 0x00 }, Proto.EncodeVarint(0));
        Assert.Equal(new byte[] { 0x01 }, Proto.EncodeVarint(1));
        Assert.Equal(new byte[] { 0x7F }, Proto.EncodeVarint(127));
        // 128 → 0x80 0x01（两字节，低位在前）
        Assert.Equal(new byte[] { 0x80, 0x01 }, Proto.EncodeVarint(128));
        Assert.Equal(new byte[] { 0xAC, 0x02 }, Proto.EncodeVarint(300));
    }

    [Fact]
    public void EncodeStringField_Field1Wire2()
    {
        // F1 "hi" → tag 0x0A, len 2, 'h' 'i'
        var bytes = Proto.EncodeStringField(1, "hi");
        Assert.Equal(new byte[] { 0x0A, 0x02, (byte)'h', (byte)'i' }, bytes);
    }

    [Fact]
    public void CreateOauthInfo_PersonalEmail_ForcesGcpFlagOff()
    {
        // 个人 gmail 账号即使 isGcpTos=true 也必须被纠正为 false（无 F6 字段）
        var bytes = Proto.CreateOauthInfo("at", "rt", 1700000000, isGcpTos: true, idToken: null, email: "a@gmail.com");
        Assert.Null(Proto.FindVarintField(bytes, 6)); // F6 不存在
        Assert.Equal("at", System.Text.Encoding.UTF8.GetString(Proto.FindField(bytes, 1)!));
        Assert.Equal("Bearer", System.Text.Encoding.UTF8.GetString(Proto.FindField(bytes, 2)!));
        Assert.Equal("rt", System.Text.Encoding.UTF8.GetString(Proto.FindField(bytes, 3)!));
    }

    [Fact]
    public void CreateOauthInfo_FlagOn_EmitsF6()
    {
        var withFlag = Proto.CreateOauthInfo("at", "rt", 1700000000, isGcpTos: true, idToken: null, email: null);
        Assert.Equal(1UL, Proto.FindVarintField(withFlag, 6));
    }

    [Fact]
    public void CreateOauthInfo_ExpiryTimestamp_Nested()
    {
        const long expiry = 1700000000;
        var bytes = Proto.CreateOauthInfo("at", "rt", expiry, isGcpTos: false, idToken: null, email: "x@qq.com");
        var ts = Proto.FindField(bytes, 4);
        Assert.NotNull(ts);
        Assert.Equal((ulong)expiry, Proto.FindVarintField(ts!, 1));
    }

    [Fact]
    public void UnifiedTopicEntry_RoundTrip_Remove()
    {
        var payload1 = Proto.CreateOauthInfo("a", "b", 1, false, null, null);
        var payload2 = System.Text.Encoding.UTF8.GetBytes("other");

        var entry1 = Proto.CreateUnifiedTopicEntry("oauthTokenInfoSentinelKey", payload1);
        var entry2 = Proto.CreateUnifiedTopicEntry("otherKey", payload2);

        var combined = entry1.Concat(entry2).ToArray();
        var removed = Proto.RemoveUnifiedTopicEntry(combined, "oauthTokenInfoSentinelKey");

        // 只剩 otherKey 条目
        Assert.True(removed.Length < combined.Length);
        var kept = Proto.FindAllFields(removed, 1);
        Assert.Single(kept);
    }

    [Fact]
    public void FindAllFields_MultipleEntries()
    {
        var e1 = Proto.EncodeStringField(1, "first");
        var e2 = Proto.EncodeStringField(1, "second");
        var all = Proto.FindAllFields(e1.Concat(e2).ToArray(), 1);
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public void CreateMinimalUserStatusPayload_HasEmailInF3F7()
    {
        var bytes = Proto.CreateMinimalUserStatusPayload("u@test.com");
        Assert.Equal("u@test.com", System.Text.Encoding.UTF8.GetString(Proto.FindField(bytes, 3)!));
        Assert.Equal("u@test.com", System.Text.Encoding.UTF8.GetString(Proto.FindField(bytes, 7)!));
    }

    [Fact]
    public void ReadVarint_OverlongVarint_ThrowsFormatException()
    {
        var bad = Enumerable.Repeat((byte)0x80, 12).ToArray();
        Assert.Throws<FormatException>(() => Proto.ReadVarint(bad, 0));
    }

    [Fact]
    public void SkipField_TruncatedLengthDelimited_ThrowsFormatException()
    {
        // len=100 但实际只有 2 字节
        var truncated = new byte[] { 100, 0x01, 0x02 };
        Assert.Throws<FormatException>(() => Proto.SkipField(truncated, 0, 2));
    }
}
