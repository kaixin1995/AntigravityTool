using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Core.Enhancement;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;
using Xunit.Abstractions;

namespace Core.Enhancement.Tests;

/// <summary>
/// 替身演练（设置 AGY_STANDIN=1 时才执行，默认跳过）。
/// Antigravity 升级后不必重启正在运行的客户端，就能先验证"宿主 → 这个版本的界面脚本 → 分发器"这一段：
/// 用无头 Chrome 载入客户端自己的界面页面（静态文件只读取自客户端的本地服务，接口请求一律不转发），
/// 再让真正的 EnhancementHost 把它当作主窗口接入。
/// 页面没有登录态，工作区不会渲染，所以这里验证到的是：注入成功、内部绑定成功、脚本报健康、开始调用宿主。
/// 登录后的界面效果仍要用实机验证（LiveInjectionTests / LiveEndToEndTests）。
/// 需要本机有 Node 和 Chrome（或 Edge）。
/// </summary>
public class StandInRehearsalTests(ITestOutputHelper output)
{
    private static readonly string StandInScript = Path.Combine(AppContext.BaseDirectory, "StandIn", "standin.js");

    private static string? EnvironmentVariable(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static string? FirstExisting(params string[] paths) => paths.FirstOrDefault(File.Exists);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void WriteSelfSignedCertificate(string keyPath, string certificatePath)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
    }

    /// <summary>客户端本地界面服务只认自签名证书的回环 https，这里一律直连并忽略证书。</summary>
    private static HttpClientHandler LoopbackHandler() => new()
    {
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
    };

    /// <summary>
    /// 找到客户端本地界面服务的端口：Antigravity 相关进程监听的回环端口里，
    /// 用 https 取 /main.js 能取到脚本的那一个（只读请求）。
    /// </summary>
    private static async Task<int> DiscoverUiPortAsync()
    {
        var owners = new HashSet<int>(Process.GetProcesses()
            .Where(process => process.ProcessName is "Antigravity" or "language_server")
            .Select(process => process.Id));
        var candidates = new List<int>();
        using var netstat = Process.Start(new ProcessStartInfo("netstat", "-ano -p TCP")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;
        string text = await netstat.StandardOutput.ReadToEndAsync();
        await netstat.WaitForExitAsync();
        foreach (string line in text.Split('\n'))
        {
            var match = Regex.Match(line, @"^\s*TCP\s+127\.0\.0\.1:(\d+)\s+\S+\s+LISTENING\s+(\d+)");
            if (match.Success && int.TryParse(match.Groups[2].Value, out int owner) && owners.Contains(owner))
                candidates.Add(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        }

        using var client = new HttpClient(LoopbackHandler()) { Timeout = TimeSpan.FromSeconds(5) };
        foreach (int port in candidates.Distinct())
        {
            try
            {
                using var response = await client.GetAsync($"https://127.0.0.1:{port}/main.js", HttpCompletionOption.ResponseHeadersRead);
                if (response.IsSuccessStatusCode && (response.Content.Headers.ContentType?.MediaType ?? "").Contains("javascript", StringComparison.OrdinalIgnoreCase))
                    return port;
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
            {
                // 不是界面服务（协议不对或不应答）
            }
        }
        throw new InvalidOperationException("没有找到 Antigravity 的本地界面服务。请先启动 Antigravity，或用 AGY_STANDIN_UI_PORT 指定端口。");
    }

    private static async Task<string> ReadAppVersionAsync(int uiPort)
    {
        using var client = new HttpClient(LoopbackHandler()) { Timeout = TimeSpan.FromSeconds(10) };
        string html = await client.GetStringAsync($"https://127.0.0.1:{uiPort}/");
        var match = Regex.Match(html, "\"appVersion\"\\s*:\\s*\"([^\"]+)\"");
        return match.Success ? match.Groups[1].Value : "";
    }

    [Fact]
    public async Task Host_attaches_to_the_installed_client_bundle_and_the_script_boots()
    {
        if (EnvironmentVariable("AGY_STANDIN") is null) return;
        string node = EnvironmentVariable("AGY_STANDIN_NODE")
            ?? (FirstExisting(@"C:\Program Files\nodejs\node.exe") ?? "node");
        string chrome = EnvironmentVariable("AGY_STANDIN_CHROME")
            ?? FirstExisting(
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe")
            ?? throw new InvalidOperationException("没有找到 Chrome 或 Edge，无法做替身演练；可用 AGY_STANDIN_CHROME 指定路径。");
        Assert.True(File.Exists(StandInScript), "找不到替身脚本：" + StandInScript);

        int uiPort = EnvironmentVariable("AGY_STANDIN_UI_PORT") is { } portText && int.TryParse(portText, out int forced) ? forced
            : await DiscoverUiPortAsync();
        string appVersion = await ReadAppVersionAsync(uiPort);
        // 宿主靠 UA 里的 Antigravity/x.y.z 识别客户端版本；把替身的 UA 也写成这个样子
        string chromeVersion = Regex.Match(await RunAsync(chrome, "--version"), @"\d+(?:\.\d+)*").Value;
        string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Antigravity/"
            + (appVersion.Length > 0 ? appVersion : "0.0.0")
            + (chromeVersion.Length > 0 ? " Chrome/" + chromeVersion : "") + " Safari/537.36";

        string root = TestSupport.NewTempDirectory();
        string profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(profile);
        string keyPath = Path.Combine(root, "key.pem");
        string certificatePath = Path.Combine(root, "cert.pem");
        WriteSelfSignedCertificate(keyPath, certificatePath);
        int standinPort = FreePort();

        using var standin = Process.Start(new ProcessStartInfo
        {
            FileName = node,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { StandInScript, keyPath, certificatePath, standinPort.ToString(), profile, uiPort.ToString(), chrome, userAgent },
        }) ?? throw new InvalidOperationException("无法启动 Node：" + node);
        standin.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) output.WriteLine("[替身] " + line); };
        standin.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) output.WriteLine("[替身!] " + line); };
        standin.BeginOutputReadLine();
        standin.BeginErrorReadLine();
        try
        {
            // 真实客户端用 --remote-debugging-port=0 启动，端口写在用户数据目录的 DevToolsActivePort 里；替身照此办理
            string portFile = Path.Combine(profile, "DevToolsActivePort");
            await TestSupport.WaitUntilAsync(() => File.Exists(portFile) && new FileInfo(portFile).Length > 0, TimeSpan.FromSeconds(40));
            int debugPort = int.Parse(File.ReadAllLines(portFile)[0].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            // 等替身页面出现在调试目标列表里
            using var client = new HttpClient(LoopbackHandler()) { Timeout = TimeSpan.FromSeconds(5) };
            var pageDeadline = DateTime.UtcNow.AddSeconds(30);
            bool pageListed;
            do
            {
                pageListed = false;
                try
                {
                    string targets = await client.GetStringAsync($"http://127.0.0.1:{debugPort}/json/list");
                    pageListed = targets.Contains("Antigravity", StringComparison.Ordinal) && targets.Contains($":{standinPort}/", StringComparison.Ordinal);
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
                {
                    // 调试接口还没就绪
                }
                if (!pageListed) await Task.Delay(250);
            } while (!pageListed && DateTime.UtcNow < pageDeadline);
            Assert.True(pageListed, "替身页面没有出现在调试目标列表里");
            await Task.Delay(2500);   // 让页面把界面主脚本跑完

            var settings = new JsonFileEnhancementSettingsStore(root);
            var rpc = new EnhancementRpcDispatcher(new EnhancementRpcOptions { Settings = settings, DataDirectory = root });
            await using var host = new EnhancementHost(new EnhancementHostOptions
            {
                Settings = settings,
                Rpc = rpc,
                PortFile = portFile,
                DeclarationCacheDirectory = Path.Combine(root, "native-components"),
                PollInterval = TimeSpan.FromSeconds(1),
            });
            var calls = new ConcurrentQueue<string>();
            host.Replied += (method, reply) => calls.Enqueue(reply["error"] is null ? method : $"{method} !!{reply["error"]}");
            host.StatusChanged += status => output.WriteLine($"[状态] {status.State} | {status.Message}");
            host.Start();

            EnhancementHealth health = new(false, "", "", false, [], []);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            do
            {
                await host.CheckNowAsync();
                health = await host.GetHealthAsync();
                if (health.Connected && health.Healthy) break;
                await Task.Delay(1000);
            } while (DateTime.UtcNow < deadline);
            output.WriteLine($"[健康] 已连接={health.Connected} 健康={health.Healthy} 错误='{health.CompatibilityError}' 客户端='{health.ClientVersion}'");
            foreach (var window in health.Windows) output.WriteLine($"[窗口] {window}");

            // 再观察几秒：确认不是昙花一现
            await Task.Delay(8000);
            await host.CheckNowAsync();
            health = await host.GetHealthAsync();
            output.WriteLine($"[复查] 已连接={health.Connected} 健康={health.Healthy} 错误='{health.CompatibilityError}'");
            output.WriteLine($"[调用] {string.Join(", ", calls.GroupBy(call => call).OrderByDescending(group => group.Count()).Select(group => $"{group.Key}×{group.Count()}"))}");
            await host.DisposeAsync();

            Assert.True(health.Connected, "宿主没有接入替身窗口");
            Assert.Equal("", health.CompatibilityError);
            Assert.True(health.Healthy, "脚本没有在替身窗口里达到健康状态：" + health.CompatibilityError);
            if (appVersion.Length > 0) Assert.Equal(appVersion, health.ClientVersion);
            Assert.Contains(calls, call => call == "settings.get");
            Assert.DoesNotContain(calls, call => call.Contains("!!", StringComparison.Ordinal));
        }
        finally
        {
            try { standin.Kill(entireProcessTree: true); } catch { /* 已经退出 */ }
            await Task.Delay(800);
            TestSupport.DeleteDirectory(root);
        }
    }

    private static async Task<string> RunAsync(string fileName, string argument)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList = { argument },
            })!;
            string text = await process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(10000)) process.Kill(entireProcessTree: true);
            return text;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }
}
