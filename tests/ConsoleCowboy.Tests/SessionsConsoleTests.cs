using System.Diagnostics;
using System.Net;
using System.Text;
using ConsoleCowboy.Core;
using ConsoleCowboy.Core.Bmc;
using ConsoleCowboy.Core.Models;

namespace ConsoleCowboy.Tests;

/// <summary>Server consoles and web apps: which pages are the connection's own, and servers that answer oddly.</summary>
public sealed class SessionsConsoleTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "consolecowboy-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    // ------------------------------------------------------------------ the address a tab is connected to

    [Fact]
    public void Target_IsFixed_WhenTheConnectionIsEdited()
    {
        var c = new Connection { Protocol = ConnectionProtocol.Web, Host = " a.test ", Port = 8006 };
        var target = ConsoleTarget.Of(c);
        c.Host = "b.test";
        c.Port = 443;
        Assert.Equal("https://a.test:8006/", target.BaseUri.AbsoluteUri);
        Assert.Equal("a.test:8006", target.Endpoint);
        Assert.True(target.IsLoginOrigin("https://a.test:8006/ui"));
        Assert.False(target.IsLoginOrigin("https://b.test/"));
        Assert.NotEqual(target, ConsoleTarget.Of(c));
        Assert.Equal(ConsoleTarget.Of(c), ConsoleTarget.Of(c));
        Assert.Equal("b.test", ConsoleTarget.Of(c).Endpoint);
    }

    [Theory]
    [InlineData("fd00:0:0:0:0:0:0:5", "https://[fd00::5]/x")] // the browser always shortens it
    [InlineData("[fd00::5]", "https://[fd00::5]/x")]
    [InlineData("010.0.0.1", "https://8.0.0.1/x")]            // and reads this as octal
    [InlineData("ILO-01.Example.com", "https://ilo-01.example.com/x")]
    [InlineData("bücher.example", "https://xn--bcher-kva.example/x")]
    [InlineData("xn--bcher-kva.example", "https://xn--bcher-kva.example/x")]
    [InlineData("10.0.0.5", "https://10.0.0.5/x")]
    public void Target_RecognisesItsPages_HoweverTheHostIsWritten(string host, string page)
    {
        var target = new ConsoleTarget(host, 443);
        Assert.True(target.IsPage(page));
        Assert.True(target.IsLoginOrigin(page));
        Assert.True(target.IsPage("blob:" + page));
        Assert.True(target.IsPage(target.BaseUri.AbsoluteUri));
    }

    [Theory]
    [InlineData("https://ilo.test/", true, true)]
    [InlineData("https://ilo.test:8443/vm", true, false)] // other ports may be shown, but never get the login
    [InlineData("https://other.test/", false, false)]
    [InlineData("https://ilo.test.evil.test/", false, false)]
    [InlineData("https://ilo.test@evil.test/", false, false)]
    [InlineData("http://ilo.test/", false, false)]
    [InlineData("about:blank", true, false)]
    [InlineData("blob:https://evil.test/1", false, false)]
    [InlineData("javascript:alert(1)", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void Target_ShowsOnlyItsOwnHost(string? address, bool page, bool login)
    {
        var target = new ConsoleTarget("ilo.test", 443);
        Assert.Equal(page, target.IsPage(address));
        Assert.Equal(login, target.IsLoginOrigin(address));
    }

    [Theory]
    [InlineData("a_b.example")]
    [InlineData("a\u0661\u05D0.example")] // mixed writing directions: no valid xn-- name
    [InlineData("\uFF12.example")]
    [InlineData("fe80::1%12")]
    public void Target_OfAnOddHost_JustDoesntMatch(string host)
    {
        Assert.Null(HostCheck.Problem(host, out _)); // it can be saved, so it must not break the tab's checks
        var target = new ConsoleTarget(host, 443);
        Assert.False(target.IsPage("https://other.test/"));
        Assert.False(target.IsPage("https://xn--\u00FC/"));
        Assert.False(target.IsSameHost("https://a\u0661\u05D0.other.test/"));
        Assert.False(target.IsLoginOrigin("https://other.test/"));
    }

    [Theory]
    [InlineData("https://ilo.test/x", true)]
    [InlineData("wss://ilo.test:17990/wss/ircport", true)] // the console itself
    [InlineData("wss://other.test/", false)]
    [InlineData("", false)]
    public void Target_SharesItsCertificate_OnlyWithinItsHost(string address, bool same) =>
        Assert.Equal(same, new ConsoleTarget("ilo.test", 443).IsSameHost(address));

    // ------------------------------------------------------------------ filling in a login

    private sealed class TestTime : TimeProvider
    {
        public TimeSpan Now { get; set; } = TimeSpan.FromHours(5);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }

    [Fact]
    public void Login_IsFilledInOnce()
    {
        var fill = new LoginFill("admin", "pw");
        Assert.Contains("\"admin\", \"pw\"", fill.Script());
        Assert.NotNull(fill.Script()); // the next page, while the first had no form yet
        Assert.False(fill.OnMessage("something else"));
        Assert.True(fill.OnMessage("filled"));
        Assert.Null(fill.Script());
        Assert.False(fill.OnMessage("filled"));
    }

    [Fact]
    public void Login_IsGivenUp_WhenThePageHasNoForm()
    {
        // Later password boxes (Wi-Fi settings, changing a password) aren't a login.
        var fill = new LoginFill("admin", "pw");
        Assert.False(fill.OnMessage("no-form"));
        Assert.Null(fill.Script());
    }

    [Fact]
    public void Login_IsGivenUp_AfterAWhile()
    {
        var time = new TestTime();
        var fill = new LoginFill("admin", "pw", time);
        time.Now += TimeSpan.FromMinutes(2); // a slow server: its first page has only now loaded
        Assert.NotNull(fill.Script());
        time.Now += TimeSpan.FromSeconds(29);
        Assert.NotNull(fill.Script());
        time.Now += TimeSpan.FromSeconds(2);
        Assert.Null(fill.Script());
    }

    // ------------------------------------------------------------------ page files

    /// <summary>A response body that counts what is read of it, and stalls or goes on forever.</summary>
    private sealed class OddBody(long length, bool stall) : Stream
    {
        public long BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (BytesRead >= length)
            {
                if (!stall) return 0;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            var n = (int)Math.Min(buffer.Length, length - BytesRead);
            buffer.Span[..n].Fill((byte)'x');
            BytesRead += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }

    private static HttpResponseMessage Ok(HttpContent content, string? header = null, string value = "")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        if (header is not null) response.Headers.TryAddWithoutValidation(header, value);
        return response;
    }

    [Fact]
    public async Task PageFile_ThatStalls_IsGivenUp()
    {
        var body = new OddBody(1000, stall: true);
        using var client = new ServerConsoleClient(new Uri("https://ilo.test/"), new Fake(_ => Ok(new StreamContent(body))))
        {
            PageFileTimeout = TimeSpan.FromSeconds(1),
        };
        var sw = Stopwatch.StartNew();
        Assert.Null(await client.GetPageFileAsync(new Uri("https://ilo.test/js/iLO.js"), new ConsoleFileCache(_folder)).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.5, 10);
    }

    [Fact]
    public async Task PageFile_WithoutEnd_IsGivenUp()
    {
        var body = new OddBody(200_000_000, stall: false);
        using var client = new ServerConsoleClient(new Uri("https://ilo.test/"), new Fake(_ => Ok(new StreamContent(body))));
        Assert.Null(await client.GetPageFileAsync(new Uri("https://ilo.test/js/iLO.js"), new ConsoleFileCache(_folder)));
        Assert.InRange(body.BytesRead, 0, 20_000_000);
    }

    [Theory]
    [InlineData("https://ilo.test/login.html")]
    [InlineData("https://ilo.test/start.HTM?x=1")]
    public async Task Page_ThatSetsACookie_IsLeftToTheBrowser(string url)
    {
        var sets = true;
        using var client = new ServerConsoleClient(new Uri("https://ilo.test/"),
            new Fake(_ => Ok(new StringContent("<html/>"), sets ? "Set-Cookie" : "ETag", sets ? "session=1" : "\"e\"")));
        Assert.Null(await client.GetPageFileAsync(new Uri(url), new ConsoleFileCache(_folder)));
        Assert.False(Directory.Exists(_folder)); // not kept either
        sets = false;
        Assert.NotNull(await client.GetPageFileAsync(new Uri(url), new ConsoleFileCache(_folder)));
    }

    [Fact]
    public async Task AnswerWithoutEnd_IsAnError_NotMemory()
    {
        var body = new OddBody(500_000_000, stall: false);
        using var client = new ServerConsoleClient(new Uri("https://ilo.test/"), new Fake(_ => Ok(new StreamContent(body))));
        var ex = await Assert.ThrowsAsync<BmcException>(() => client.PrepareAsync("u", "p"));
        Assert.Equal(BmcFailure.Refused, ex.Failure);
        Assert.InRange(body.BytesRead, 0, 40_000_000);
    }

    [Fact]
    public async Task Launch_SaysWhichController_SoOtherPagesAreLeftAlone()
    {
        using var other = new ServerConsoleClient(new Uri("https://bmc.test/"),
            new Fake(_ => Ok(new StringContent("""{"@odata.id":"/redfish/v1/","RedfishVersion":"1.8.0","Vendor":"Supermicro"}"""))));
        Assert.Equal(BmcKind.Other, (await other.PrepareAsync("u", "p")).Kind);

        using var ilo = new ServerConsoleClient(new Uri("https://ilo.test/"), new Fake(r => r.Method == HttpMethod.Post
            ? Ok(new StringContent("{}"), "X-Auth-Token", "tok")
            : Ok(new StringContent("""{"@odata.id":"/redfish/v1/","RedfishVersion":"1.6.0","Vendor":"HPE","Oem":{"Hpe":{}}}""", Encoding.UTF8, "application/json"))));
        Assert.Equal(BmcKind.Ilo, (await ilo.PrepareAsync("u", "p")).Kind);

        using var idrac = new ServerConsoleClient(new Uri("https://idrac.test/"),
            new Fake(_ => Ok(new StringContent("""{"@odata.id":"/redfish/v1/","RedfishVersion":"1.6.0","Oem":{"Dell":{}}}"""))));
        Assert.Equal(BmcKind.Idrac, (await idrac.PrepareAsync("u", "p")).Kind);

        Assert.Equal(BmcKind.Other, (await other.PrepareWebAppAsync("u", "p")).Kind);
    }
}
