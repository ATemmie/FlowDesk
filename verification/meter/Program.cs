using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using Flow.Desktop;
using Microsoft.Diagnostics.Tracing.Session;

const int clientUpload = 2 * 1024 * 1024, clientDownload = 3 * 1024 * 1024;
if(args.Length == 2 && args[0]=="--license")
{
    var status=await InstalledService.ProbeAsync();
    var data=new {status.Usable,status.Reason,utc=DateTime.UtcNow,readOnly=true};
    File.WriteAllText(args[1],JsonSerializer.Serialize(data,new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
    Console.WriteLine(status.Usable ? "licensed service available" : status.Reason);
    return 0;
}
async Task Transfer(NetworkStream stream, int send, int receive, bool readsFirst, CancellationToken token)
{
    var data = new byte[65536];
    async Task ReadPayload()
    {
        int left = receive;
        while (left > 0) { int size = Math.Min(data.Length,left); await stream.ReadExactlyAsync(data.AsMemory(0,size),token); left -= size; }
    }
    async Task WritePayload()
    {
        int left = send;
        while (left > 0) { int size = Math.Min(data.Length,left); await stream.WriteAsync(data.AsMemory(0,size),token); left -= size; }
    }
    if (readsFirst) await ReadPayload();
    await WritePayload();
    if (!readsFirst) await ReadPayload();
}
if (args.Length == 2 && args[0] == "--peer")
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var client = new TcpClient(AddressFamily.InterNetwork);
    await client.ConnectAsync(IPAddress.Loopback, int.Parse(args[1]),timeout.Token);
    await Transfer(client.GetStream(),clientUpload,clientDownload,false,timeout.Token);
    await Task.Delay(3500); // Keep PID-to-executable attribution possible until the trace buffer is delivered.
    return 0;
}
if (args.Length != 2) return 2;
string resultFile = Path.GetFullPath(args[0]);
string dotnet = Path.GetFullPath(args[1]);
using var identity = WindowsIdentity.GetCurrent();
bool elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
var result = new Dictionary<string,object?> { ["utc"] = DateTime.UtcNow, ["admin"] = elevated, ["publicNetworkUsed"] = false };
void Record() => File.WriteAllText(resultFile, JsonSerializer.Serialize(result,new JsonSerializerOptions {WriteIndented=true}));
Record();
try
{
    if (!elevated) throw new InvalidOperationException("Administrator token is required.");
    var before = TraceEventSession.GetActiveSessionNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (before.Any(x=>x.StartsWith("FlowDesk.Network.",StringComparison.OrdinalIgnoreCase)))
        throw new InvalidOperationException("Another FlowDesk meter is active. No trace was started.");
    await using var meter = new SystemMeter();
    meter.Start();
    if (!meter.Active) throw new InvalidOperationException(meter.Error ?? "No trace session.");
    var started = TraceEventSession.GetActiveSessionNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
    var owned = started.Except(before).Where(x=>x.StartsWith("FlowDesk.Network.",StringComparison.OrdinalIgnoreCase)).ToArray();
    result["newProductSessions"]=owned.Length;
    await Task.Delay(1200);
    using var token = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var listener = new TcpListener(IPAddress.Loopback,0); listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var info = new ProcessStartInfo(dotnet) {UseShellExecute=false,CreateNoWindow=true};
    info.ArgumentList.Add(typeof(Program).Assembly.Location);
    info.ArgumentList.Add("--peer"); info.ArgumentList.Add(port.ToString());
    string serverExe = Environment.ProcessPath!;
    var basePeer = meter.Traffic.TryGetValue(dotnet,out var pc) ? pc.Read() : default;
    var baseServer = meter.Traffic.TryGetValue(serverExe,out var sc) ? sc.Read() : default;
    using var peer=Process.Start(info) ?? throw new Exception("Peer startup failed.");
    using var accepted=await listener.AcceptTcpClientAsync(token.Token);
    await Transfer(accepted.GetStream(),clientDownload,clientUpload,true,token.Token);
    await peer.WaitForExitAsync(token.Token);
    if (peer.ExitCode!=0) throw new Exception("Peer did not complete the payload exchange.");
    await Task.Delay(1200);
    var p=meter.Traffic.TryGetValue(dotnet,out pc)?pc.Read():default;
    var s=meter.Traffic.TryGetValue(serverExe,out sc)?sc.Read():default;
    long peerDown=p.Download-basePeer.Download,peerUp=p.Upload-basePeer.Upload,serverDown=s.Download-baseServer.Download,serverUp=s.Upload-baseServer.Upload;
    result["bytesRemoteToLocal"]=clientUpload; result["bytesLocalToRemote"]=clientDownload;
    result["peerExecutable"]=Path.GetFileName(dotnet);result["peerDownload"]=peerDown;result["peerUpload"]=peerUp;
    result["serverExecutable"]=Path.GetFileName(serverExe);result["serverDownload"]=serverDown;result["serverUpload"]=serverUp;
    result["readerError"]=meter.Error;
    await meter.DisposeAsync();
    var after=TraceEventSession.GetActiveSessionNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
    result["newProductSessionsRemaining"]=owned.Count(after.Contains);
    result["preexistingSessionsMissing"]=before.Except(after).Count();
    bool Accurate(long observed,int wanted)=>observed>=wanted*.9 && observed<=wanted*1.30;
    bool ok=owned.Length==1 && !owned.Any(after.Contains) && Accurate(peerDown,clientDownload) && Accurate(peerUp,clientUpload)
        && Accurate(serverDown,clientUpload) && Accurate(serverUp,clientDownload);
    result["ok"]=ok; Record(); return ok?0:1;
}
catch(Exception e) {result["ok"]=false; result["error"]=e.Message; Record(); return 1;}
