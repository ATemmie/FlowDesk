using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Flow.Desktop;

public sealed class SystemProxyLease : IAsyncDisposable
{
    readonly IProxySettings store;
    readonly ProxySnapshot original;
    readonly SemaphoreSlim gate=new(1,1);
    NamedPipeServerStream? channel;
    StreamWriter? writer;
    StreamReader? reader;
    Process? guard;
    ProxyTakeover? active;
    bool lost, disposed;
    static readonly UTF8Encoding Utf8=new(false);
    static string JournalPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FlowDesk","windows-proxy-lease.json");
    internal sealed record Request(ProxySnapshot Original,int Port);
    sealed record Ack(bool Ok,string Message);

    SystemProxyLease(IProxySettings store,ProxySnapshot original)
    {this.store=store;this.original=original;Upstream=new FrozenProxy(original);}
    public static SystemProxyLease Prepare()
    {
        var store=new WinInetSettings();
        return new(store,store.Read());
    }
    public IWebProxy Upstream {get;}
    public bool IsActive
    {
        get
        {
            var owner=Volatile.Read(ref active);
            if(owner==null || lost) return false;
            bool same=owner.IsCurrent() && guard is {HasExited:false};
            if(!same) lost=true;
            return same;
        }
    }
    public bool OwnershipLost=>active!=null && (lost || !IsActive);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint id);

    public async Task AttachAsync(int port)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(active!=null) throw new InvalidOperationException("已接入 Windows 代理。");
            var owner=new ProxyTakeover(store,original,port);
            if(store.Read()!=original) throw new InvalidOperationException("原代理刚刚发生变化，请重新接入。");
            string token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            channel=new NamedPipeServerStream("FlowDesk.Proxy."+token,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            try
            {
                var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
                start.ArgumentList.Add("--proxy-guard"); start.ArgumentList.Add(token);
                guard=Process.Start(start)??throw new IOException("无法启动代理恢复助手。");
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
                await channel.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
                if(!GetNamedPipeClientProcessId(channel.SafePipeHandle,out var id)||id!=(uint)guard.Id) throw new IOException("无法验证代理恢复助手。");
                reader=new StreamReader(channel,Utf8,false,1024,true);
                writer=new StreamWriter(channel,Utf8,1024,true){AutoFlush=true};
                await writer.WriteLineAsync(JsonSerializer.Serialize(new Request(original,port))).ConfigureAwait(false);
                await ReadAckAsync().ConfigureAwait(false);
                Volatile.Write(ref active,owner); lost=false;
            }
            catch
            {
                await DisconnectAsync().ConfigureAwait(false);
                RecoverPending();
                throw;
            }
        }
        finally {gate.Release();}
    }
    async Task ReadAckAsync()
    {
        string? json=await reader!.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        if(json==null) throw new IOException("代理恢复助手已断开。");
        var ack=JsonSerializer.Deserialize<Ack>(json)??throw new IOException("代理助手响应无效。");
        if(!ack.Ok) throw new InvalidOperationException(ack.Message);
    }
    async Task DisconnectAsync()
    {
        try { channel?.Dispose(); }
        finally
        {
            channel=null; reader=null; writer=null;
            if(guard!=null)
            {
                try { await guard.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
                finally {guard.Dispose();guard=null;}
            }
        }
    }
    public async Task ReleaseAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous=active;
            if(previous==null) return;
            Exception? problem=null;
            try
            {
                await writer!.WriteLineAsync("release").ConfigureAwait(false);
                await ReadAckAsync().ConfigureAwait(false);
            }
            catch(Exception ex){problem=ex;}
            finally
            {
                await DisconnectAsync().ConfigureAwait(false);
                Volatile.Write(ref active,null);
            }
            // If the helper itself was killed, the live GUI can still recover
            // from the journal, without restoring over another proxy manager.
            if(problem!=null && !RecoverPending() && previous.IsCurrent()) throw new IOException("恢复助手未确认结果。"+problem.Message,problem);
        }
        finally {gate.Release();}
    }
    public async ValueTask DisposeAsync()
    {
        disposed=true;
        await ReleaseAsync().ConfigureAwait(false);
    }

    static Mutex GuardMutex()
    {
        using var user=WindowsIdentity.GetCurrent();
        return new Mutex(false,@"Global\FlowDesk.Proxy.72376f0b."+user.User!.Value);
    }
    static bool Acquire(Mutex mutex)
    {try{return mutex.WaitOne(0);}catch(AbandonedMutexException){return true;}}
    public static bool RecoverPending()
    {
        string path=JournalPath;
        if(!File.Exists(path)) return false;
        using var mutex=GuardMutex();
        if(!Acquire(mutex)) return false;
        try {return Recover(new WinInetSettings(),path);}
        finally {mutex.ReleaseMutex();}
    }
    static bool Recover(IProxySettings store,string file)
    {
        if(!File.Exists(file)) return false;
        var lease=JsonSerializer.Deserialize<Request>(File.ReadAllBytes(file))??throw new IOException("Windows 代理恢复记录无效。");
        var state=new ProxyTakeover(store,lease.Original,lease.Port);
        if(state.IsCurrent())
        {
            store.Write(lease.Original.Flags,lease.Original.Server);
            var now=store.Read();
            if(now.Flags!=lease.Original.Flags || !now.Server.Equals(lease.Original.Server,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Windows 未确认恢复原设置。");
        }
        File.Delete(file);
        return true;
    }
    static void Record(Request request,string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {JsonSerializer.Serialize(stream,request);stream.Flush(true);}
            File.Move(temp,file,false);
        }
        finally {File.Delete(temp);}
    }
    public static int GuardMain(string token) => RunGuard(token,new WinInetSettings(),JournalPath);
    internal static int RunGuard(string token,IProxySettings store,string journal)
    {
        if(token.Length!=64 || !token.All(char.IsAsciiHexDigit)) return 2;
        try
        {
            using var pipe=new NamedPipeClientStream(".","FlowDesk.Proxy."+token,PipeDirection.InOut,PipeOptions.None);
            pipe.Connect(10000);
            using var reader=new StreamReader(pipe,Utf8,false,1024,true);
            void Reply(bool ok,string detail)
            {
                byte[] bytes=Utf8.GetBytes(JsonSerializer.Serialize(new Ack(ok,detail))+"\n");
                pipe.Write(bytes);pipe.Flush();
            }
            using var mutex=GuardMutex();
            if(!Acquire(mutex)){Reply(false,"另一窗口正在管理 Windows 代理。");return 3;}
            try
            {
                bool recorded=false,replyAtEnd=true;
                string? failure=null;
                try
                {
                    var line=reader.ReadLine();
                    if(line==null || line.Length>131072) throw new IOException("代理请求无效。");
                    var request=JsonSerializer.Deserialize<Request>(line)??throw new IOException("代理请求为空。");
                    Recover(store,journal);
                    var takeover=new ProxyTakeover(store,request.Original,request.Port);
                    if(store.Read()!=request.Original) throw new IOException("启动期间代理已变化，请重新接入。");
                    Record(request,journal);recorded=true;
                    takeover.Attach();
                    Reply(true,"");
                    // EOF is the operating system's notification that the GUI died.
                    try { replyAtEnd=reader.ReadLine()!=null; }
                    catch(IOException) { replyAtEnd=false; }
                }
                catch(Exception ex){failure=ex.Message;}
                finally
                {
                    if(recorded)
                    {
                        for(int retry=0;retry<3;retry++)
                        {
                            try{Recover(store,journal);break;}
                            catch(Exception ex){if(retry==2)failure=ex.Message;else Thread.Sleep(150);}
                        }
                    }
                }
                try {if(replyAtEnd)Reply(failure==null,failure??"");}
                catch(IOException){ }
                return failure==null?0:1;
            }
            finally{mutex.ReleaseMutex();}
        }
        catch(Exception){return 1;}
    }
}
