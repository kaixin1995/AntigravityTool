using System.Text;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Tests;

/// <summary>手工拼 protobuf 消息，用来在测试里造会话库。</summary>
internal static class Proto
{
    public static byte[] Varint(ulong value)
    {
        var buffer = new List<byte>();
        while (value >= 0x80)
        {
            buffer.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        buffer.Add((byte)value);
        return buffer.ToArray();
    }

    public static byte[] Integer(int field, ulong value) => Concat(Varint((ulong)(field << 3)), Varint(value));

    public static byte[] Bytes(int field, byte[] payload) => Concat(Varint((ulong)(field << 3) | 2), Varint((ulong)payload.Length), payload);

    public static byte[] Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    /// <summary>Timestamp：秒 + 纳秒。</summary>
    public static byte[] Timestamp(int field, double milliseconds) => Bytes(field, Concat(Integer(1, (ulong)Math.Floor(milliseconds / 1000)), Integer(2, (ulong)Math.Round(milliseconds % 1000 * 1_000_000))));

    public static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(part => part.Length)];
        int offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }
}

/// <summary>在临时目录里造出一个 Antigravity 数据目录：一个带会话库的会话、一个只有对话记录的会话。</summary>
internal static class ConversationFixture
{
    public const string MainConversation = "conv-1";
    public const string SecondConversation = "conv-2";
    public static readonly DateTimeOffset Base = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    private static string At(double seconds) => Base.AddSeconds(seconds).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static byte[] StepMetadata(double offsetSeconds, double durationMs)
    {
        double start = Base.ToUnixTimeMilliseconds() + offsetSeconds * 1000;
        return Proto.Concat(
            Proto.Timestamp(1, start), Proto.Timestamp(6, start + 300), Proto.Timestamp(7, start + durationMs), Proto.Timestamp(8, start + durationMs), Proto.Timestamp(32, start + 10));
    }

    public static byte[] Generation(string model, string requestId, int input, int cache, int output, int[] stepIndices, double ttftMs, double streamingMs,
        string error = "", int retries = 0, string[]? retryErrors = null, byte[]? context = null, ulong? modelEnum = null, ulong? executionModelEnum = null)
    {
        var usage = Proto.Concat(Proto.Integer(2, (ulong)input), Proto.Integer(5, (ulong)cache), Proto.Integer(3, (ulong)output), Proto.Integer(9, 12), Proto.Integer(10, (ulong)output));
        var chat = new List<byte[]>();
        if (modelEnum is ulong enumValue) chat.Add(Proto.Integer(3, enumValue));
        chat.Add(Proto.Bytes(4, usage));
        if (context is not null) chat.Add(Proto.Bytes(9, Proto.Bytes(10, context)));
        chat.Add(Proto.Timestamp(11, ttftMs));
        chat.Add(Proto.Timestamp(12, streamingMs));
        chat.Add(Proto.Text(21, model));
        chat.Add(Proto.Integer(14, (ulong)retries));
        foreach (string retryError in retryErrors ?? []) chat.Add(Proto.Bytes(17, Proto.Text(3, retryError)));
        chat.Add(Proto.Bytes(20, Proto.Concat(Proto.Text(1, "request_id"), Proto.Text(2, requestId))));

        var generation = new List<byte[]> { Proto.Bytes(1, Proto.Concat(chat.ToArray())) };
        foreach (int index in stepIndices) generation.Add(Proto.Integer(2, (ulong)index));
        if (executionModelEnum is ulong execution) generation.Add(Proto.Bytes(3, Proto.Bytes(60, Proto.Integer(1, execution))));
        generation.Add(Proto.Text(4, "execution-1"));
        if (error.Length > 0) generation.Add(Proto.Text(5, error));
        return Proto.Concat(generation.ToArray());
    }

    public static byte[] Context(long used, long max) => Proto.Concat(
        Proto.Integer(1, (ulong)used),
        Proto.Bytes(3, Proto.Concat(
            Proto.Bytes(1, Proto.Concat(Proto.Text(1, "System Prompt"), Proto.Integer(4, 200_000), Proto.Bytes(5, Proto.Concat(Proto.Text(1, "skills"), Proto.Integer(3, 50_000))))),
            Proto.Bytes(1, Proto.Concat(Proto.Text(1, "Chat Messages"), Proto.Integer(4, 110_000))))),
        Proto.Integer(4, (ulong)max));

    public static string Create(string appDataDirectory)
    {
        string logs = Path.Combine(appDataDirectory, "brain", MainConversation, ".system_generated", "logs");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(Path.Combine(appDataDirectory, "brain", SecondConversation, ".system_generated", "logs"));
        Directory.CreateDirectory(Path.Combine(appDataDirectory, "conversations"));

        string[] transcript =
        [
            $$"""{"type":"USER_INPUT","step_index":1,"created_at":"{{At(0)}}","content":"<USER_REQUEST>帮我写个函数 foo</USER_REQUEST>"}""",
            "{\"type\":\"PLANNER_RESPONSE\",\"step_index\":2,\"created_at\":\"" + At(1) + "\",\"content\":\"好的，我先看一下文件\",\"input_tokens\":1000,\"cache_read_tokens\":2000,\"output_tokens\":50,\"tool_calls\":[{\"name\":\"read_file\",\"args\":{\"Path\":\"\\\"D:\\\\\\\\proj\\\\\\\\a.js\\\"\"}}]}",
            $$"""{"type":"GENERIC","step_index":3,"created_at":"{{At(2)}}","content":"Created At: {{At(1.5)}}\nCompleted At: {{At(2)}}\nfile content here"}""",
            "{\"type\":\"PLANNER_RESPONSE\",\"step_index\":4,\"created_at\":\"" + At(3) + "\",\"content\":\"这是结果：function foo(){}\",\"input_tokens\":1100,\"cache_read_tokens\":2100,\"output_tokens\":120,\"tool_calls\":[]}",
            $$"""{"type":"USER_INPUT","step_index":5,"created_at":"{{At(300)}}","content":"<USER_REQUEST>再改一下</USER_REQUEST>"}""",
            $$"""{"type":"ERROR_MESSAGE","step_index":6,"created_at":"{{At(301)}}","content":"Error: upstream returned 503"}""",
            """not json at all""",
            "{\"type\":\"PLANNER_RESPONSE\",\"step_index\":7,\"created_at\":\"" + At(302) + "\",\"content\":\"改好了：function foo(){return 1}\",\"input_tokens\":1200,\"cache_read_tokens\":2200,\"output_tokens\":80,\"tool_calls\":[]}",
        ];
        File.WriteAllLines(Path.Combine(logs, "transcript.jsonl"), transcript);
        File.WriteAllText(Path.Combine(appDataDirectory, "brain", MainConversation, "task.md"), "# Tasks\n\n- [x] 写函数\n- [ ] 补测试\n  - [ ] 单元测试\n");

        File.WriteAllLines(Path.Combine(appDataDirectory, "brain", SecondConversation, ".system_generated", "logs", "transcript.jsonl"),
            [$$"""{"type":"USER_INPUT","step_index":1,"created_at":"{{At(400)}}","content":"<USER_REQUEST>另一个会话里的函数</USER_REQUEST>"}"""]);

        string database = Path.Combine(appDataDirectory, "conversations", MainConversation + ".db");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB); CREATE TABLE steps (idx INTEGER PRIMARY KEY, step_type INTEGER, status INTEGER, metadata BLOB, step_payload BLOB);";
        command.ExecuteNonQuery();

        (int Index, byte[] Data)[] generations =
        [
            (0, Generation("Gemini 4 Hydrogen Medium", "req-1", 1000, 2000, 50, [2], 800, 2000)),
            (1, Generation("Gemini 4 Hydrogen Medium", "req-2", 1100, 2100, 120, [4], 700, 1500, context: Context(3300, 1_000_000), modelEnum: 7, executionModelEnum: 7)),
            (2, Generation("Gemini 4 Hydrogen Medium", "", 1200, 2200, 80, [6, 7], 0, 0, error: "upstream returned 503", retries: 2, retryErrors: ["context deadline exceeded", "upstream returned 503"], context: Context(3400, 1_000_000), modelEnum: 7, executionModelEnum: 7)),
        ];
        foreach (var (index, data) in generations)
        {
            command.CommandText = "INSERT INTO gen_metadata (idx, data) VALUES (@idx, @data)";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@idx", index);
            command.Parameters.AddWithValue("@data", data);
            command.ExecuteNonQuery();
        }
        double[] offsets = [0, 1, 2, 3, 300, 301, 302];
        for (int index = 1; index <= 7; index++)
        {
            command.CommandText = "INSERT INTO steps (idx, step_type, status, metadata) VALUES (@idx, 1, 3, @metadata)";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@idx", index);
            command.Parameters.AddWithValue("@metadata", StepMetadata(offsets[index - 1], 400));
            command.ExecuteNonQuery();
        }
        return database;
    }
}
