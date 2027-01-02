using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Verba;

internal static class PrivateFiles
{
    internal static string Root=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
        Environment.SpecialFolderOption.DoNotVerify),"Verba.PrivateExports");
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint mode,uint flags,nint template);

    internal static void NoLinks(string path)
    {
        for(DirectoryInfo? item=new(path);item!=null;item=item.Parent)
            if((item.Attributes&FileAttributes.ReparsePoint)!=0) throw new UnauthorizedAccessException();
    }
    static SafeFileHandle SecureRoot()
    {
        string root=Root;
        if(!Path.IsPathFullyQualified(root) || new DriveInfo(Path.GetPathRoot(root)!).DriveType!=DriveType.Fixed)
            throw new UnauthorizedAccessException();
        NoLinks(Path.GetDirectoryName(root)!);
        using var current=WindowsIdentity.GetCurrent();
        var user=current.User!;
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.SetOwner(user);
        acl.AddAccessRule(new(user,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,
            PropagationFlags.None,AccessControlType.Allow));
        var dir=new DirectoryInfo(root);
        if(!dir.Exists) dir.Create(acl);
        // Open the directory itself without following a junction. Deny rename/delete during publication.
        var handle=CreateFileW(root,0x80,3,0,3,0x02200000,0);
        try {
            if(handle.IsInvalid) throw new UnauthorizedAccessException();
            NoLinks(root);
            var actual=dir.GetAccessControl();
            var rules=actual.GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            if(!user.Equals(actual.GetOwner(typeof(SecurityIdentifier))) || !actual.AreAccessRulesProtected ||
                rules.Length!=1 || !rules[0].IdentityReference.Equals(user) || rules[0].AccessControlType!=AccessControlType.Allow ||
                rules[0].InheritanceFlags!=(InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit) ||
                rules[0].PropagationFlags!=PropagationFlags.None || rules[0].FileSystemRights!=FileSystemRights.FullControl)
                throw new UnauthorizedAccessException();
            return handle;
        } catch {handle.Dispose();throw;}
    }
    internal static Receipt Save(Transcript doc,ExportInfo grant)
    {
        if(grant.SessionId!=doc.SessionId || grant.RequestId==Guid.Empty || grant.Format is not ("md" or "json"))
            throw new ArgumentException();
        byte[] data=doc.Render(grant.Format,DateTimeOffset.UtcNow);
        try {
            using var root=SecureRoot();
            var target=Path.Combine(Root,$"{doc.SessionId:N}-{grant.RequestId:N}.{grant.Format}");
            var temp=Path.Combine(Root,$".{Guid.NewGuid():N}.tmp");
            bool created=false;
            try {
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None)){
                    created=true;
                    output.Write(data);
                    output.Flush(true);
                    output.Position=0;
                    if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(output),SHA256.HashData(data)))
                        throw new IOException();
                }
                var receipt=new Receipt(doc.SessionId,grant.RequestId,grant.Format,target,
                    Convert.ToHexString(SHA256.HashData(data)),data.Length);
                File.Move(temp,target,false);
                created=false;
                return receipt;
            } finally {if(created) File.Delete(temp);}
        } finally {CryptographicOperations.ZeroMemory(data);}
    }
}

