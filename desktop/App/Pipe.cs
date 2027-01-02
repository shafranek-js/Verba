using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Verba;

static class Pipe
{
    static readonly SecurityIdentifier User=WindowsIdentity.GetCurrent().User!;
    static readonly int Session=System.Diagnostics.Process.GetCurrentProcess().SessionId;
    static readonly string Name=$"Verba.M1.{User.Value}.{Session}";
    public static readonly JsonSerializerOptions Json=new() {
        PropertyNamingPolicy=JsonNamingPolicy.CamelCase, MaxDepth=8,
        AllowDuplicateProperties=false, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow
    };
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe,out int id);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe,out int id);

    [DllImport("advapi32.dll", SetLastError=true)]
    static extern bool IsTokenRestricted(SafeAccessTokenHandle token);
    internal static bool? Restricted()
    {
        using var identity=WindowsIdentity.GetCurrent();
        bool restricted=IsTokenRestricted(identity.AccessToken);
        return restricted || Marshal.GetLastPInvokeError()==0 ? restricted : null;
    }

    static async Task<T> Read<T>(PipeStream pipe,CancellationToken token) where T:class
    {
        byte[] header=new byte[4];
        await pipe.ReadExactlyAsync(header,token);
        int n=BitConverter.ToInt32(header);
        if(n is <1 or >65536) throw new InvalidDataException();
        byte[] data=new byte[n];
        await pipe.ReadExactlyAsync(data,token);
        return JsonSerializer.Deserialize<T>(data,Json) ?? throw new InvalidDataException();
    }
    static async Task Write<T>(PipeStream pipe,T value,CancellationToken token)
    {
        var data=JsonSerializer.SerializeToUtf8Bytes(value,Json);
        if(data.Length>65536) throw new InvalidDataException();
        await pipe.WriteAsync(BitConverter.GetBytes(data.Length),token);
        await pipe.WriteAsync(data,token);
    }
    public static async Task<Result> Send(Command cmd,string? testName=null)
    {
        using var pipe=new NamedPipeClientStream(".",testName??Name,PipeDirection.InOut,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,TokenImpersonationLevel.Identification);
        using var deadline=new CancellationTokenSource(3000);
        var stage="CONNECT_OR_OWNER";
        try {
            await pipe.ConnectAsync(800,deadline.Token);
            if(!GetNamedPipeServerSessionId(pipe.SafePipeHandle,out var id))
                return new(Error:"IPC_DENIED",Reason:"SERVER_SESSION_UNVERIFIED");
            if(id!=Session) return new(Error:"IPC_DENIED",Reason:"SERVER_SESSION_MISMATCH");
            stage="TRANSFER";
            await Write(pipe,cmd,deadline.Token);
            var response=await Read<Result>(pipe,deadline.Token);
            await pipe.WriteAsync(new byte[]{1},deadline.Token);
            return response;
        }
        catch(TimeoutException) {
            // A busy instance can also time out on connect.
            bool present=WaitNamedPipe(@"\\.\pipe\"+(testName??Name),1);
            int error=Marshal.GetLastWin32Error();
            return !present && error==2 ? new(Error:"APP_NOT_RUNNING") :
                new(Error:"IPC_TIMEOUT",Reason:"CONNECT_BUSY");
        }
        catch(UnauthorizedAccessException ex) {
            string source=ex.TargetSite?.Name switch {
                "TryConnect"=>"OPEN",
                "ValidateRemotePipeUser"=>"OWNER",
                _=>stage
            };
            return new(Error:"IPC_DENIED",Reason:source+"_DENIED");
        }
        catch(OperationCanceledException) { return new(Error:"IPC_TIMEOUT",Reason:stage); }
        catch { return new(Error:"IPC_ERROR"); }
    }
    public static NamedPipeServerStream Listen(string? testName=null)
    {
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new(User,PipeAccessRights.FullControl,AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(testName??Name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,4096,4096,acl);
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool WaitNamedPipe(string name,uint timeout);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DisconnectNamedPipe(SafePipeHandle handle);

    public static async Task Serve(NamedPipeServerStream pipe,Func<Controller?> ready,CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); }
            catch(OperationCanceledException) when(token.IsCancellationRequested){return;}
            catch(IOException ex) when((ex.HResult & 0xffff) is 109 or 232 or 233){
                // A client connected and closed before ConnectNamedPipe. Managed state
                // is still WaitingToConnect, so reset the original exclusive handle.
                if(!DisconnectNamedPipe(pipe.SafePipeHandle) && Marshal.GetLastWin32Error()!=233) throw;
                continue;
            }
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1500);
            try {
                Result result;
                try {
                    var cmd=await Read<Command>(pipe,timeout.Token);
                    bool same=false;
                    pipe.RunAsClient(()=>{
                        using var peer=WindowsIdentity.GetCurrent(true);
                        same=peer?.User is SecurityIdentifier sid && User.Equals(sid);
                    });
                    if(!same) result=new(Error:"IPC_DENIED",Reason:"CLIENT_USER_MISMATCH");
                    else if(!GetNamedPipeClientSessionId(pipe.SafePipeHandle,out int id))
                        result=new(Error:"IPC_DENIED",Reason:"CLIENT_SESSION_UNVERIFIED");
                    else if(id!=Session) result=new(Error:"IPC_DENIED",Reason:"CLIENT_SESSION_MISMATCH");
                    else if(ready() is {} host){
                        result=host.Execute(cmd);
                        if(cmd.Verb=="status" && (result.Ok || result.Error=="HOST_STARTING"))result=result with {Tray=host.Ui.Snapshot(host.UiBlock)};
                    }
                    else result=new("HOST_STARTING","HOST_STARTING",Reason:Launcher.Version);
                }
                catch { result=new(Error:"INVALID_ARGUMENT"); }
                await Write(pipe,result,timeout.Token);
                // Disconnect discards unread bytes. Wait for acknowledgement or EOF.
                await pipe.ReadExactlyAsync(new byte[1],timeout.Token);
            }
            catch(IOException) {}
            catch(OperationCanceledException) {}
            finally {
                if(!token.IsCancellationRequested) pipe.Disconnect();
            }
        }
    }
}


