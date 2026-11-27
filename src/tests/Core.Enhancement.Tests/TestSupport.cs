using System.Text.Json;

namespace Core.Enhancement.Tests;

internal static class TestSupport
{
    public static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    public static string NewTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agy-enh-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("条件在限定时间内未满足");
            await Task.Delay(10);
        }
    }
}
