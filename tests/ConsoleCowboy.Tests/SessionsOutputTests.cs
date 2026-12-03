using System.Text;
using ConsoleCowboy.Core.Ssh;

namespace ConsoleCowboy.Tests;

public sealed class SessionsOutputTests
{
    private static string TakeAll(TerminalOutput output, int max = 1000)
    {
        var sb = new StringBuilder();
        while (output.TryTake(max, out var id, out var chunk))
        {
            sb.Append(chunk);
            output.Drawn(id);
        }
        return sb.ToString();
    }

    [Fact]
    public void WaitsForThePage_ThenGivesOneChunkAtATime()
    {
        var output = new TerminalOutput();
        output.AddNow("Connecting…\r\n");
        Assert.True(output.Add("hello", default));
        Assert.False(output.TryTake(1000, out _, out _)); // no page yet

        output.PageReady();
        Assert.True(output.TryTake(5, out var id, out var chunk));
        Assert.Equal("Conne", chunk);
        Assert.False(output.TryTake(5, out _, out _)); // not drawn yet
        output.Drawn(id);
        Assert.Equal("cting…\r\nhello", TakeAll(output));
    }

    [Fact]
    public void ReloadedPage_GetsWhatWasntDrawnAgain_InOrder()
    {
        var output = new TerminalOutput();
        output.PageReady();
        output.AddNow("abcdef");
        Assert.True(output.TryTake(2, out var first, out _));
        output.Drawn(first);
        Assert.True(output.TryTake(2, out var lost, out var chunk));
        Assert.Equal("cd", chunk);

        output.PageLost();
        output.AddNow("ghi");
        Assert.False(output.TryTake(2, out _, out _));
        output.Drawn(lost); // a late report from the page that is gone
        output.PageReady();
        Assert.True(output.TryTake(2, out _, out chunk));
        Assert.Equal("cd", chunk);

        output.Drawn(lost); // later still: it is not the report for the chunk that is out now
        Assert.False(output.TryTake(2, out _, out _));
        output.PageReady();
        Assert.Equal("cdefghi", TakeAll(output));
    }

    [Fact]
    public void SurrogatePairs_AreNeverSplit()
    {
        var text = string.Concat(Enumerable.Repeat("a\U0001F600b\U0001F680", 200));
        for (int max = 1; max < 8; max++)
        {
            var output = new TerminalOutput();
            output.PageReady();
            output.AddNow(text);
            var sb = new StringBuilder();
            while (output.TryTake(max, out var id, out var chunk))
            {
                Assert.False(char.IsHighSurrogate(chunk[^1]), $"max {max}");
                sb.Append(chunk);
                output.Drawn(id);
            }
            Assert.Equal(text, sb.ToString());
        }
    }

    [Fact]
    public async Task FullQueue_HoldsTheSession_UntilThePageDraws()
    {
        var output = new TerminalOutput();
        Assert.True(output.Add(new string('x', TerminalOutput.Limit), default)); // a tab that was never shown
        var add = Task.Run(() => output.Add("after", default));
        await Task.Delay(200);
        Assert.False(add.IsCompleted);
        output.AddNow("[status]"); // never waits

        output.PageReady();
        Assert.True(output.TryTake(1000, out var id, out _));
        output.Drawn(id);
        Assert.True(await add.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.EndsWith("x[status]after", TakeAll(output, TerminalOutput.Limit));
    }

    [Fact]
    public async Task ClosingTheSession_ReleasesIt_AndKeepsWhatWasQueued()
    {
        var output = new TerminalOutput();
        output.Add(new string('x', TerminalOutput.Limit), default);
        using var closed = new CancellationTokenSource();
        var add = Task.Run(() => output.Add("too late", closed.Token));
        await Task.Delay(100);
        closed.Cancel();
        Assert.False(await add.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(output.Add("too late", closed.Token));

        output.AddNow("[session closed]");
        output.PageReady();
        Assert.Equal(new string('x', TerminalOutput.Limit) + "[session closed]", TakeAll(output, 1 << 20));
    }

    [Fact]
    public async Task WholeRun_WithCrashesInBetween_ShowsEverythingOnceAndInOrder()
    {
        var random = new Random(12345);
        var output = new TerminalOutput();
        var expected = new StringBuilder();
        for (int i = 0; expected.Length < 3 * TerminalOutput.Limit; i++) expected.Append("line ").Append(i).Append(" \U0001F600\r\n");
        var all = expected.ToString();

        var writer = Task.Run(() =>
        {
            var sizes = new Random(1);
            for (int at = 0; at < all.Length;)
            {
                var n = Math.Min(sizes.Next(1, 40_000), all.Length - at);
                if (char.IsHighSurrogate(all[at + n - 1])) n++;
                Assert.True(output.Add(all.Substring(at, n), default));
                at += n;
            }
        });

        var drawn = new StringBuilder();
        output.PageReady();
        while (drawn.Length < all.Length)
        {
            if (!output.TryTake(random.Next(1, 300_000), out var id, out var chunk))
            {
                await Task.Yield();
                continue;
            }
            switch (random.Next(10))
            {
                case 0: // crashed before drawing it
                    output.PageLost();
                    output.PageReady();
                    break;
                case 1: // reloaded without being told first
                    output.PageReady();
                    output.Drawn(id);
                    break;
                default:
                    drawn.Append(chunk);
                    output.Drawn(id);
                    break;
            }
        }
        await writer;
        Assert.True(all == drawn.ToString());
        Assert.False(output.TryTake(1, out _, out _));
    }
}
