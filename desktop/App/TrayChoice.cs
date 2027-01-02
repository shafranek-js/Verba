using System.IO;
namespace Verba;

internal readonly record struct TrayChoice(bool Keep,bool Suggest){
    internal static TrayChoice From(bool keep,bool suggest)=>new(keep,keep && suggest);
    const string Name="Verba.tray.v1";
    static string Local=>Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    internal static TrayChoice LoadLocal(){try{return Load(Local);}catch{return default;}}
    internal bool SaveLocal(){try{return Save(Local);}catch{return false;}}
    static string Target(string folder){
        if(!Path.IsPathFullyQualified(folder))throw new IOException();
        for(DirectoryInfo? d=new(folder);d!=null;d=d.Parent)
            if(!d.Exists || d.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new IOException();
        var path=Path.Combine(folder,Name);
        try{
            if((File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)throw new IOException();
        }catch(FileNotFoundException){}
        return path;
    }
    internal static TrayChoice Load(string folder){
        try{
            using var input=new FileStream(Target(folder),FileMode.Open,FileAccess.Read,FileShare.Read,8);
            if(input.Length!=6)return default;
            Span<byte> bytes=stackalloc byte[6];
            input.ReadExactly(bytes);
            if(input.ReadByte()!=-1)return default;
            if(bytes.SequenceEqual("VT1:11"u8))return new(true,true);
            if(bytes.SequenceEqual("VT1:10"u8))return new(true,false);
        }catch{}
        return default;
    }
    internal bool Save(string folder){
        string? owned=null;
        try{
            var target=Target(folder);
            var temp=target+"."+Guid.NewGuid().ToString("N");
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                owned=temp;
                f.Write(!Keep?"VT1:00"u8:Suggest?"VT1:11"u8:"VT1:10"u8);
                f.Flush(true);
            }
            File.Move(temp,Target(folder),true);
            owned=null;
            return true;
        }catch{return false;}
        finally{if(owned!=null)try{File.Delete(owned);}catch{}}
    }
}
