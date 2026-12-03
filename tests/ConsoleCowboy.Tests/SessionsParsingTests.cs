using ConsoleCowboy.Core;
using ConsoleCowboy.Core.Ssh;

namespace ConsoleCowboy.Tests;

/// <summary>Hosts, proxies and sorting: input that used to be read as something else than what was typed.</summary>
public sealed class SessionsParsingTests
{
    [Fact]
    public void NaturalOrder_IsTransitive_WithNonAsciiDigits()
    {
        // Arabic-Indic and full-width digits among ASCII ones: an inconsistent comparer gives any order at all.
        string[] atoms = ["", "0", "1", "2", "10", "١", "٢", "１", "２", "a", "b", "é"];
        var strings = (from x in atoms from y in atoms select x + y).Distinct().ToList();
        var c = NaturalStringComparer.Instance;
        foreach (var x in strings)
        foreach (var y in strings)
        {
            if (c.Compare(x, y) >= 0) continue;
            foreach (var z in strings)
                if (c.Compare(y, z) < 0) Assert.True(c.Compare(x, z) < 0, $"{x} < {y} < {z}");
        }
    }

    [Theory]
    [InlineData("core\0sw")]
    [InlineData("\0core-sw-01x")]
    [InlineData("fe80::1%\0")]
    public void Host_WithANulCharacter_IsRefused(string host) => Assert.NotNull(HostCheck.Problem(host, out _));

    [Theory]
    [InlineData("[::1]", "::1")]
    [InlineData("[2001:db8::5]", "2001:db8::5")]
    [InlineData("[::1]:22", "::1")]
    public void Host_InBrackets_IsRefused_WithTheAddressInsideAsTheFix(string host, string fix)
    {
        Assert.NotNull(HostCheck.Problem(host, out var suggestion));
        Assert.Equal(fix, suggestion);
    }

    [Theory]
    [InlineData("010.0.0.1")] // would connect to 8.0.0.1
    [InlineData("10.0.0.08")] // not octal
    [InlineData("192.168.010.1")]
    public void Host_WithLeadingZeros_IsRefused(string host)
    {
        Assert.NotNull(HostCheck.Problem(host, out var suggestion));
        Assert.Null(suggestion); // octal or padded decimal: no safe guess
    }

    [Theory]
    [InlineData("10.0.0.05")]
    [InlineData("192.168.001.1")]
    [InlineData("10.00.0.7")]
    public void Host_WithLeadingZerosThatChangeNothing_IsFine(string host) => Assert.Null(HostCheck.Problem(host, out _));

    [Theory]
    [InlineData("10.0.0.0")]
    [InlineData("0.0.0.1")]
    [InlineData("::1")]
    public void Host_WithSingleZeros_IsFine(string host) => Assert.Null(HostCheck.Problem(host, out _));

    [Theory]
    [InlineData("socks5://u:12#x@real:1080")] // used to connect to host "u", port 12
    [InlineData("socks5://u:12?x@real:1080")]
    [InlineData("http://proxy:3128/?a=b")]
    [InlineData("http://proxy:3128#x")]
    [InlineData("socks5://host:0")]
    public void Proxy_ThatWouldBeMisread_IsRefused(string text)
    {
        Assert.False(ProxySettings.TryParse(text, out _, out var error));
        Assert.StartsWith("Proxy:", error);
    }

    [Fact]
    public void Proxy_WithEscapedCharacters_IsAccepted()
    {
        Assert.True(ProxySettings.TryParse("socks5://u:12%23x@real:1080", out var proxy, out _));
        Assert.Equal(("real", 1080, "u", "12#x"), (proxy!.Host, proxy.Port, proxy.Username, proxy.Password));
    }

    [Theory]
    [InlineData("socks5://u:12#x@real:1080")]
    [InlineData("http://u:secret@proxy:3128/?a=b")]
    [InlineData("socks5://u:secret@host:0")]
    public void Proxy_ThatCantBeRead_StillCountsAsSecretWhenItMayHoldAPassword(string text) =>
        Assert.True(ProxySettings.HasPassword(text)); // otherwise it would be saved in plain text
}
