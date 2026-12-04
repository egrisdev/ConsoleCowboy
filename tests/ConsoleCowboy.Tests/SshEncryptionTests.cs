using ConsoleCowboy.Core.Credentials;
using ConsoleCowboy.Core.Models;
using ConsoleCowboy.Core.Ssh;

namespace ConsoleCowboy.Tests;

public sealed class SshEncryptionTests
{
    [Theory]
    [InlineData("mlkem768x25519-sha256", "aes256-gcm@openssh.com", "ssh-ed25519", "")]
    [InlineData("sntrup761x25519-sha512@openssh.com", "chacha20-poly1305@openssh.com", "rsa-sha2-512", "")]
    [InlineData("curve25519-sha256", "aes128-ctr", "ssh-ed25519", "not post-quantum")]
    [InlineData("diffie-hellman-group14-sha256", "aes256-ctr", "rsa-sha2-256", "not post-quantum")]
    [InlineData("something-new", "aes256-ctr", "ssh-ed25519", "not post-quantum")]
    [InlineData("diffie-hellman-group1-sha1", "aes128-ctr", "rsa-sha2-256", "not post-quantum,diffie-hellman-group1-sha1")]
    [InlineData("diffie-hellman-group14-sha1", "aes128-ctr", "rsa-sha2-256", "not post-quantum,diffie-hellman-group14-sha1")]
    [InlineData("curve25519-sha256", "3des-cbc", "rsa-sha2-256", "not post-quantum,3des-cbc")]
    [InlineData("curve25519-sha256", "aes128-cbc", "rsa-sha2-256", "not post-quantum,aes128-cbc")]
    [InlineData("mlkem768x25519-sha256", "aes256-ctr", "ssh-rsa", "ssh-rsa")]
    public void Issues(string kex, string cipher, string hostKey, string expected) =>
        Assert.Equal(expected, string.Join(",", new SshEncryption(kex, cipher, hostKey).Issues));

    [Fact]
    public void Summary_IsKeyExchangeAndCipher_AndTheExplanationSaysWhatFixesIt()
    {
        var pq = new SshEncryption("mlkem768x25519-sha256", "aes256-gcm@openssh.com", "ssh-ed25519");
        Assert.Equal("mlkem768x25519-sha256 · aes256-gcm", pq.Summary);
        Assert.Equal("Post-quantum.", pq.Explanation);

        var old = new SshEncryption("curve25519-sha256@libssh.org", "3des-cbc", "ssh-ed25519");
        Assert.Equal("curve25519-sha256 · 3des-cbc", old.Summary);
        Assert.StartsWith("Not post-quantum. Update the server to OpenSSH 9.0 or newer", old.Explanation);
        Assert.EndsWith("Also outdated: 3des-cbc.", old.Explanation);
    }

    [Fact]
    public void NotPostQuantum_WarnsOnceForTheApp_OutdatedOncePerConnection()
    {
        Assert.False(new SshEncryption("mlkem768x25519-sha256", "aes256-ctr", "ssh-ed25519").ShouldWarn(false, null));

        var standard = new SshEncryption("curve25519-sha256", "aes256-ctr", "ssh-ed25519");
        Assert.True(standard.ShouldWarn(false, null));
        Assert.False(standard.ShouldWarn(true, null));

        var outdated = new SshEncryption("curve25519-sha256", "3des-cbc", "ssh-ed25519");
        Assert.True(outdated.ShouldWarn(true, null));
        Assert.False(outdated.ShouldWarn(true, ["3des-cbc"]));

        var worse = new SshEncryption("diffie-hellman-group14-sha1", "3des-cbc", "ssh-ed25519");
        Assert.True(worse.ShouldWarn(true, ["3des-cbc"])); // a new outdated algorithm warns again
        Assert.False(outdated.ShouldWarn(true, worse.Outdated));

        Assert.True(new SshEncryption("mlkem768x25519-sha256", "aes256-ctr", "ssh-rsa").ShouldWarn(false, null));
    }

    [Fact]
    public void AcceptedWeakEncryption_IsKeptWithTheConnection_ForItsServerOnly()
    {
        var c = new Connection { Host = "old-switch", AcceptedWeakEncryption = ["3des-cbc"] };
        Assert.Equal(["3des-cbc"], c.Clone().AcceptedWeakEncryption!);

        var same = c.Clone();
        same.Name = "renamed";
        c.CopyFrom(same);
        Assert.Equal(["3des-cbc"], c.AcceptedWeakEncryption!);

        var moved = c.Clone();
        moved.Host = "other-switch";
        c.CopyFrom(moved);
        Assert.Null(c.AcceptedWeakEncryption);
    }
}

[Collection("ssh")]
public sealed class SshEncryptionSessionTests(TestSshServer server)
{
    private SshConnectOptions Options() => new()
    {
        Host = "127.0.0.1",
        Port = server.Port,
        Credential = new ResolvedCredential("test", "test", null, null),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    };

    [Fact]
    public async Task Terminal_AndFiles_ReportWhatWasNegotiated()
    {
        using var terminal = new SshTerminalSession(new AcceptAnyHostKeyVerifier());
        Assert.Null(terminal.Encryption);
        await terminal.ConnectAsync(Options(), 80, 24);
        using var files = await SftpSession.ConnectAsync(Options(), new AcceptAnyHostKeyVerifier());
        foreach (var e in new[] { terminal.Encryption!, files.Encryption })
        {
            Assert.Equal("curve25519-sha256", e.KeyExchange.Split('@')[0]);
            Assert.StartsWith("aes", e.Cipher);
            Assert.StartsWith("rsa-sha2", e.HostKey);
            Assert.Equal([SshEncryption.NotPostQuantum], e.Issues);
        }
    }
}
