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
    // Only the ETW reader touches this cache. Keep the same refresh window
    // for PID reuse, but avoid a second string lookup on every packet.
    readonly Dictionary<int,(long Checked,TrafficCounter? Counter)> images = new();
    long lastSweep;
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
            string? path = WindowsOwner.ReadImage((uint)pid);
            images[pid] = app = (now, string.IsNullOrEmpty(path) ? null : counters.GetOrAdd(path, static _ => new()));
            if (images.Count > 4096 && now - lastSweep >= 5000)
            {
                lastSweep = now;
                foreach (var item in images)
                    if (now - item.Value.Checked > 5000) images.Remove(item.Key);
            }
        }
        app.Counter?.Add(upload,size);
    }
    public async ValueTask DisposeAsync()
    {
        if(session==null) return;
        session.Dispose(); session=null;
        if(reader!=null) await reader.ConfigureAwait(false);
        images.Clear(); counters.Clear(); reader=null;
    }
}
