using Core.Enhancement.Settings;

namespace Core.Enhancement.Tests;

public class ProxyUrlsTests
{
    [Theory]
    [InlineData("http://127.0.0.1:7897/", "http://127.0.0.1:7897")]
    [InlineData("socks5h://127.0.0.1:1080", "socks5h://127.0.0.1:1080")]
    [InlineData("http://user:pass@127.0.0.1:7890", "http://user:pass@127.0.0.1:7890")]
    [InlineData("http://127.0.0.1", "http://127.0.0.1")]
    [InlineData("https://127.0.0.1:443", "https://127.0.0.1")]
    [InlineData("socks5://[::1]:1080", "socks5://[::1]:1080")]
    [InlineData("  ", "")]
    public void NormalizeProxyUrl_returns_canonical_form(string raw, string expected)
    {
        Assert.Equal(expected, ProxyUrls.NormalizeProxyUrl(raw));
    }

    [Theory]
    [InlineData("ftp://127.0.0.1:21")]
    [InlineData("http://127.0.0.1:7897/path")]
    [InlineData("http://127.0.0.1:7897?a=1")]
    [InlineData("http://127.0.0.1:7897;calc")]
    [InlineData("http://127.0.0.1:7897\" --foo")]
    [InlineData("http://127.0.0.1:99999")]
    [InlineData("not a url")]
    [InlineData("http://")]
    public void NormalizeProxyUrl_rejects_invalid_or_injected_input(string raw)
    {
        Assert.Null(ProxyUrls.NormalizeProxyUrl(raw));
        Assert.False(ProxyUrls.IsValidProxyUrl(raw));
    }

    [Fact]
    public void Empty_url_is_valid_and_masking_hides_credentials()
    {
        Assert.True(ProxyUrls.IsValidProxyUrl(""));
        Assert.Equal("http://***@127.0.0.1:7890", ProxyUrls.MaskProxyUrl("http://user:secret@127.0.0.1:7890"));
        Assert.Equal("http://127.0.0.1:7897", ProxyUrls.MaskProxyUrl("http://127.0.0.1:7897"));
    }

    [Fact]
    public void NormalizeProxyBypass_puts_loopback_first_and_dedupes()
    {
        Assert.Equal(
            "localhost,127.0.0.1,::1,192.168.0.0/16,.internal.local",
            ProxyUrls.NormalizeProxyBypass("192.168.0.0/16; .internal.local, localhost"));
        Assert.Equal("localhost,127.0.0.1,::1", ProxyUrls.NormalizeProxyBypass("localhost,127.0.0.1,::1"));
        Assert.Equal("localhost,127.0.0.1,::1", ProxyUrls.NormalizeProxyBypass(""));
        Assert.True(ProxyUrls.IsValidProxyBypass("localhost,127.0.0.1,::1"));
        Assert.False(ProxyUrls.IsValidProxyBypass("localhost\"$(whoami)"));
        Assert.Null(ProxyUrls.NormalizeProxyBypass(new string('a', 513)));
    }
}
