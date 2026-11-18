using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Principal;
using Flow.Core;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace Flow.Desktop;

// Consume byte counts only. Nothing from the trace is written to disk.
public sealed class SystemMeter : IAsyncDisposable
{
    readonly ConcurrentDictionary<string,TrafficCounter> counters = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int,(long Checked,string? Path)> images = new();
    TraceEventSession? session;
    Task? reader;
    public IReadOnlyDictionary<string,TrafficCounter> Traffic => counters;
    public string? Error { get; private set; }
    public bool Active => session!=null && Error==null;
    public void Start()
    {
        if (session!=null) return;
        Error=null;
        using var identity=WindowsIdentity.GetCurrent();
        using var process=Process.GetCurrentProcess();
        string prefix=$"FlowDesk.Network.e67a5d.{identity.User!.Value}.{process.SessionId}.";
        var name=prefix+process.Id;
        var next=new TraceEventSession(name,TraceEventSessionOptions.NoRestartOnCreate) { StopOnDispose=true, BufferSizeMB=12 };
        try
        {
            foreach(string existing in TraceEventSession.GetActiveSessionNames())
            {
                if(!existing.StartsWith(prefix,StringComparison.Ordinal) || !int.TryParse(existing[prefix.Length..],out int owner)) continue;
                try { using var alive=Process.GetProcessById(owner); }
                catch(ArgumentException) { using var abandoned=TraceEventSession.GetActiveSession(existing); abandoned?.Stop(); }
            }
            // A private product-specific session leaves other ETW consumers running.
            next.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);
            var kernel=next.Source.Kernel;
            kernel.TcpIpSend += e=>Add(e.ProcessID,true,e.size);
            kernel.TcpIpRecv += e=>Add(e.ProcessID,false,e.size);
            kernel.TcpIpSendIPV6 += e=>Add(e.ProcessID,true,e.size);
            kernel.TcpIpRecvIPV6 += e=>Add(e.ProcessID,false,e.size);
            kernel.UdpIpSend += e=>Add(e.ProcessID,true,e.size);
            kernel.UdpIpRecv += e=>Add(e.ProcessID,false,e.size);
            kernel.UdpIpSendIPV6 += e=>Add(e.ProcessID,true,e.size);
            kernel.UdpIpRecvIPV6 += e=>Add(e.ProcessID,false,e.size);
            session=next;
            reader=Task.Factory.StartNew(() =>
            {
                try { next.Source.Process(); }
                catch(Exception ex) { Error=ex.Message; }
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        catch(Exception ex) { next.Dispose(); Error=ex.Message; }
    }
    void Add(int pid,bool upload,int size)
    {
        if(pid<=0 || size<=0) return;
        long now=Environment.TickCount64;
        if(!images.TryGetValue(pid,out var app) || now-app.Checked>1500)
        {
            string? path=null;
            try{using var p=Process.GetProcessById(pid); path=p.MainModule?.FileName;}
            catch(Exception ex) when(ex is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            images[pid]=app=(now,path);
            if(images.Count>4096) foreach(var stale in images.Where(x=>now-x.Value.Checked>5000).Select(x=>x.Key).ToArray()) images.Remove(stale);
        }
        if(!string.IsNullOrEmpty(app.Path)) counters.GetOrAdd(app.Path,_=>new()).Add(upload,size);
    }
    public async ValueTask DisposeAsync()
    {
        if(session==null) return;
        session.Dispose(); session=null;
        if(reader!=null) await reader.ConfigureAwait(false);
        images.Clear(); counters.Clear(); reader=null;
    }
}
