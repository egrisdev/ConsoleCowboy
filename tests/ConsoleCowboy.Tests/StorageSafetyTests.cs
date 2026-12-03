using System.Security.AccessControl;
using System.Security.Principal;
using ConsoleCowboy.Core.Credentials;
using ConsoleCowboy.Core.Models;
using ConsoleCowboy.Core.Ssh;
using ConsoleCowboy.Core.Storage;

namespace ConsoleCowboy.Tests;

/// <summary>Files that another program changed, locked, emptied or damaged.</summary>
public sealed class StorageSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("consolecowboy-storage-").FullName;
    private string FilePath => Path.Combine(_dir, "connections.json");
    private string KnownHostsPath => Path.Combine(_dir, "known_hosts.json");
    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private static readonly byte[] KeyId = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();
    private static readonly byte[] KeySecret = Enumerable.Range(0, 32).Select(i => (byte)(i * 7)).ToArray();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private ConnectionStore Load()
    {
        var store = new ConnectionStore(FilePath, new DpapiSecretProtector(), new DpapiSecretProtector("test-slots"));
        store.Load();
        return store;
    }

    private static SecurityKeyVault NewVault() =>
        SecurityKeyVault.Create(SecurityKeyVault.NewSalt(), KeyId, KeySecret, "k", new DpapiSecretProtector("test-slots"), out _);

    // ---- changed on disk since it was loaded ---------------------------------------------------

    [Fact]
    public void Save_RefusesToOverwriteAFileChangedSinceItWasLoaded()
    {
        var mine = Load();
        mine.Add(new Connection { Name = "a", Host = "a", Password = "pw" });
        var other = Load();
        other.EnableSecurityKey(NewVault());

        Assert.ThrowsAny<ConnectionStoreException>(() => mine.Add(new Connection { Name = "b", Host = "b" }));
        Assert.ThrowsAny<ConnectionStoreException>(mine.Save);

        Assert.True(Load().IsLocked); // the protection turned on elsewhere is still there
        Assert.Equal("a", Assert.Single(mine.Connections).Name); // and nothing half-added stays in memory
    }

    [Fact]
    public void Reload_AllowsSavingAgain()
    {
        var mine = Load();
        mine.Add(new Connection { Name = "a", Host = "a" });
        Load().Add(new Connection { Name = "elsewhere", Host = "e" });

        mine.Load();
        mine.Add(new Connection { Name = "b", Host = "b" });

        Assert.Equal(new[] { "a", "elsewhere", "b" }, Load().Connections.Select(c => c.Name));
    }

    [Fact]
    public void Save_FileDeletedSinceItWasLoaded_WritesItAgain()
    {
        var mine = Load();
        mine.Add(new Connection { Name = "a", Host = "a" });
        File.Delete(FilePath);

        mine.Add(new Connection { Name = "b", Host = "b" });

        Assert.Equal(2, Load().Connections.Count);
    }

    [Fact]
    public void Unlock_DoesNotUndoANewRecoveryKeyMadeElsewhere()
    {
        var first = Load();
        first.Add(new Connection { Name = "a", Host = "a", Password = "pw" });
        first.EnableSecurityKey(NewVault());
        var stale = Load();
        first.EnableSecurityKey(first.Vault!.Rekey([(KeyId, KeySecret)], out var newRecoveryKey));

        Assert.Equal(KeyUnlockResult.Unlocked, stale.Unlock(KeyId, KeySecret));

        Assert.True(Load().UnlockWithRecoveryKey(newRecoveryKey));
    }

    [Fact]
    public void ChangedFile_ReloadAgreed_KeepsBothChanges()
    {
        var mine = Load();
        mine.Add(new Connection { Name = "a", Host = "a", Password = "pw", Notes = "n" });
        mine.Add(new Connection { Name = "gone", Host = "g" });
        var other = Load();
        var theirs = other.Connections[0].Clone();
        theirs.Password = "changed-elsewhere";
        other.Update(theirs);
        other.Remove(other.Connections[1].Id);

        int asked = 0;
        mine.ConfirmReload = () => ++asked > 0;
        bool changed = false;
        mine.Changed += (_, _) => changed = true;
        var edited = mine.Connections[0].Clone();
        edited.Notes = "edited here";
        edited.Tags = new() { "t" };
        mine.Update(edited);
        mine.Add(new Connection { Name = "b", Host = "b" });

        Assert.Equal(1, asked);
        Assert.True(changed);
        var now = Load();
        Assert.Equal(new[] { "a", "b" }, now.Connections.Select(c => c.Name));
        Assert.Equal(("changed-elsewhere", "edited here"), (now.Connections[0].Password, now.Connections[0].Notes));
        Assert.Equal(new[] { "t" }, now.Connections[0].Tags);
    }

    [Fact]
    public void ChangedFile_ReloadDeclined_ChangesNothing()
    {
        var mine = Load();
        mine.Add(new Connection { Name = "a", Host = "a" });
        Load().Add(new Connection { Name = "elsewhere", Host = "e" });
        mine.ConfirmReload = () => false;
        var edited = mine.Connections[0].Clone();
        edited.Name = "renamed";

        Assert.Throws<ConnectionsChangedException>(() => mine.Update(edited));
        Assert.Throws<ConnectionsChangedException>(() => mine.Remove(edited.Id));

        Assert.Equal("a", Assert.Single(mine.Connections).Name);
        Assert.Equal(new[] { "a", "elsewhere" }, Load().Connections.Select(c => c.Name));
    }

    [Fact]
    public void ChangedFile_EditedConnectionRemovedElsewhere_IsNotSaved()
    {
        var mine = Load();
        mine.Add(new Connection { Name = "a", Host = "a" });
        var other = Load();
        other.Remove(other.Connections[0].Id);
        mine.ConfirmReload = () => true;

        Assert.Contains("removed", Assert.Throws<ConnectionStoreException>(() => mine.Update(mine.Connections[0].Clone())).Message);
        Assert.Empty(Load().Connections);
    }

    [Fact]
    public void ChangedFile_EditMadeWhileLocked_KeepsTheSavedPassword_WhenTheKeyWasTurnedOffElsewhere()
    {
        var first = Load();
        first.Add(new Connection { Name = "a", Host = "a", Password = "pw" });
        first.EnableSecurityKey(NewVault());
        var locked = Load();
        first.DisableSecurityKey();
        locked.ConfirmReload = () => true;

        var edited = locked.Connections[0].Clone(); // the password is out of memory here
        edited.Name = "renamed";
        locked.Update(edited);

        Assert.Equal(("renamed", "pw"), (Load().Connections[0].Name, Load().Connections[0].Password));
    }

    [Fact]
    public void ChangedFile_PasswordRemovedByTheEdit_IsRemoved_EvenIfItIsLockedNow()
    {
        var mine = Load();
        mine.Add(new Connection { Name = "a", Host = "a", Password = "pw" });
        Load().EnableSecurityKey(NewVault());
        mine.ConfirmReload = () => true;

        var edited = mine.Connections[0].Clone();
        edited.Password = null;
        mine.Update(edited);

        Assert.DoesNotContain("\"password\"", File.ReadAllText(FilePath));
        Assert.True(Load().IsLocked);
    }

    [Fact]
    public void ChangedFile_KeyChangeIsNotSaved_AndNotKeptInMemory()
    {
        var mine = Load();
        mine.EnableSecurityKey(NewVault());
        Load().Add(new Connection { Name = "elsewhere", Host = "e" });

        mine.Vault!.AddKey(KeyId.Select(b => (byte)(b + 1)).ToArray(), KeySecret, "second");
        Assert.Throws<ConnectionsChangedException>(mine.SaveSecurityKeyChanges);

        Assert.Single(mine.Vault!.Header.Keys);
        Assert.True(mine.Vault.IsUnlocked);
        Assert.Equal("elsewhere", Assert.Single(mine.Connections).Name);
    }

    // ---- unreadable, empty or damaged ----------------------------------------------------------

    [Fact]
    public void Load_SaysWhetherTheFileIsBrokenOrJustUnreadable()
    {
        File.WriteAllText(FilePath, "{ not json");
        Assert.True(Assert.Throws<ConnectionStoreException>(() => Load()).FileIsBroken);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(Assert.Throws<ConnectionStoreException>(() => Load()).FileIsBroken);
    }

    [Fact]
    public void Quarantine_ThenSave_StartsANewFile()
    {
        File.WriteAllText(FilePath, "");
        var store = new ConnectionStore(FilePath);
        Assert.Throws<ConnectionStoreException>(store.Load);
        var backup = store.QuarantineCorruptFile();
        store.Add(new Connection { Name = "a", Host = "a" });

        Assert.True(File.Exists(backup));
        Assert.Single(Load().Connections);
    }

    [Fact]
    public void KnownHosts_LockedFile_IsNotTakenForAnEmptyOne()
    {
        new KnownHostsStore(KnownHostsPath).Trust("h", 22, "ssh-rsa", "r");
        using (new FileStream(KnownHostsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => new KnownHostsStore(KnownHostsPath));
    }

    [Fact]
    public void OldRecoveryKey_StillOpensOlderCopies_ButNotTheNewFile()
    {
        var store = Load();
        store.Add(new Connection { Name = "a", Host = "a", Password = "pw" });
        store.EnableSecurityKey(SecurityKeyVault.Create(SecurityKeyVault.NewSalt(), KeyId, KeySecret, "k", new DpapiSecretProtector("test-slots"), out var oldKey));
        var backup = Path.Combine(_dir, "backup.json");
        File.Copy(FilePath, backup);
        store.EnableSecurityKey(store.Vault!.Rekey([(KeyId, KeySecret)], out _));

        Assert.False(Load().UnlockWithRecoveryKey(oldKey));
        var old = new ConnectionStore(backup, new DpapiSecretProtector(), new DpapiSecretProtector("test-slots"));
        old.Load();
        Assert.True(old.UnlockWithRecoveryKey(oldKey)); // which is why the dialog says to delete old copies
        Assert.Equal("pw", old.Connections[0].Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n")]
    public void Load_BlankFile_IsBroken_NotAnEmptyList(string content)
    {
        File.WriteAllText(FilePath, content);
        Assert.ThrowsAny<ConnectionStoreException>(() => Load());
    }

    [Fact]
    public void Load_FileThisUserMayNotRead_SaysSo()
    {
        File.WriteAllText(FilePath, "{}");
        var file = new FileInfo(FilePath);
        var acl = file.GetAccessControl();
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        file.SetAccessControl(acl);
        try
        {
            Assert.ThrowsAny<ConnectionStoreException>(() => Load());
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            file.SetAccessControl(acl);
        }
    }

    [Theory]
    [InlineData("""{"keys":null}""")]
    [InlineData("""{"keys":[null],"salt":null,"check":null,"recovery":null}""")]
    [InlineData("""{"keys":[{"name":null,"credentialId":null,"dataKey":null}]}""")]
    [InlineData("""{"keys":[{"credentialId":"not base64!","dataKey":"AAAA"}]}""")]
    public void Load_DamagedSecurityKey_StillOffersTheRecoveryKey(string securityKey)
    {
        File.WriteAllText(FilePath, $$"""{"securityKey":{{securityKey}},"connections":[{"host":"h","password":"sk:AAAA"}]}""");
        foreach (var slots in new ISecretProtector?[] { null, new DpapiSecretProtector("test-slots") })
        {
            var store = new ConnectionStore(FilePath, keySlotProtector: slots);
            store.Load();

            Assert.True(store.IsLocked);
            Assert.Empty(store.Vault!.UsableCredentialIds);
            Assert.False(store.UnlockWithRecoveryKey("AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA"));
            store.Add(new Connection { Host = "x" });
            Assert.Contains("sk:AAAA", File.ReadAllText(FilePath));
        }
    }

    [Fact]
    public void SealedSecret_WithoutASecurityKeyInTheFile_IsNeverUsedAsAPassword()
    {
        File.WriteAllText(FilePath, """{"connections":[{"host":"h","password":"sk:AAAA"}]}""");
        var store = Load();

        Assert.Null(store.Connections[0].Password);
        Assert.Equal(1, store.UnreadableSecretCount);
        store.Add(new Connection { Host = "x" });
        Assert.Contains("\"password\": \"sk:AAAA\"", File.ReadAllText(FilePath)); // kept as it was
    }

    [Fact]
    public void KnownHosts_KeysDifferingOnlyInCase_AndNulls_Load()
    {
        File.WriteAllText(KnownHostsPath,
            """{"[H]:22":[{"keyType":"ssh-rsa","fingerprint":"r"}],"[h]:22":[null,{"keyType":"ssh-ed25519","fingerprint":"e"}],"[n]:22":null}""");
        var store = new KnownHostsStore(KnownHostsPath);

        Assert.Equal(HostKeyStatus.Trusted, store.Check("h", 22, "ssh-rsa", "r").Status);
        Assert.Equal(HostKeyStatus.Trusted, store.Check("H", 22, "ssh-ed25519", "e").Status);
        Assert.Equal(HostKeyStatus.Unknown, store.Check("n", 22, "ssh-rsa", "r").Status);
    }

    [Fact]
    public void KnownHosts_Damaged_IsCopiedAsideOnlyWhenItIsAboutToBeReplaced()
    {
        File.WriteAllText(KnownHostsPath, "{ not json");
        var store = new KnownHostsStore(KnownHostsPath);
        Assert.False(File.Exists(KnownHostsPath + ".corrupt")); // a start that stops here writes nothing

        store.Trust("h", 22, "ssh-rsa", "r");

        Assert.Equal("{ not json", File.ReadAllText(KnownHostsPath + ".corrupt"));
        Assert.Equal(HostKeyStatus.Trusted, new KnownHostsStore(KnownHostsPath).Check("h", 22, "ssh-rsa", "r").Status);
    }

    // ---- settings ------------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"windowWidth":1e999,"windowHeight":-1e999,"windowLeft":1e999,"windowTop":-1e999,"sidebarWidth":1e999,"filesPanelShare":1e999}""")]
    [InlineData("""{"windowWidth":1e300,"windowHeight":1e300,"windowLeft":1e300,"windowTop":1e300,"sidebarWidth":1e300,"filesPanelShare":-5}""")]
    [InlineData("""{"collapsedTags":null,"terminalFontFamily":null,"terminalFontSize":2000000000}""")]
    [InlineData("""{"collapsedTags":[null]}""")]
    public void Settings_BadHandEdits_LoadAsUsableValues(string json)
    {
        File.WriteAllText(SettingsPath, json);
        var s = SettingsStore.Load(SettingsPath);

        Assert.InRange(s.WindowWidth, 1, 32000);
        Assert.InRange(s.WindowHeight, 1, 32000);
        Assert.InRange(s.WindowLeft ?? 0, -32000, 32000);
        Assert.InRange(s.WindowTop ?? 0, -32000, 32000);
        Assert.InRange(s.SidebarWidth, 1, 32000);
        Assert.InRange(s.FilesPanelShare, 0.15, 0.7);
        Assert.InRange(s.TerminalFontSize, 6, 40);
        Assert.NotEmpty(s.TerminalFontFamily);
        Assert.DoesNotContain(null, s.CollapsedTags);
    }

    [Fact]
    public void Settings_GoodValues_AreKept()
    {
        SettingsStore.Save(SettingsPath, new AppSettings
        {
            WindowLeft = -1900, WindowTop = 10, WindowWidth = 900, WindowHeight = 700, SidebarWidth = 333, FilesPanelShare = 0.4,
            TerminalFontSize = 18, TerminalFontFamily = "Consolas", CollapsedTags = { "a" }, LockWhenWindowsLocks = true,
        });
        var s = SettingsStore.Load(SettingsPath);
        Assert.Equal((-1900, 10, 900, 700, 333, 0.4, 18, "Consolas", true),
            (s.WindowLeft, s.WindowTop, s.WindowWidth, s.WindowHeight, s.SidebarWidth, s.FilesPanelShare, s.TerminalFontSize, s.TerminalFontFamily, s.LockWhenWindowsLocks));
        Assert.Equal(new[] { "a" }, s.CollapsedTags);
    }
}
