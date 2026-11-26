using Microsoft.Data.Sqlite;

namespace Core.Enhancement.Telemetry;

internal sealed class GenerationChild(string label, double tokens)
{
    public string Label { get; } = label;
    public double Tokens { get; } = tokens;
}

internal sealed class GenerationCategory
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public double Tokens { get; set; }
    public string Tone { get; set; } = "active";
    public List<GenerationChild>? Children { get; set; }
}

internal sealed class GenerationContext
{
    public double UsedTokens { get; set; }
    public double? MaxTokens { get; set; }
    public List<GenerationCategory> Categories { get; set; } = new();
}

/// <summary>一次模型请求的元数据（来自 gen_metadata 表的一行）。</summary>
internal sealed class Generation
{
    public double Index { get; set; }
    public string ExecutionId { get; set; } = "";
    public string Error { get; set; } = "";
    public string ModelName { get; set; } = "";
    public long? ModelEnum { get; set; }
    public long? ExecutionModelEnum { get; set; }
    public string Role { get; set; } = "";
    public double? ProviderInputTokens { get; set; }
    public double InputTokens { get; set; }
    public double CacheReadTokens { get; set; }
    public double OutputTokens { get; set; }
    public double ThinkingTokens { get; set; }
    public double ResponseTokens { get; set; }
    public string RequestId { get; set; } = "";
    public double Retries { get; set; }
    public List<string> RetryErrors { get; set; } = new();
    public double? TtftMs { get; set; }
    public double? StreamingMs { get; set; }
    public double[] StepIndices { get; set; } = Array.Empty<double>();
    public GenerationContext? Context { get; set; }
}

internal sealed class StepTimes
{
    public double? CreatedMs { get; set; }
    public double? ViewableMs { get; set; }
    public double? FinishedMs { get; set; }
    public double? CompletedMs { get; set; }
    public double? StartedMs { get; set; }
}

internal sealed record Checkpoint(double StepIndex, double SummaryTokens);

/// <summary>一个会话库解码后的内容。</summary>
internal sealed class DatabaseValue
{
    public List<Generation> Generations { get; set; } = new();
    public Dictionary<double, StepTimes> Times { get; set; } = new();
    public List<double> CheckpointSteps { get; set; } = new();
    public Checkpoint? LatestCheckpoint { get; set; }
}

/// <summary>
/// 读取 Antigravity 的本地会话库（移植上游 database.mjs）。
/// 字段号来自 Antigravity 2.31 自带的描述文件；全程只读打开，数据库或 WAL 有变化时才重新读取。
/// </summary>
internal sealed class ConversationDatabaseReader
{
    private const int MaxCachedDatabases = 12;
    private readonly object _gate = new();
    private readonly List<(string Path, string Stamp, DatabaseValue Value)> _cache = new();

    /// <summary>解码一行 gen_metadata；数据不完整时抛 FormatException（调用方跳过这一行）。</summary>
    public static Generation DecodeGeneration(byte[]? bytes)
    {
        var generation = Wire.Fields(bytes);
        var chat = Wire.Nested(generation, 1);
        var plannerConfig = Wire.Nested(generation, 3);
        var planExecute = Wire.Nested(plannerConfig, 60);
        var usage = Wire.Nested(chat, 4);
        var start = Wire.Nested(chat, 9);
        var context = Wire.Nested(start, 10);
        var breakdown = Wire.Nested(context, 3);
        double modelEnum = Wire.FirstNumber(chat, 3);
        double executionModelEnum = Wire.FirstNumber(planExecute, 1);

        var stepIndices = new List<double>();
        if (generation.TryGetValue(2, out var indices))
        {
            foreach (var value in indices)
            {
                if (value.IsNumber)
                {
                    stepIndices.Add(value.Number!.Value);
                    continue;
                }
                // packed repeated uint32：按 32 位整数语义累加
                int index = 0, shift = 0;
                foreach (byte current in value.Bytes ?? Array.Empty<byte>())
                {
                    index |= (current & 0x7F) << shift;
                    if ((current & 0x80) != 0) shift += 7;
                    else
                    {
                        stepIndices.Add(index);
                        index = 0;
                        shift = 0;
                    }
                }
            }
        }

        string requestId = "";
        foreach (var entry in Wire.ByteLists(chat, 20))
        {
            var field = Wire.Fields(entry);
            if (Wire.String(field, 1) == "request_id")
            {
                requestId = Wire.String(field, 2);
                break;
            }
        }

        GenerationContext? contextMetadata = null;
        if (Wire.FirstNumber(context, 4) > 0)
        {
            var categories = new List<GenerationCategory>();
            int index = 0;
            foreach (var groupBytes in Wire.ByteLists(breakdown, 1))
            {
                var group = Wire.Fields(groupBytes);
                var children = new List<GenerationChild>();
                foreach (var childBytes in Wire.ByteLists(group, 5))
                {
                    var child = Wire.Fields(childBytes);
                    children.Add(new GenerationChild(Wire.String(child, 1), Wire.FirstNumber(child, 3)));
                }
                categories.Add(new GenerationCategory
                {
                    Key = $"group-{index}",
                    Label = Wire.String(group, 1),
                    Tokens = Wire.FirstNumber(group, 4),
                    Tone = "active",
                    Children = children,
                });
                index++;
            }
            double? maxTokens = Wire.First(context, 4) is { IsNumber: true } max ? max.Number!.Value : null;
            contextMetadata = new GenerationContext { UsedTokens = Wire.FirstNumber(context, 1), MaxTokens = maxTokens, Categories = categories };
        }

        return new Generation
        {
            ExecutionId = Wire.String(generation, 4),
            Error = Wire.String(generation, 5),
            StepIndices = stepIndices.ToArray(),
            ModelName = Wire.String(chat, 21).Length > 0 ? Wire.String(chat, 21) : Wire.String(chat, 19),
            ModelEnum = modelEnum != 0 ? (long)modelEnum : null,
            ExecutionModelEnum = executionModelEnum != 0 ? (long)executionModelEnum : null,
            Role = executionModelEnum != 0 ? (modelEnum == executionModelEnum ? "execution" : "planner") : "",
            ProviderInputTokens = usage.ContainsKey(2) || usage.ContainsKey(5) ? Wire.FirstNumber(usage, 2) + Wire.FirstNumber(usage, 5) : null,
            InputTokens = Wire.FirstNumber(usage, 2),
            CacheReadTokens = Wire.FirstNumber(usage, 5),
            OutputTokens = Wire.FirstNumber(usage, 3),
            ThinkingTokens = Wire.FirstNumber(usage, 9),
            ResponseTokens = Wire.FirstNumber(usage, 10),
            RequestId = requestId,
            Retries = Wire.FirstNumber(chat, 14),
            RetryErrors = Wire.ByteLists(chat, 17).Select(bytes => Wire.String(Wire.Fields(bytes), 3)).Where(error => error.Length > 0).ToList(),
            TtftMs = Wire.Milliseconds(Wire.First(chat, 11)?.Bytes),
            StreamingMs = Wire.Milliseconds(Wire.First(chat, 12)?.Bytes),
            Context = contextMetadata,
        };
    }

    /// <summary>估算一段文本的 token 数：中日韩字符按 1.15，其余按每 3.8 个字符一个。</summary>
    public static double EstimateTextTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int cjk = 0;
        foreach (int code in text.ToCharArray())
        {
            if (code is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0x3000 and <= 0x303F or >= 0xFF00 and <= 0xFFEF) cjk++;
        }
        return Math.Ceiling(cjk * 1.15 + (text.Length - cjk) / 3.8);
    }

    /// <summary>估算一次压缩检查点占用的 token（摘要 + 已保留的请求 + 附件）。</summary>
    public static double DecodeCheckpointTokens(byte[]? stepPayload)
    {
        if (stepPayload is null || stepPayload.Length == 0) return 0;
        try
        {
            var payload = Wire.Fields(stepPayload);
            var checkpoint = Wire.Nested(payload, 30);
            if (checkpoint.Count == 0) return 0;
            double tokens = EstimateTextTokens(Wire.String(checkpoint, 5));
            foreach (var request in Wire.ByteLists(checkpoint, 30))
                tokens += EstimateTextTokens(Wire.String(Wire.Fields(request), 1));
            tokens += Math.Min(Wire.ByteLists(checkpoint, 14).Count(), 200) * 35;
            return tokens > 0 ? Math.Max(500, tokens) : 0;
        }
        catch (FormatException)
        {
            return 0;
        }
    }

    /// <summary>读取指定会话的库；文件不存在、表缺失或数据损坏时返回 null。</summary>
    public DatabaseValue? Read(string appDataDir, string conversationId)
    {
        string path = Path.Combine(appDataDir, "conversations", conversationId + ".db");
        if (!File.Exists(path)) return null;

        // WAL 可能在主库不变的情况下更新，所以两个文件的修改时间与大小一起作为指纹
        string stamp = Stamp(path) + "|" + Stamp(path + "-wal");
        lock (_gate)
        {
            foreach (var cached in _cache)
            {
                if (cached.Path == path && cached.Stamp == stamp) return cached.Value;
            }

            DatabaseValue value;
            try
            {
                value = ReadCore(path);
            }
            catch (Exception)
            {
                return null;
            }

            _cache.RemoveAll(cached => cached.Path == path);
            _cache.Add((path, stamp, value));
            if (_cache.Count > MaxCachedDatabases) _cache.RemoveAt(0);
            return value;
        }
    }

    private static string Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "";
            long milliseconds = (long)(info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            return milliseconds + ":" + info.Length;
        }
        catch
        {
            return "";
        }
    }

    private static DatabaseValue ReadCore(string path)
    {
        var value = new DatabaseValue();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ConnectionString);
        connection.Open();
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA query_only=ON";
            pragma.ExecuteNonQuery();
            pragma.CommandText = "PRAGMA busy_timeout=1000";
            pragma.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT idx, data FROM gen_metadata ORDER BY idx";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var generation = DecodeGeneration(ReadBytes(reader, 1));
                    generation.Index = ReadNumber(reader, 0);
                    value.Generations.Add(generation);
                }
                catch (FormatException)
                {
                    // 不完整的记录，跳过
                }
            }
        }

        var columns = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(steps)";
            using var reader = command.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        bool hasStepType = columns.Contains("step_type");
        bool hasStatus = columns.Contains("status");
        bool hasPayload = columns.Contains("step_payload");

        double latestCompletedCheckpoint = -1;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = hasStepType
                ? "SELECT idx, step_type" + (hasStatus ? ", status" : "") + ", metadata FROM steps ORDER BY idx"
                : "SELECT idx, metadata FROM steps ORDER BY idx";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                double index = ReadNumber(reader, 0);
                if (hasStepType && ReadNumber(reader, 1) == 23)
                {
                    value.CheckpointSteps.Add(index);
                    if (!hasStatus || ReadNumber(reader, 2) == 3) latestCompletedCheckpoint = index;
                }
                try
                {
                    var metadata = Wire.Fields(ReadBytes(reader, hasStepType ? (hasStatus ? 3 : 2) : 1));
                    value.Times[index] = new StepTimes
                    {
                        CreatedMs = Wire.Milliseconds(Wire.First(metadata, 1)?.Bytes),
                        ViewableMs = Wire.Milliseconds(Wire.First(metadata, 6)?.Bytes),
                        FinishedMs = Wire.Milliseconds(Wire.First(metadata, 7)?.Bytes),
                        CompletedMs = Wire.Milliseconds(Wire.First(metadata, 8)?.Bytes),
                        StartedMs = Wire.Milliseconds(Wire.First(metadata, 32)?.Bytes),
                    };
                }
                catch (FormatException)
                {
                    // 不完整的记录，跳过
                }
            }
        }

        if (latestCompletedCheckpoint >= 0)
        {
            double summaryTokens = 0;
            if (hasPayload)
            {
                try
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT step_payload FROM steps WHERE idx = @idx";
                    command.Parameters.AddWithValue("@idx", latestCompletedCheckpoint);
                    using var reader = command.ExecuteReader();
                    if (reader.Read()) summaryTokens = DecodeCheckpointTokens(ReadBytes(reader, 0));
                }
                catch (SqliteException)
                {
                    // 读不到检查点内容时按 0 处理
                }
                catch (InvalidCastException)
                {
                    // 列类型不符合预期时按 0 处理
                }
            }
            value.LatestCheckpoint = new Checkpoint(latestCompletedCheckpoint, summaryTokens);
        }
        return value;
    }

    /// <summary>把 BLOB / 整数 / 文本列统一成字节：整数 0 相当于空内容，其余整数列在这里不合法。</summary>
    private static byte[]? ReadBytes(SqliteDataReader reader, int ordinal)
    {
        object raw = reader.GetValue(ordinal);
        return raw switch
        {
            DBNull => null,
            byte[] bytes => bytes,
            long number => number == 0 ? Array.Empty<byte>() : throw new FormatException("Invalid protobuf field"),
            double number => number == 0 ? Array.Empty<byte>() : throw new FormatException("Invalid protobuf field"),
            string text => System.Text.Encoding.UTF8.GetBytes(text),
            _ => throw new FormatException("Invalid protobuf field"),
        };
    }

    private static double ReadNumber(SqliteDataReader reader, int ordinal) => reader.GetValue(ordinal) switch
    {
        long number => number,
        double number => number,
        int number => number,
        _ => double.NaN,
    };
}
