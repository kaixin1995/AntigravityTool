using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using AntigravityManager.App;
using Core.Common.Utils;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AntigravityManager.Tests;

/// <summary>
/// 主程序层的测试底座：把本软件的服务容器指向一个临时的数据目录来初始化，
/// 所以不会读写你真实的配置与账号，也不会碰本机正在运行的 Antigravity。
/// 所有测试共用这一份进程级单例，因此关闭了并行。
/// 另外常驻一条带消息循环的界面线程，和真实程序一样把窗口与页面模型放在它上面创建。
/// </summary>
public sealed class AppTestHost
{
    private static readonly Lazy<AppTestHost> Instance = new(Create);
    private static readonly Lazy<Dispatcher> UiThread = new(StartUiThread, LazyThreadSafetyMode.ExecutionAndPublication);

    private AppTestHost(string root)
    {
        Root = root;
        string enhancement = Path.Combine(root, "enhancement");
        Directory.CreateDirectory(enhancement);
        // 默认关闭增强：初始化时不会启动注入宿主
        File.WriteAllText(Path.Combine(enhancement, "settings.json"), "{\"enabled\":false}");
        AppPaths.OverrideDataDirectory(root);
        AppServices.EnhancementPortFileOverride = Path.Combine(root, "no-such-port-file");
        AppServices.Initialize();
    }

    public static AppTestHost Shared => Instance.Value;

    /// <summary>测试数据根目录。增强数据在 Root/enhancement，临时文件请放在它旁边，避免干扰设置存储。</summary>
    public string Root { get; }

    /// <summary>实例与静态的私有成员（不含公开成员）</summary>
    public const BindingFlags Private = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

    /// <summary>公开与私有都包含。公开属性配私有 setter 时要用这一组标记才能取到。</summary>
    public const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static AppTestHost Create()
    {
        string temp = Path.GetTempPath();
        // 上次测试进程被强行结束时会留下临时目录：清掉 6 小时以前的，免得越积越多（正在跑的另一个测试进程不受影响）
        foreach (string stale in Directory.GetDirectories(temp, "agy-app-tests-*"))
        {
            try
            {
                if (Directory.GetCreationTimeUtc(stale) < DateTime.UtcNow.AddHours(-6)) Directory.Delete(stale, recursive: true);
            }
            catch (Exception)
            {
                // 删不掉就留着，不影响测试
            }
        }

        string root = Path.Combine(temp, "agy-app-tests-" + Guid.NewGuid().ToString("N"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            // 先放开日志文件，否则目录删不掉
            try { Core.Common.Logging.AppLog.Shutdown(); } catch { /* ignore */ }
            try { Directory.Delete(root, recursive: true); }
            catch (Exception)
            {
                // 还有文件被占用就删不掉：留给下次启动时的清理
            }
        };
        return new AppTestHost(root);
    }

    public string NewTempDirectory()
    {
        string path = Path.Combine(Root, "scratch", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static async Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"等不到：{what}");
            await Task.Delay(20);
        }
    }

    /// <summary>在界面线程上执行一段代码并等待它结束（异常原样抛回调用方）。</summary>
    public static void RunOnUi(Action action) => UiThread.Value.Invoke(action, DispatcherPriority.Normal, CancellationToken.None, TimeSpan.FromMinutes(3));

    public static T RunOnUi<T>(Func<T> function) => UiThread.Value.Invoke(function, DispatcherPriority.Normal, CancellationToken.None, TimeSpan.FromMinutes(3));

    /// <summary>在界面线程上创建对象：之后它内部的异步续体也会回到界面线程，和真实程序一致。</summary>
    public static Task<T> RunOnUiAsync<T>(Func<T> function) => UiThread.Value.InvokeAsync(function).Task;

    /// <summary>等界面线程把排在前面的事情（设置回填、状态刷新等）全部做完。</summary>
    public static Task IdleOnUiAsync() => UiThread.Value.InvokeAsync(() => { }, DispatcherPriority.Background).Task;

    private static Dispatcher StartUiThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // 与 App.xaml 相同的两份资源字典；主窗口的 XAML 依赖它们
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/AntigravityManager;component/Themes/Dark.xaml", UriKind.Relative),
                });
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/AntigravityManager;component/Themes/Controls.xaml", UriKind.Relative),
                });
                ready.SetResult(Dispatcher.CurrentDispatcher);
            }
            catch (Exception error)
            {
                ready.SetException(error);
                return;
            }
            Dispatcher.Run();
        }) { IsBackground = true, Name = "AntigravityManager.Tests UI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
    }
}
