using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Verba;

internal enum StartupStatus { Off, Enabled, Stale, Foreign, Unavailable }
internal readonly record struct StartupInspection(StartupStatus Status,string? TargetPath=null,string? Arguments=null,string? Detail=null);

// Per-user Windows Startup folder .lnk manager (NO registry, NO scheduled task, NO service, NO elevation).
// Creates, repairs, or removes ONLY a Verba-owned Startup\Verba.lnk targeting exact portable Verba.exe --tray.
internal static class StartupLink {
    internal const string LinkName="Verba.lnk";
    internal const string LaunchArg="--tray";
    internal const string OwnershipMarker="[verba.startup.v1]";
    internal const string DescriptionText="Verba Desktop Companion (start in tray) "+OwnershipMarker;

    internal static string DefaultStartupDir=>Environment.GetFolderPath(Environment.SpecialFolder.Startup);
    internal static string? CurrentPortableExe(){
        string? exe=Environment.ProcessPath;
        if(string.IsNullOrWhiteSpace(exe))return null;
        return IsEligibleExe(exe)?Path.GetFullPath(exe):null;
    }

    internal static bool IsEligibleExe(string? exePath){
        if(string.IsNullOrWhiteSpace(exePath) || !Path.IsPathFullyQualified(exePath))return false;
        try{
            string full=Path.GetFullPath(exePath);
            if(!Path.GetFileName(full).Equals("Verba.exe",StringComparison.OrdinalIgnoreCase))return false;
            var info=new FileInfo(full);
            if(!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))return false;
            return !HasReparseAncestor(info.DirectoryName);
        }catch{return false;}
    }

    static bool HasReparseAncestor(string? dir){
        if(string.IsNullOrWhiteSpace(dir))return true;
        for(DirectoryInfo? d=new(dir);d!=null;d=d.Parent)
            if(!d.Exists || d.Attributes.HasFlag(FileAttributes.ReparsePoint))return true;
        return false;
    }

    static bool TryValidateFolder(string? folder,out string fullFolder){
        fullFolder="";
        if(string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))return false;
        try{
            fullFolder=Path.GetFullPath(folder);
            return !HasReparseAncestor(fullFolder);
        }catch{return false;}
    }

    static bool IsOwnedDescription(string? desc)=>
        desc!=null && desc.Contains(OwnershipMarker,StringComparison.Ordinal);

    internal static StartupInspection Inspect(string? startupDir,string? expectedExe){
        if(!TryValidateFolder(startupDir,out string dir))
            return new(StartupStatus.Unavailable,Detail:"Startup folder is unavailable.");
        bool exeOk=IsEligibleExe(expectedExe);
        string linkPath=Path.Combine(dir,LinkName);
        if(!File.Exists(linkPath) && !Directory.Exists(linkPath)){
            return exeOk
                ? new(StartupStatus.Off)
                : new(StartupStatus.Unavailable,Detail:"Available when running portable Verba.exe directly.");
        }
        try{
            var attrs=File.GetAttributes(linkPath);
            if((attrs & (FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                return new(StartupStatus.Foreign,Detail:"Startup\\Verba.lnk is a directory or link not owned by Verba.");
            if(!TryReadLink(linkPath,out string target,out string args,out string workDir,out string desc))
                return new(StartupStatus.Foreign,Detail:"Startup\\Verba.lnk is not a valid Verba shortcut and will not be modified.");
            if(!IsOwnedDescription(desc))
                return new(StartupStatus.Foreign,target,args,"Startup\\Verba.lnk is not owned by Verba and will not be modified.");
            if(!exeOk)
                return new(StartupStatus.Stale,target,args,"Managed Verba startup shortcut exists, but current run is not portable Verba.exe.");
            string expectedFull=Path.GetFullPath(expectedExe!);
            string expectedDir=Path.GetDirectoryName(expectedFull)??"";
            bool targetMatch=!string.IsNullOrWhiteSpace(target) &&
                Path.IsPathFullyQualified(target) &&
                string.Equals(Path.GetFullPath(target),expectedFull,StringComparison.OrdinalIgnoreCase) &&
                File.Exists(expectedFull);
            bool argsMatch=string.Equals(args.Trim(),LaunchArg,StringComparison.Ordinal);
            bool wdMatch=!string.IsNullOrWhiteSpace(workDir) &&
                Path.IsPathFullyQualified(workDir) &&
                string.Equals(Path.GetFullPath(workDir).TrimEnd('\\'),expectedDir.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase);
            return targetMatch && argsMatch && wdMatch
                ? new(StartupStatus.Enabled,target,args)
                : new(StartupStatus.Stale,target,args,"Startup shortcut points to a moved or outdated Verba location.");
        }catch{
            return new(StartupStatus.Foreign,Detail:"Startup\\Verba.lnk could not be read and will not be modified.");
        }
    }

    internal static bool Enable(string? startupDir,string? exePath,out string error){
        error="";
        if(!IsEligibleExe(exePath)){error="Start with Windows requires running portable Verba.exe directly.";return false;}
        if(!TryValidateFolder(startupDir,out string dir)){error="Per-user Startup folder is unavailable.";return false;}
        var current=Inspect(dir,exePath);
        if(current.Status==StartupStatus.Foreign){error=current.Detail??"Existing Startup\\Verba.lnk is not owned by Verba.";return false;}
        if(current.Status==StartupStatus.Unavailable){error=current.Detail??"Startup unavailable.";return false;}

        string fullExe=Path.GetFullPath(exePath!);
        string workDir=Path.GetDirectoryName(fullExe)!;
        string targetPath=Path.Combine(dir,LinkName);
        string tempPath=Path.Combine(dir,"Verba."+Guid.NewGuid().ToString("N")+".lnk.tmp");
        try{
            WriteLink(tempPath,fullExe,LaunchArg,workDir,DescriptionText);
            // Re-check right before replace: never overwrite a foreign file or reparse point.
            if(File.Exists(targetPath)){
                var again=Inspect(dir,exePath);
                if(again.Status is not (StartupStatus.Enabled or StartupStatus.Stale)){
                    error="Startup\\Verba.lnk changed and is not owned by Verba.";
                    return false;
                }
                File.Move(tempPath,targetPath,true);
            }else{
                File.Move(tempPath,targetPath,false);
            }
            return Inspect(dir,exePath).Status==StartupStatus.Enabled;
        }catch{
            error="Could not create per-user Startup shortcut.";
            return false;
        }finally{
            if(File.Exists(tempPath)) try{File.Delete(tempPath);}catch{}
        }
    }

    internal static bool Disable(string? startupDir,string? expectedExe,out string error){
        error="";
        if(!TryValidateFolder(startupDir,out string dir)){error="Per-user Startup folder is unavailable.";return false;}
        string targetPath=Path.Combine(dir,LinkName);
        if(!File.Exists(targetPath) && !Directory.Exists(targetPath))return true;
        var current=Inspect(dir,expectedExe);
        if(current.Status==StartupStatus.Foreign){error=current.Detail??"Startup\\Verba.lnk is not owned by Verba and will not be removed.";return false;}
        if(current.Status is not (StartupStatus.Enabled or StartupStatus.Stale)){error="Startup\\Verba.lnk could not be verified as Verba-owned.";return false;}
        try{
            File.Delete(targetPath);
            return !File.Exists(targetPath);
        }catch{
            error="Could not remove Verba Startup shortcut.";
            return false;
        }
    }

    static bool TryReadLink(string path,out string target,out string args,out string workDir,out string desc){
        target="";args="";workDir="";desc="";
        object? com=null;
        try{
            com=Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidShellLink,true)!)!;
            ((IPersistFile)com).Load(path,0);
            var link=(IShellLinkW)com;
            var sb=new StringBuilder(1024);
            link.GetPath(sb,sb.Capacity,nint.Zero,0);target=sb.ToString();
            sb.Clear();link.GetArguments(sb,sb.Capacity);args=sb.ToString();
            sb.Clear();link.GetWorkingDirectory(sb,sb.Capacity);workDir=sb.ToString();
            sb.Clear();link.GetDescription(sb,sb.Capacity);desc=sb.ToString();
            return true;
        }catch{return false;}
        finally{if(com!=null)Marshal.ReleaseComObject(com);}
    }

    static void WriteLink(string path,string target,string args,string workDir,string desc){
        object com=Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidShellLink,true)!)!;
        try{
            var link=(IShellLinkW)com;
            link.SetPath(target);
            link.SetArguments(args);
            link.SetWorkingDirectory(workDir);
            link.SetDescription(desc);
            link.SetIconLocation(target,0);
            ((IPersistFile)com).Save(path,true);
        }finally{Marshal.ReleaseComObject(com);}
    }

    static readonly Guid ClsidShellLink=new("00021401-0000-0000-C000-000000000046");

    [ComImport,Guid("000214F9-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW {
        void GetPath([Out,MarshalAs(UnmanagedType.LPWStr)]StringBuilder pszFile,int cch,nint pfd,uint fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out,MarshalAs(UnmanagedType.LPWStr)]StringBuilder pszName,int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)]string pszName);
        void GetWorkingDirectory([Out,MarshalAs(UnmanagedType.LPWStr)]StringBuilder pszDir,int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)]string pszDir);
        void GetArguments([Out,MarshalAs(UnmanagedType.LPWStr)]StringBuilder pszArgs,int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)]string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out,MarshalAs(UnmanagedType.LPWStr)]StringBuilder pszIconPath,int cch,out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)]string pszIconPath,int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)]string pszPathRel,uint dwReserved);
        void Resolve(nint hwnd,uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)]string pszFile);
    }

    [ComImport,Guid("0000010b-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPersistFile {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)]string pszFileName,uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)]string pszFileName,[MarshalAs(UnmanagedType.Bool)]bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)]string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)]out string ppszFileName);
    }
}
