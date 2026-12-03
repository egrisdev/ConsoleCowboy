using System.Diagnostics;
using System.Text;
using ConsoleCowboy.Core.Credentials;
using ConsoleCowboy.Core.Ssh;

namespace ConsoleCowboy.Tests;

/// <summary>The scripts Console Cowboy runs on a server, for real, in a shell, against a pretend /etc/ssh.</summary>
public sealed class SessionsLockDownScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "consolecowboy-box-" + Guid.NewGuid().ToString("N"));
    private readonly string _key = SshKeys.CreateEd25519("Console Cowboy test").PublicKey;

    public SessionsLockDownScriptTests()
    {
        foreach (var dir in new[] { "etc/ssh/sshd_config.d", "run", "bin", "home/.ssh" }) Directory.CreateDirectory(Path.Combine(_root, dir));
        File.WriteAllText(Path.Combine(_root, "etc/ssh/sshd_config"), "Include /etc/ssh/sshd_config.d/*.conf\n");
        Stub("sshd", "exit 0");
        Stub("systemctl", "exit 0");
        // Like sudo -S -p '' sh -c …: the password is the first line on stdin.
        Stub("sudo", "read -r p; [ \"$p\" = test ] || { echo 'Sorry, try again.' >&2; exit 1; }; shift 3; AS_ROOT=1 exec \"$@\"");
        Stub("id", "echo ${AS_ROOT:+0}${AS_ROOT:-1000} | cut -c1-4");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string? Bash() =>
        new[] { @"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files (x86)\Git\bin\bash.exe", "/bin/bash" }.FirstOrDefault(File.Exists);

    private string UnixRoot => _root.Replace('\\', '/');

    private string DropIn => Path.Combine(_root, "etc/ssh/sshd_config.d/00-simplessh-keys-only.conf");

    private string AuthorizedKeys => Path.Combine(_root, "home/.ssh/authorized_keys");

    private void Stub(string name, string body) => File.WriteAllText(Path.Combine(_root, "bin", name), "#!/bin/sh\n" + body + "\n");

    /// <summary>Points a script (and the scripts packed inside it) at the pretend box.</summary>
    private string Here(string script) => script.Replace("/etc/ssh", UnixRoot + "/etc/ssh").Replace("/run/sshd", UnixRoot + "/run/sshd");

    private (int Code, string Output) Run(string script, string input = "", string before = "", string shell = "sh")
    {
        var file = Path.Combine(_root, "script.sh");
        File.WriteAllText(file, before + script + "\n");
        var psi = new ProcessStartInfo(Bash()!)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"cd '{UnixRoot}' && export HOME=\"$PWD/home\" PATH=\"$PWD/bin:$PATH\" && {shell} ./script.sh");
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(input);
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(30_000));
        return (p.ExitCode, output);
    }

    [Fact]
    public void LockDown_PutsItsFileInPlace()
    {
        if (Bash() is null) return;
        var (code, output) = Run(Here(KeyLoginSetup.LockDownRootScript()));
        Assert.True(code == 0, output);
        Assert.Equal(LockDownStatus.Locked, KeyLoginSetup.Classify(new CommandResult(code, output, "")));
        Assert.Contains("\nPasswordAuthentication no\n", File.ReadAllText(DropIn));
    }

    [Fact]
    public void LockDown_TakesItsFileAwayAgain_WhenSshCantBeRestarted()
    {
        if (Bash() is null) return;
        Stub("systemctl", "echo \"Failed to restart $2.service: Unit not found.\" >&2; exit 5");
        var (code, output) = Run(Here(KeyLoginSetup.LockDownRootScript()));
        Assert.NotEqual(0, code);
        Assert.False(File.Exists(DropIn), "the drop-in would turn passwords off at the next restart or reboot\n" + output);
        Assert.NotEqual(LockDownStatus.Locked, KeyLoginSetup.Classify(new CommandResult(code, output, "")));
    }

    [Fact]
    public void LockDown_TakesItsFileAwayAgain_WhenItIsCutShort()
    {
        if (Bash() is null) return;
        Stub("sshd", "sleep 2"); // checking the settings: the file is already in place
        File.WriteAllText(Path.Combine(_root, "lock.sh"), Here(KeyLoginSetup.LockDownRootScript()));
        var (_, output) = Run("sh ./lock.sh & p=$!; sleep 1; ls etc/ssh/sshd_config.d; kill -TERM $p; wait $p; echo ended $?");
        Assert.Contains("00-simplessh-keys-only.conf", output); // it was there when the script was stopped
        Assert.DoesNotContain("SIMPLESSH-LOCKED", output);
        Assert.False(File.Exists(DropIn), output);
    }

    [Fact]
    public void LockDown_RejectedSetting_LeavesNothingBehind()
    {
        if (Bash() is null) return;
        Stub("sshd", "echo 'Bad configuration option' >&2; exit 255");
        var (code, output) = Run(Here(KeyLoginSetup.LockDownRootScript()));
        Assert.Equal(LockDownStatus.ConfigRejected, KeyLoginSetup.Classify(new CommandResult(code, output, "")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "etc/ssh/sshd_config.d")));
    }

    [Theory]
    [InlineData("sshd", "sleep 1; exit 255")]
    [InlineData("systemctl", "sleep 1; exit 5")]
    public void LockDown_TakesItsFileAwayAgain_WhenTheClientIsGone(string failing, string how)
    {
        if (Bash() is null) return;
        // Debian's and Ubuntu's sh is dash, which a write to a closed pipe ends without its EXIT trap.
        if (Run("command -v dash").Code != 0) return;
        Stub(failing, how);
        File.WriteAllText(Path.Combine(_root, "lock.sh"), Here(KeyLoginSetup.LockDownRootScript()));
        var (_, output) = Run("{ dash ./lock.sh; echo $? > ended; } 2>/dev/null | :; cat ended");
        Assert.False(File.Exists(DropIn), output);
    }

    [Theory]
    [InlineData("cat", "exit 1")]
    [InlineData("chmod", "exit 1")]
    [InlineData("systemctl", "exit 5")]
    public void LockDown_KeepsAnEarlierLock_WhenItFails(string failing, string how)
    {
        if (Bash() is null) return;
        File.WriteAllText(DropIn, "# earlier\nPasswordAuthentication no\n");
        Stub(failing, how);
        var (code, output) = Run(Here(KeyLoginSetup.LockDownRootScript()));
        Assert.True(code != 0, output);
        Assert.StartsWith("# earlier", File.ReadAllText(DropIn));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(DropIn)!));
    }

    [Fact]
    public void LockDown_Again_LeavesOneFile()
    {
        if (Bash() is null) return;
        for (int i = 0; i < 2; i++) Assert.Equal(0, Run(Here(KeyLoginSetup.LockDownRootScript())).Code);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(DropIn)!));
    }

    [Fact]
    public void Undo_IsReported_OnlyOnceSshWasRestarted()
    {
        if (Bash() is null) return;
        File.WriteAllText(DropIn, "PasswordAuthentication no\n");
        Stub("systemctl", "echo \"Failed to restart $2.service: Unit not found.\" >&2; exit 5");
        var (code, output) = Run(Here(KeyLoginSetup.UndoRootScript()));
        Assert.DoesNotContain("SIMPLESSH-UNLOCKED", output);
        Assert.NotEqual(0, code);

        Stub("systemctl", "exit 0");
        (code, output) = Run(Here(KeyLoginSetup.UndoRootScript())); // again, with the file already gone
        Assert.Equal(0, code);
        Assert.Contains("SIMPLESSH-UNLOCKED", output);
    }

    /// <summary>As on RHEL and Fedora, where only root may look inside sshd_config.d (0700).</summary>
    private const string OnlyRootMayLook =
        "[() { case \"$1$2\" in '!-x'|'!-e') return 0;; -x*|-e*) return 1;; *) builtin [ \"$@\";; esac; }\n"; // root's part runs in a shell of its own

    private string EnablePasswords()
    {
        // The root part is packed in base64, so point it at the pretend box before it's packed.
        var root = KeyLoginSetup.EnablePasswordsScript();
        var packed = System.Text.RegularExpressions.Regex.Match(root, "echo ([A-Za-z0-9+/=]{40,}) \\| base64 -d").Groups[1].Value;
        var inner = Here(Encoding.UTF8.GetString(Convert.FromBase64String(packed)));
        return Here(root.Replace(packed, Convert.ToBase64String(Encoding.UTF8.GetBytes(inner))));
    }

    [Fact]
    public void EnablePasswords_AsksRoot_WhenOnlyRootMayLook()
    {
        if (Bash() is null) return;
        File.WriteAllText(DropIn, "PasswordAuthentication no\n");
        var (code, output) = Run(EnablePasswords(), "test\n", OnlyRootMayLook, shell: "bash");
        Assert.True(code == 0, output);
        Assert.Contains("SIMPLESSH-UNLOCKED", output);
        Assert.DoesNotContain("SIMPLESSH-NOT-LOCKED", output);
        Assert.False(File.Exists(DropIn));
    }

    [Fact]
    public void EnablePasswords_DoesNotRestartSsh_WhenRootFindsNothing()
    {
        if (Bash() is null) return;
        Stub("systemctl", "echo RESTARTED");
        var (code, output) = Run(EnablePasswords(), "test\n", OnlyRootMayLook, shell: "bash");
        Assert.True(code == 0, output);
        Assert.Contains("SIMPLESSH-NOT-LOCKED", output);
        Assert.DoesNotContain("RESTARTED", output);
        Assert.DoesNotContain("SIMPLESSH-UNLOCKED", output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // no sshd_config.d at all (older systems)
    public void EnablePasswords_NeedsNoSudo_WhenAnyoneCanSeeThereIsNothingToDo(bool hasFolder)
    {
        if (Bash() is null) return;
        if (!hasFolder) Directory.Delete(Path.Combine(_root, "etc/ssh/sshd_config.d"));
        Stub("sudo", "echo SUDO USED");
        var (code, output) = Run(EnablePasswords());
        Assert.Equal(0, code);
        Assert.Contains("SIMPLESSH-NOT-LOCKED", output);
        Assert.DoesNotContain("SUDO USED", output);
    }

    private void WriteManyKeys()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 400; i++) sb.Append($"ssh-rsa AAAAotherkey{i}{new string('x', 200)} user{i}\n");
        File.WriteAllText(AuthorizedKeys, sb + _key + "\n");
    }

    [Theory]
    [InlineData(2)] // grep notices the full disk
    [InlineData(0)] // the write is cut short without an error (a quota noticed late)
    public void RemoveKey_KeepsTheFile_WhenItsReplacementCantBeWrittenInFull(int exit)
    {
        if (Bash() is null) return;
        WriteManyKeys();
        var before = File.ReadAllText(AuthorizedKeys);
        // The copy into the new file gets 4 KB; the check after it reads everything.
        Stub("grep", "case \"$1\" in -vF) if [ -e cut ]; then exec /usr/bin/grep \"$@\"; fi; touch cut; /usr/bin/grep \"$@\" | head -c 4096; exit " + exit +
                     ";; *) exec /usr/bin/grep \"$@\";; esac");
        var (code, output) = Run(KeyLoginSetup.RemoveKeyScript(_key));
        Assert.Equal(before, File.ReadAllText(AuthorizedKeys));
        Assert.NotEqual(0, code);
        Assert.DoesNotContain("SIMPLESSH-KEY-REMOVED", output);
        Assert.Equal([AuthorizedKeys.Replace('/', '\\')], Directory.GetFiles(Path.Combine(_root, "home", ".ssh")).Select(f => f.Replace('/', '\\'))); // no leftovers
    }

    [Fact]
    public void RemoveKey_KeepsKeysWithCommentsThatArentUtf8()
    {
        if (Bash() is null) return;
        var other = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOtherOtherOtherOtherOtherOtherOtherOtherOth J\u00fcrgen\n";
        File.WriteAllBytes(AuthorizedKeys, System.Text.Encoding.Latin1.GetBytes(other + _key + "\n"));
        var (code, output) = Run(KeyLoginSetup.RemoveKeyScript(_key), before: "export LC_ALL=C.UTF-8\n");
        Assert.True(code == 0, output);
        Assert.Equal(System.Text.Encoding.Latin1.GetBytes(other), File.ReadAllBytes(AuthorizedKeys));
    }

    [Fact]
    public void RemoveKey_TheOnlyKey_LeavesAnEmptyFile()
    {
        if (Bash() is null) return;
        File.WriteAllText(AuthorizedKeys, _key + "\n");
        var (code, output) = Run(KeyLoginSetup.RemoveKeyScript(_key));
        Assert.True(code == 0, output);
        Assert.Equal("", File.ReadAllText(AuthorizedKeys));
    }

    [Fact]
    public void ManualCommand_WritesTheKeyAsIs_InShellsWhoseEchoExpandsBackslashes()
    {
        if (Bash() is null) return;
        var key = _key.Replace("Console Cowboy test", @"DOMAIN\new\table");
        var (code, output) = Run(KeyLoginSetup.ManualInstallCommand(key), shell: "bash -O xpg_echo"); // as dash does
        Assert.True(code == 0, output);
        Assert.Equal(key + "\n", File.ReadAllText(AuthorizedKeys));
    }
}

[Collection("ssh")]
public sealed class SessionsLockDownTests
{
    private readonly TestSshServer _server;
    private readonly AcceptAnyHostKeyVerifier _any = new();
    private readonly SshKeyPair _pair = SshKeys.CreateEd25519("Console Cowboy test");

    public SessionsLockDownTests(TestSshServer server) => _server = server;

    private SshConnectOptions Login(string? password = "test", string? key = null, string user = "linux") => new()
    {
        Host = "127.0.0.1",
        Port = _server.Port,
        Credential = new ResolvedCredential(user, password, null, null, key),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    };

    private SshConnectOptions KeyOnly => Login(password: null, key: _pair.PrivateKey);

    private async Task ResetAndInstallKey(string options)
    {
        await Reset(options);
        await KeyLoginSetup.InstallKeyAsync(Login(), _any, _pair.PublicKey);
    }

    private async Task Reset(string options = "")
    {
        var result = await SshCommandRunner.RunAsync(Login(user: "test"), _any, "reset-linux-box " + options, TimeSpan.FromSeconds(10));
        Assert.Contains("reset", result.Output);
    }

    private async Task<bool> PasswordWorks()
    {
        try
        {
            await SshCommandRunner.RunAsync(Login(), _any, "echo hi", TimeSpan.FromSeconds(10));
            return true;
        }
        catch (SshSessionException ex) when (SshConnector.IsAuthenticationFailure(ex))
        {
            return false;
        }
    }

    [Fact]
    public async Task ConnectionLostAfterTheChange_IsReportedAsUnverified_SoItCanBeUndone()
    {
        await ResetAndInstallKey("drop-on-lock");
        try
        {
            var result = await KeyLoginSetup.LockDownAsync(KeyOnly, "test", _any);
            Assert.False(await PasswordWorks());
            Assert.Equal(LockDownStatus.Unverified, result.Status);
            Assert.True(result.Applied);

            Assert.Equal(LockDownStatus.Undone, (await KeyLoginSetup.UndoAsync(KeyOnly, "test", _any)).Status);
            Assert.True(await PasswordWorks());
        }
        finally
        {
            await Reset();
        }
    }

    [Fact]
    public async Task FailedUndo_IsNotReportedAsRolledBack()
    {
        await ResetAndInstallKey("break-keys fail-undo");
        try
        {
            var result = await KeyLoginSetup.LockDownAsync(KeyOnly, "test", _any);
            Assert.False(await PasswordWorks()); // passwords are off and the key doesn't work: say so
            Assert.Equal(LockDownStatus.Unverified, result.Status);
            Assert.Contains("Failed to restart", result.Output);
            Assert.Contains(KeyLoginSetup.UndoHint, result.Output);
        }
        finally
        {
            await Reset();
        }
    }

    [Fact]
    public async Task SudoPasswordThatIsntTheLoginPassword_DoesNotCountAsARefusedLogin()
    {
        await ResetAndInstallKey("override-lock sudo-password");
        try
        {
            var result = await KeyLoginSetup.LockDownAsync(KeyOnly, "sudo-test", _any);
            Assert.True(await PasswordWorks());
            Assert.Equal(LockDownStatus.PasswordStillAccepted, result.Status);
        }
        finally
        {
            await Reset();
        }
    }

    [Fact]
    public async Task CommandThatEndsWithoutReadingItsInput_StillGivesItsAnswer()
    {
        // As when the script finds nothing to do, and never asks sudo, while the password is still on its way.
        // A race, so many times over, with more to do than there are processors.
        await Task.WhenAll(Enumerable.Range(0, Environment.ProcessorCount * 2).Select(async _ =>
        {
            using var connection = await SshConnector.ConnectAsync(Login(user: "test"), _any, info => new Renci.SshNet.SshClient(info));
            for (int i = 0; i < 40; i++)
            {
                var result = await KeyLoginSetup.RunAsync(connection.Client, "echo hi", "a password\n", default);
                Assert.Equal("hi\n", result.Output);
            }
        }));
    }

    [Fact]
    public async Task LockedServer_IsProvenWithoutALoginPassword()
    {
        await ResetAndInstallKey("sudo-password");
        try
        {
            var result = await KeyLoginSetup.LockDownAsync(KeyOnly, "sudo-test", _any);
            Assert.Equal(LockDownStatus.Locked, result.Status);
            Assert.False(await PasswordWorks());
        }
        finally
        {
            await Reset();
        }
    }
}
