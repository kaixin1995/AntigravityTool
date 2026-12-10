using System.Diagnostics;
using System.Text.RegularExpressions;
using Core.Enhancement.Injection;

namespace Core.Enhancement.Tests;

public class InjectionBundleTests
{
    /// <summary>本机 Node（用于语法检查和与上游逐字对照）；找不到时相关测试直接跳过。</summary>
    internal static string? FindNode()
    {
        var explicitPath = Environment.GetEnvironmentVariable("AGY_NODE");
        if (File.Exists(explicitPath)) return explicitPath;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                string candidate = Path.Combine(entry.Trim(), "node.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // PATH 里有非法片段时忽略
            }
        }
        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    [Theory]
    [InlineData("native-client.js")]
    [InlineData("native-ui.js")]
    public void Version_matches_literal_written_inside_scripts(string file)
    {
        Assert.Equal(InjectionBundle.Version, InjectionBundle.ReadVersionLiteral(file));
    }

    [Fact]
    public void Every_script_is_embedded_and_uses_lf_line_endings()
    {
        Assert.Equal(11, InjectionBundle.FileNames.Count);
        foreach (var name in InjectionBundle.FileNames)
        {
            string source = InjectionBundle.GetSource(name);
            Assert.False(string.IsNullOrWhiteSpace(source));
            Assert.DoesNotContain("\r", source);
        }
        foreach (var name in new[] { "dashboard.mjs", "cache.mjs", "account-helpers.mjs", "zh-tw.mjs", "native-ssh-paste.mjs" })
            Assert.DoesNotContain("export function", InjectionBundle.GetSource(name));
        Assert.Contains("__agyResolveNativeBindings", InjectionBundle.GetSource("native-bindings.js"));
    }

    [Fact]
    public void NativeSource_guards_on_origin_and_version_and_carries_settings_names_and_scripts()
    {
        string source = InjectionBundle.NativeSource(
            "https://127.0.0.1:4321",
            new[] { "Alpha", "Beta" },
            """{"enabled":true,"language":"zh-CN"}""",
            """{"name":"Demo"}""");

        Assert.StartsWith(
            "if(location.origin===\"https://127.0.0.1:4321\" && window===window.top && "
            + "(globalThis.__agyPowertools?.version!==\"" + InjectionBundle.Version + "\"||globalThis.__agyPowertools?.status?.healthy===false) "
            + "&& !globalThis.__agyNativeBootPending){\nglobalThis.__agyInitialSettings={\"enabled\":true,\"language\":\"zh-CN\"};\n"
            + " globalThis.__agyProject={\"name\":\"Demo\"};\n(()=>{",
            source);
        Assert.Contains("globalThis.__agyResolveNativeBindings([\"Alpha\",\"Beta\"])", source);
        Assert.Contains("(function({B,HC,IC,JC,KC,GC,Uy,XP,UP,TP,VP,dq,k0,Sy,kT,lT,mT,nT,um,HU,I,tc,Wb,IJ,LN,VD,Wz,YF,MUa,Gy,Shd}){", source);
        Assert.Contains("globalThis.__agyToZhTw=toZhTw;", source);
        Assert.Contains("globalThis.__agyDashboard={modelIdentity,", source);
        Assert.Contains("callBootHost('native.bridgeScope')", source);
        Assert.Contains("callBootHost('native.installScopeHooks'", source);
        Assert.Contains("globalThis.__agyCompatibilityError=", source);
        Assert.EndsWith("delete globalThis.__agyNativeBootPending;});}})();\n}", source);

        // 各段脚本按固定顺序出现：命令粘贴、客户端适配、汉化、面板，最后是界面层
        int offset = 0;
        foreach (var marker in new[] { $"const version='{InjectionBundle.Version}';", "globalThis.__agyI18n={t,localizer};", $"const version = '{InjectionBundle.Version}';" })
        {
            int index = source.IndexOf(marker, offset, StringComparison.Ordinal);
            Assert.True(index > offset, $"缺少或顺序不对：{marker}");
            offset = index;
        }
    }

    [Fact]
    public void NativeSource_escapes_origin_like_json_stringify()
    {
        string source = InjectionBundle.NativeSource("https://127.0.0.1:1/\";alert(1);//", new[] { "A\"B" }, "{}", "{}");
        Assert.StartsWith("if(location.origin===\"https://127.0.0.1:1/\\\";alert(1);//\" &&", source);
        Assert.Contains("__agyResolveNativeBindings([\"A\\\"B\"])", source);
    }

    [Fact]
    public void SwarmSource_localizes_only_swarm_iframes()
    {
        string source = InjectionBundle.SwarmI18nSource(true, "zh-TW");
        Assert.StartsWith("if(/^plugin:\\/\\/swarm--swarm_board-/i.test(location.href)){\nglobalThis.__agyInitialSettings={\"enabled\":true,\"language\":\"zh-TW\"};\n(()=>{", source);
        Assert.Contains("\nglobalThis.__agyToZhTw=toZhTw;})();\n", source);
        Assert.Contains("\nglobalThis.__agyLocalization?.apply(\"zh-TW\",false);\n}", source);
        Assert.DoesNotContain("__agyResolveNativeBindings", source);

        string english = InjectionBundle.SwarmI18nSource(false, "zh-CN");
        Assert.Contains("{\"enabled\":false,\"language\":\"zh-CN\"}", english);
        Assert.Contains("globalThis.__agyLocalization?.apply(\"en\",false);", english);
    }

    [Fact]
    public void NativeSource_is_syntactically_valid_javascript()
    {
        string? node = FindNode();
        if (node is null) return;

        string directory = TestSupport.NewTempDirectory();
        try
        {
            string file = Path.Combine(directory, "native-source.js");
            File.WriteAllText(file, InjectionBundle.NativeSource("https://127.0.0.1:1", new[] { "Alpha" }, "{}", "{}"));
            using var check = Process.Start(new ProcessStartInfo(node, $"--check \"{file}") { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
            string error = check.StandardError.ReadToEnd();
            Assert.True(check.WaitForExit(30000), "node --check 超时");
            Assert.True(check.ExitCode == 0, error);

            string swarm = Path.Combine(directory, "swarm-source.js");
            File.WriteAllText(swarm, InjectionBundle.SwarmI18nSource(true, "zh-CN"));
            using var swarmCheck = Process.Start(new ProcessStartInfo(node, $"--check \"{swarm}") { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
            string swarmError = swarmCheck.StandardError.ReadToEnd();
            Assert.True(swarmCheck.WaitForExit(30000), "node --check 超时");
            Assert.True(swarmCheck.ExitCode == 0, swarmError);
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// 与上游 nativeSource() 的拼接结果逐字对照（设置环境变量 AGY_UPSTREAM_LIB 指向 reference-projects 里上游的 lib 目录时才运行）。
    /// 除"设置"与"项目信息"两行由各自的设置存储决定外，其余必须完全一致。
    /// </summary>
    [Fact]
    public async Task NativeSource_is_byte_identical_to_upstream_composition()
    {
        string? upstreamLib = Environment.GetEnvironmentVariable("AGY_UPSTREAM_LIB");
        string? node = FindNode();
        if (string.IsNullOrEmpty(upstreamLib) || node is null || !File.Exists(Path.Combine(upstreamLib, "native-host.mjs"))) return;

        string moduleUrl = new Uri(Path.GetFullPath(Path.Combine(upstreamLib, "native-host.mjs"))).AbsoluteUri;
        string code = "const mod=await import(" + System.Text.Json.JsonSerializer.Serialize(moduleUrl) + ");"
            + "process.stdout.write(mod.nativeSource('https://127.0.0.1:4321',['Alpha','Beta']));";
        string workingDirectory = TestSupport.NewTempDirectory();
        try
        {
            using var process = Process.Start(new ProcessStartInfo(node, "--input-type=module -e \"" + code.Replace("\"", "\\\"") + "\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            })!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(process.ExitCode == 0, await stderr);
            string upstream = await stdout;

            string ours = InjectionBundle.NativeSource("https://127.0.0.1:4321", new[] { "Alpha", "Beta" },
                new Core.Enhancement.Settings.EnhancementSettings().ToJson(), """{"name":"x"}""");
            Assert.Equal(StripVolatileLines(upstream), StripVolatileLines(ours));
        }
        finally
        {
            TestSupport.DeleteDirectory(workingDirectory);
        }
    }

    private static string StripVolatileLines(string source)
    {
        string normalized = source.Replace("\r\n", "\n");
        return Regex.Replace(normalized, @"globalThis\.__agyInitialSettings=\{.*?\};\n globalThis\.__agyProject=\{.*?\};\n", "<settings-and-project>\n");
    }
}
