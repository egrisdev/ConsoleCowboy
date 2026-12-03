using System.Security.AccessControl;
using System.Security.Principal;
using ConsoleCowboy.Core;

namespace ConsoleCowboy.Tests;

/// <summary>A data folder somebody else made, or put files in, before it was chosen.</summary>
public sealed class PrivateFolderOwnerTests : IDisposable
{
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private readonly string _dir = Directory.CreateTempSubdirectory("consolecowboy-owner-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(WellKnownSidType.BuiltinUsersSid, true)]
    [InlineData(WellKnownSidType.LocalSystemSid, false)]
    [InlineData(WellKnownSidType.BuiltinAdministratorsSid, false)]
    public void AnOwnerWhoIsSomeoneElse_CanChangeTheFolder(WellKnownSidType owner, bool others)
    {
        // An owner may always change the permissions, whatever they say.
        var security = new DirectorySecurity();
        security.SetOwner(new SecurityIdentifier(owner, null));
        security.AddAccessRule(new FileSystemAccessRule(Me, FileSystemRights.FullControl, AccessControlType.Allow));
        Assert.Equal(others, PrivateFolder.OthersCanWrite(security, Me));
    }

    [Fact]
    public void Secure_ClosesWhatIsOpenInsideThePrivateFolder()
    {
        var file = new FileInfo(Path.Combine(_dir, "known_hosts.json"));
        File.WriteAllText(file.FullName, "{}");
        var fileAcl = file.GetAccessControl();
        fileAcl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify, AccessControlType.Allow));
        file.SetAccessControl(fileAcl);
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "local"));
        var subAcl = sub.GetAccessControl();
        subAcl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        sub.SetAccessControl(subAcl);

        Assert.True(PrivateFolder.Secure(_dir));

        Assert.False(PrivateFolder.OthersCanWrite(file.GetAccessControl(), Me));
        Assert.False(PrivateFolder.OthersCanWrite(sub.GetAccessControl(), Me));
        Assert.Equal("{}", File.ReadAllText(file.FullName)); // still readable by this user
        Assert.False(PrivateFolder.Secure(_dir)); // once is enough
    }
}
