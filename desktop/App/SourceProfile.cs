using System.IO;
namespace Verba;

// Each revision pins exact bytes reviewed with Get-AuthenticodeSignature.
// Updates require a new review even if the publisher stays the same.
internal sealed record SourceProfile(string Key,int Revision,string FullName,string AppId,
    string Publisher,string RelativeImage,string Digest,string Signer)
{
    internal static readonly SourceProfile Chat=new("chatgpt",1,Discovery.Full,Discovery.App,
        Discovery.Publisher,@"app\ChatGPT.exe",Discovery.Hash,"E52BBC27A101A27D2DE3FCF62E8D18A31DEF4D28");
    internal static readonly SourceProfile Teams=new("teams",1,
        "MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe","MSTeams_8wekyb3d8bbwe!MSTeams",
        "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US","ms-teams.exe",
        "CE43F194C1C4D6030DCF45D75B0006E7EC58B2872070A01FB26B332E1E2C3FC1","3CD22333087B30CFB9FE44455482F894F623ABD3");
    internal static readonly SourceProfile Telegram=new("telegram",2,"","","",
        @"Telegram Desktop\Telegram.exe","9340BB5D0FF0EC167C8D31A00B48064D3F932A205979F3B766203D3161F1B691",
        "C8CB11E5352916312801039AEDC5F9E8C78E48D8");
    // UI-only source kind. Never a signed executable profile.
    internal static readonly SourceProfile Output=new("system",1,"","","","","","");
    internal static SourceProfile? Review(string key)=>key=="system"?Output:Find(key);
    internal static SourceProfile? Find(string key)=>key switch {
        "chatgpt"=>Chat,"teams"=>Teams,"telegram"=>Telegram,_=>null };
    public string Label=>Key switch {"system"=>"System audio + microphone","chatgpt"=>"ChatGPT Desktop","teams"=>"Microsoft Teams","telegram"=>"Telegram Desktop",_=>throw new InvalidOperationException()};
    internal string Folder=>FullName=="" ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsApps",FullName);
    internal string Image=>Path.Combine(Folder,RelativeImage);
    internal bool Accepts(ClientEvidence e)=>e.Package==FullName && e.App==AppId && e.Publisher==Publisher
        && Image.Equals(e.Image,StringComparison.OrdinalIgnoreCase) && e.Hash==Digest && e.Signer==Signer
        && e.SameOwner && e.Session>0 && e.Session==e.LocalSession && e.Created>0 && e.Created==e.SnapshotCreated;
}
internal record ClientEvidence(string Package,string App,string Publisher,string Image,string Hash,string Signer,
    bool SameOwner,int Session,int LocalSession,long Created,long SnapshotCreated);
