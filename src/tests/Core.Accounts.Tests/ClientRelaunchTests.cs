using System.Diagnostics;
using Core.Accounts.Switching;
using Core.Common.Discovery;
using Xunit;

namespace Core.Accounts.Tests;

/// <summary>切号后自动重新拉起客户端时的启动参数。</summary>
public class ClientRelaunchTests
{
    [Fact]
    public void Relaunch_uses_the_launch_arguments_the_host_supplies()
    {
        const string exe = @"C:\Users\me\AppData\Local\Programs\Antigravity\Antigravity.exe";
        try
        {
            ProcessKiller.LaunchArgumentsProvider = path => path == exe ? "--remote-debugging-port=0" : "";
            ProcessStartInfo info = ProcessKiller.CreateClientStartInfo(exe);
            Assert.Equal(exe, info.FileName);
            Assert.Equal("--remote-debugging-port=0", info.Arguments);
            Assert.Equal(@"C:\Users\me\AppData\Local\Programs\Antigravity", info.WorkingDirectory);
            Assert.True(info.UseShellExecute);

            // 宿主没有设置（例如增强功能没有初始化）时按原样启动
            ProcessKiller.LaunchArgumentsProvider = null;
            Assert.Equal("", ProcessKiller.CreateClientStartInfo(exe).Arguments);
        }
        finally
        {
            ProcessKiller.LaunchArgumentsProvider = null;
        }
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\Antigravity\Antigravity.exe", true)]
    [InlineData(@"C:\Apps\Antigravity Desktop\Antigravity Desktop.exe", true)]
    [InlineData(@"C:\Apps\Antigravity IDE\Antigravity IDE.exe", false)]
    [InlineData(@"C:\Apps\antigravity-ide\Antigravity.exe", false)]
    [InlineData(@"C:\Users\me\.gemini\antigravity-cli\agy.exe", false)]
    [InlineData(@"C:\Apps\Antigravity\language_server.exe", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Only_the_desktop_client_counts_as_classic(string? path, bool expected)
        => Assert.Equal(expected, ClientDiscoveryService.IsClassicExecutable(path));
}
