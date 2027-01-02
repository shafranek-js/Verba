using System.IO;
using System.Security.Cryptography;
using System.Text;
namespace Verba;

internal static class InputPreference
{
    static string FileName=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Verba.input.sha256");
    internal static string Key(MicChoice m)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(m.Id)));
    internal static MicChoice? Pick(TrialChoice choice,string? saved){
        var matches=choice.Mics.Where(m=>saved==null?m.Id==choice.DefaultId:Key(m)==saved).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }
    internal static string? Read(){
        try {
            var f=new FileInfo(FileName);
            if(!f.Exists) return null;
            return f.Length==64 && !f.Attributes.HasFlag(FileAttributes.ReparsePoint)?File.ReadAllText(f.FullName):"";
        } catch {return "";}
    }
    internal static void Remember(MicChoice mic){
        string temp=FileName+"."+Guid.NewGuid().ToString("N");
        try {
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                f.Write(Encoding.ASCII.GetBytes(Key(mic)));
            File.Move(temp,FileName,true);
        } catch { /* A preference failure cannot authorize another input. */ }
    }
}
