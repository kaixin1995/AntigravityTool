using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Common.Config;

/// <summary>config.json 持久化（原子写 + .bak 自愈）。</summary>
public class ConfigStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public ConfigStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "config.json");
    }

    public AppConfig Load()
    {
        lock (_gate)
        {
            foreach (var candidate in new[] { _path, _path + ".bak" })
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    var json = File.ReadAllText(candidate);
                    if (string.IsNullOrWhiteSpace(json)) continue;
                    var config = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json, JsonOpts.Default);
                    if (config is null) continue;
                    ProxyDefaults.EnsureBuiltinRuleSets(config);
                    return config;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"配置文件解析失败（{candidate}），尝试回退：{ex.Message}");
                }
            }

            var fresh = new AppConfig();
            ProxyDefaults.EnsureBuiltinRuleSets(fresh);
            SaveInternal(fresh);
            AppLog.Info("已生成默认配置 config.json");
            return fresh;
        }
    }

    public void Save(AppConfig config)
    {
        lock (_gate) SaveInternal(config);
    }

    private void SaveInternal(AppConfig config)
    {
        try
        {
            AtomicFile.WriteJson(_path, config, JsonOpts.Default);
        }
        catch (Exception ex)
        {
            AppLog.Error($"配置写入失败：{ex.Message}", ex);
            throw;
        }
    }
}
