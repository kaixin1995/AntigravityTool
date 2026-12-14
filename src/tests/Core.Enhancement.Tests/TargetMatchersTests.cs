using Core.Enhancement.Cdp;

namespace Core.Enhancement.Tests;

public class TargetMatchersTests
{
    private static TargetInfo Page(string url, string title = "", string type = "page", string ws = "ws://127.0.0.1:1/devtools/page/1") =>
        new("id-1", type, title, url, ws);

    [Theory]
    [InlineData("Antigravity")]
    [InlineData("Antigravity (2)")]
    [InlineData("(3) Antigravity")]
    [InlineData("Some Project - Antigravity")]
    [InlineData("Antigravity [SSH: box]")]
    [InlineData("Task - Antigravity (WSL: Ubuntu)")]
    public void Recognizes_hub_windows_by_title(string title)
    {
        Assert.True(TargetMatchers.IsHubTarget(Page("https://127.0.0.1:44300/home", title)));
    }

    [Theory]
    [InlineData("https://127.0.0.1:44300/c/abc123")]
    [InlineData("https://localhost:44300/powertools")]
    [InlineData("https://[::1]:44300/customizations/agents")]
    [InlineData("https://127.0.0.1:44300/automations")]
    public void Recognizes_hub_windows_by_path_even_without_title(string url)
    {
        Assert.True(TargetMatchers.IsHubTarget(Page(url)));
    }

    [Theory]
    [InlineData("http://127.0.0.1:51234/", "Antigravity")]
    [InlineData("http://127.0.0.1:51234/home", "Project - Antigravity")]
    [InlineData("http://127.0.0.1:51234/c/abc123", "")]
    [InlineData("http://localhost:51234/powertools", "")]
    [InlineData("http://[::1]:51234/automations", "")]
    public void Recognizes_antigravity_2_40_http_loopback_hub_windows(string url, string title)
    {
        var page = Page(url, title);
        Assert.True(TargetMatchers.IsLoopbackPage(page));
        Assert.True(TargetMatchers.IsHubTarget(page));
    }

    [Theory]
    [InlineData("https://127.0.0.1:44300/other", "New Tab")]
    [InlineData("http://127.0.0.1:3000/", "Vite App")]
    [InlineData("https://example.com/c/abc", "Antigravity")]
    [InlineData("http://192.168.1.5:44300/powertools", "Antigravity")]
    [InlineData("ws://127.0.0.1:44300/c/abc", "Antigravity")]
    public void Ignores_non_hub_pages(string url, string title)
    {
        Assert.False(TargetMatchers.IsHubTarget(Page(url, title)));
    }

    [Fact]
    public void Only_pages_count_as_loopback_pages()
    {
        Assert.True(TargetMatchers.IsLoopbackPage(Page("https://localhost:44300/x")));
        Assert.True(TargetMatchers.IsLoopbackPage(Page("http://localhost:44300/x")));
        Assert.True(TargetMatchers.IsLoopbackPage(Page("http://127.0.0.1:51234/")));
        Assert.False(TargetMatchers.IsLoopbackPage(Page("https://localhost:44300/x", type: "iframe")));
        Assert.False(TargetMatchers.IsLoopbackPage(Page("http://localhost:44300/x", type: "webview")));
        Assert.False(TargetMatchers.IsLoopbackPage(Page("devtools://devtools/bundled/x")));

        Assert.True(TargetMatchers.IsLoopbackHttpsPage(Page("https://localhost:44300/x")));
        Assert.False(TargetMatchers.IsLoopbackHttpsPage(Page("https://localhost:44300/x", type: "iframe")));
        Assert.False(TargetMatchers.IsLoopbackHttpsPage(Page("https://localhost:44300/x", type: "webview")));
        Assert.False(TargetMatchers.IsLoopbackHttpsPage(Page("http://localhost:44300/x")));
        Assert.False(TargetMatchers.IsLoopbackHttpsPage(Page("devtools://devtools/bundled/x")));
    }

    [Fact]
    public void Recognizes_swarm_iframes()
    {
        Assert.True(TargetMatchers.IsSwarmTarget(Page("plugin://swarm--swarm_board-abc/en/index.html", type: "iframe")));
        Assert.False(TargetMatchers.IsSwarmTarget(Page("plugin://swarm--swarm_board-abc/en/index.html")));
        Assert.False(TargetMatchers.IsSwarmTarget(Page("https://127.0.0.1:1/en/index.html", type: "iframe")));
    }

    [Fact]
    public void Parses_target_lists_and_origins()
    {
        string json = """
            [
              {"id":"a","type":"page","title":"Antigravity","url":"https://127.0.0.1:44300/c/x","webSocketDebuggerUrl":"ws://127.0.0.1:44300/devtools/page/a"},
              {"type":"page","url":"https://127.0.0.1:44300/missing-id"},
              {"id":"b","type":"iframe","url":"plugin://swarm--swarm_board-1/x","webSocketDebuggerUrl":"ws://127.0.0.1:44300/devtools/page/b"}
            ]
            """;
        var targets = TargetInfo.ListFromJson(TestSupport.Json(json));
        Assert.Equal(2, targets.Count);
        Assert.Equal("https://127.0.0.1:44300", targets[0].Origin);
        Assert.Equal("plugin://swarm--swarm_board-1/x", targets[1].Url);
        Assert.Empty(TargetInfo.ListFromJson(TestSupport.Json("""{"not":"an array"}""")));
    }
}
