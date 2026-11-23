using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Accounts.Models;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.Switching;

/// <summary>
/// 设备指纹（照搬 AM modules/device.rs）：storage.json 的 telemetry.* 与 storage.serviceMachineId。
/// capture=抓取当前 / generate=生成新指纹；全局基线 device_original.json 只写一次。
/// </summary>
public class DeviceFingerprintService
{
    private readonly string _deviceOriginalPath;

    public DeviceFingerprintService(string dataDirectory)
    {
        _deviceOriginalPath = Path.Combine(dataDirectory, "device_original.json");
    }

    public static List<string> GetStorageJsonPaths(string? ideExecutable, bool ideTarget)
    {
        var paths = new List<string>();
        if (!string.IsNullOrEmpty(ideExecutable))
        {
            var parent = Path.GetDirectoryName(ideExecutable);
            if (parent is not null)
                paths.Add(Path.Combine(parent, "data", "user-data", "User", "globalStorage", "storage.json"));
        }
        var folderNames = ideTarget
            ? new[] { "Antigravity IDE", "antigravity-ide", "antigravity_ide" }
            : new[] { "Antigravity" };
        var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var folder in folderNames)
            paths.Add(Path.Combine(appdata, folder, "User", "globalStorage", "storage.json"));
        return paths;
    }

    public static string? FindExistingStorageJson(string? ideExecutable, bool ideTarget)
        => GetStorageJsonPaths(ideExecutable, ideTarget).FirstOrDefault(File.Exists);

    /// <summary>从单个 storage.json 读取设备指纹（同时兼容嵌套 telemetry 对象与根级扁平 telemetry.* 键）。</summary>
    public static DeviceProfile? ReadFrom(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node is null) return null;
            var telemetry = node["telemetry"] as JsonObject;

            string? Get(string key)
            {
                var v = telemetry?[key]?.ToString();
                if (string.IsNullOrEmpty(v)) v = node[$"telemetry.{key}"]?.ToString();
                return string.IsNullOrEmpty(v) ? null : v;
            }

            var machineId = Get("machineId");
            var mac = Get("macMachineId");
            var dev = Get("devDeviceId");
            var sqm = Get("sqmId");
            if (machineId is null || mac is null || dev is null || sqm is null) return null;
            return new DeviceProfile(machineId, mac, dev, sqm);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取 storage.json 失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>读取当前指纹。</summary>
    public DeviceProfile? Capture()
    {
        foreach (var ideTarget in new[] { false, true })
        {
            var path = FindExistingStorageJson(null, ideTarget);
            if (path is null) continue;
            var profile = ReadFrom(path);
            if (profile is not null) return profile;
        }
        return null;
    }

    /// <summary>生成 Cursor/VSCode 风格新指纹（照搬 AM generate_profile）。</summary>
    public static DeviceProfile Generate()
    {
        return new DeviceProfile(
            MachineId: Guid.NewGuid().ToString(),
            MacMachineId: RandomHex(64),
            DevDeviceId: Guid.NewGuid().ToString(),
            SqmId: "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}");
    }

    /// <summary>全局原始基线（只写一次）。</summary>
    public DeviceProfile? CaptureGlobalOriginal()
    {
        try
        {
            if (File.Exists(_deviceOriginalPath))
                return JsonSerializer.Deserialize<DeviceProfile>(File.ReadAllText(_deviceOriginalPath), JsonOpts.Default);
        }
        catch { /* ignore */ }

        var profile = Capture();
        if (profile is not null)
        {
            try
            {
                AtomicFile.WriteJson(_deviceOriginalPath, profile, JsonOpts.Default);
                AppLog.Info($"已记录原始设备指纹基线：{_deviceOriginalPath}");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"基线写入失败：{ex.Message}");
            }
        }
        return profile;
    }

    /// <summary>把指纹写入所有 storage.json 候选（去重，存在哪个写哪个），并同步 state.vscdb 的 serviceMachineId。</summary>
    public bool WriteAll(DeviceProfile profile, VscDbInjector injector, string? ideExecutable)
    {
        bool any = false;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ideTarget in new[] { false, true })
        {
            foreach (var path in GetStorageJsonPaths(ideExecutable, ideTarget))
            {
                var full = Path.GetFullPath(path);
                if (!visited.Add(full) || !File.Exists(full)) continue;
                if (WriteTo(full, profile)) any = true;

                // 同步 state.vscdb 的 serviceMachineId
                var db = Path.Combine(Path.GetDirectoryName(full)!, "state.vscdb");
                if (File.Exists(db))
                {
                    try { injector.WriteServiceMachineId(db, profile.DevDeviceId); }
                    catch (Exception ex) { AppLog.Warn($"写入 vscdb serviceMachineId 失败：{ex.Message}"); }
                }
            }
        }
        return any;
    }

    /// <summary>写入单个 storage.json（同时写嵌套 telemetry.* 与 VS Code/AM 根级扁平 telemetry.* + storage.serviceMachineId）。</summary>
    public static bool WriteTo(string path, DeviceProfile profile)
    {
        try
        {
            var node = (File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                : null) ?? new JsonObject();

            // 1. 嵌套格式
            var telemetry = node["telemetry"] as JsonObject ?? new JsonObject();
            telemetry["machineId"] = profile.MachineId;
            telemetry["macMachineId"] = profile.MacMachineId;
            telemetry["devDeviceId"] = profile.DevDeviceId;
            telemetry["sqmId"] = profile.SqmId;
            node["telemetry"] = telemetry;

            // 2. 根级扁平格式（VS Code / Antigravity 真实读取键）
            node["telemetry.machineId"] = profile.MachineId;
            node["telemetry.macMachineId"] = profile.MacMachineId;
            node["telemetry.devDeviceId"] = profile.DevDeviceId;
            node["telemetry.sqmId"] = profile.SqmId;
            node["storage.serviceMachineId"] = profile.DevDeviceId;

            AtomicFile.WriteText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            AppLog.Info($"设备指纹已写入：{path}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"storage.json 写入失败 {path}：{ex.Message}", ex);
            return false;
        }
    }

    private static string RandomHex(int length)
    {
        const string chars = "0123456789abcdef";
        var bytes = RandomNumberGenerator.GetBytes(length);
        return new string(bytes.Select(b => chars[b % 16]).ToArray());
    }
}
