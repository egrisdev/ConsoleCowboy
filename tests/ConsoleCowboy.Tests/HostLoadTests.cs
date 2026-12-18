using ConsoleCowboy.Core.Ssh;

namespace ConsoleCowboy.Tests;

public class HostLoadTests
{
    private const string Linux =
        "cpu  4705 150 1120 16250 520 0 30 0 0 0\n" +
        "MemTotal:       16303428 kB\n" +
        "MemFree:          912340 kB\n" +
        "MemAvailable:   12993720 kB\n" +
        "/dev/sda1         51290592  8123456  40528736      17% /\n";

    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void LinuxOutput_GivesCpuMemoryAndDisk()
    {
        Assert.True(HostLoad.TryParse(Linux, out var s));
        Assert.Equal((4705UL + 150 + 1120 + 0 + 30 + 0, 4705UL + 150 + 1120 + 16250 + 520 + 0 + 30 + 0), (s.CpuBusy, s.CpuTotal));
        Assert.Equal((16303428L * 1024, 12993720L * 1024), (s.MemTotal, s.MemAvailable)); // available, not free: cache counts as free
        Assert.Equal((8123456L * 1024, 40528736L * 1024), (s.DiskUsed, s.DiskFree));
        Assert.Equal(17, HostLoad.DiskPercent(s)); // what df printed
    }

    [Fact]
    public void OldKernelWithoutMemAvailable_UsesMemFree_AndFilesystemNamesMayHaveSpaces()
    {
        const string output = "cpu 97573151 0 109359964 4690325604\nMemTotal: 66849128 kB\nMemFree: 30000000 kB\n" +
                              "C:/Program Files/Git  1934395388 727150572 1207244816      38% /\n";
        Assert.True(HostLoad.TryParse(output, out var s));
        Assert.Equal(30000000L * 1024, s.MemAvailable);
        Assert.Equal((727150572L * 1024, 1207244816L * 1024), (s.DiskUsed, s.DiskFree));
        Assert.Equal(38, HostLoad.DiskPercent(s));
    }

    [Theory]
    [InlineData("")]
    [InlineData("sh: 1: head: not found\n")]
    [InlineData("'sh' is not recognized as an internal or external command")] // Windows OpenSSH
    [InlineData("cpu  1 2 3 4\nMemTotal: 100 kB\nMemAvailable: 50 kB\n")]          // no df line
    [InlineData("cpu  1 2 x 4\nMemTotal: 100 kB\nMemAvailable: 50 kB\n/dev/a 10 5 5 50% /\n")]
    [InlineData("MemTotal: 100 kB\nMemAvailable: 50 kB\n/dev/a 10 5 5 50% /\n")]   // no cpu line
    [InlineData("cpu  1 2 3 4\nMemTotal: 100 kB\nMemAvailable: 50 kB\n/dev/a 10 5 5 50% /home\n")]
    [InlineData("cpu  1 2 3 4\nMemTotal: 100 kB\nMemAvailable: 50 kB\n/dev/a 0 0 0 -  /\n")]                 // empty filesystem
    public void OtherOutput_IsRejected(string output) => Assert.False(HostLoad.TryParse(output, out _));

    [Fact]
    public void Cpu_IsHowBusyItWasBetweenReadings()
    {
        var before = new HostLoadSample(100, 1000, Gb, Gb, Gb, Gb);
        Assert.Null(HostLoad.CpuPercent(null, before));
        Assert.Equal(25, HostLoad.CpuPercent(before, before with { CpuBusy = 150, CpuTotal = 1200 }));
        Assert.Null(HostLoad.CpuPercent(before, before));                                  // no time passed
        Assert.Null(HostLoad.CpuPercent(before, before with { CpuBusy = 5, CpuTotal = 50 })); // rebooted
    }

    [Fact]
    public void Describe_ReadsLikeAStatusBar()
    {
        var before = new HostLoadSample(0, 0, 0, 0, 0, 0);
        var now = new HostLoadSample(12, 100, 16 * Gb, 13 * Gb - Gb / 10, 58 * Gb, 42 * Gb);
        Assert.Equal("CPU 12% · RAM 3.1 / 16.0 GB · Disk 58% full", HostLoad.Describe(before, now));
        Assert.Equal("CPU – · RAM 3.1 / 16.0 GB · Disk 58% full", HostLoad.Describe(null, now));
        var small = new HostLoadSample(0, 0, 512L << 20, 256L << 20, 1001, 999);
        Assert.Equal("CPU – · RAM 256 / 512 MB · Disk 51% full", HostLoad.Describe(null, small));
    }

    [Fact]
    public void Command_IsOneLineAnyShellCanPass()
    {
        Assert.DoesNotContain('\n', HostLoad.Command);
        Assert.DoesNotContain('!', HostLoad.Command); // csh history expansion
        Assert.StartsWith("sh -c '", HostLoad.Command);
        Assert.Equal(2, HostLoad.Command.Count(ch => ch == '\''));
    }

    [Fact]
    public void Command_RunsInPlainSh_AndItsOutputParses()
    {
        var bash = new[] { @"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files (x86)\Git\bin\bash.exe", "/bin/bash" }.FirstOrDefault(File.Exists);
        if (bash is null) return; // needs a POSIX shell with /proc (Git Bash on Windows emulates it)
        var psi = new System.Diagnostics.ProcessStartInfo(bash) { RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(HostLoad.Command);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(60_000));
        Assert.Equal(0, p.ExitCode);
        Assert.True(HostLoad.TryParse(output, out var s), output);
        Assert.True(s.CpuTotal > 0 && s.MemTotal > 0 && HostLoad.DiskPercent(s) is >= 0 and <= 100);
    }
}
