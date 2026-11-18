using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Flow.Core;
using Flow.Desktop;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
var token = timeout.Token;
static TcpListener Listen() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); return l; }
static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
async Task<string> Headers(Stream s)
{
    var b = new byte[1]; var v = new StringBuilder();
    while (v.Length < 32768)
    {
        await s.ReadExactlyAsync(b, token); v.Append((char)b[0]);
        if (v.Length >= 4 && v.ToString(v.Length - 4,4) == "\r\n\r\n") return v.ToString();
    }
    throw new FormatException();
}
async Task<string> Send(int port, string head)
{
    using var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback,port,token);
    var s = c.GetStream(); await s.WriteAsync(Encoding.ASCII.GetBytes(head),token);
    using var reader = new StreamReader(s);
    return await reader.ReadToEndAsync(token);
}
var findings = new Dictionary<string, object>();
void Check(bool ok, string key) { if (!ok) throw new Exception(key); findings[key] = true; }
using var relay = Listen(); using var origin = Listen();
var router = new Router(new Uri("http://127.0.0.1:" + Port(relay)));
await using var engine = new ProxyEngine(router);
engine.Start(0);

Task Fixture(TcpListener listener, Func<string,NetworkStream,Task> action) => Task.Run(async () =>
{
    using var client = await listener.AcceptTcpClientAsync(token);
    var stream = client.GetStream();
    await action(await Headers(stream),stream);
});
Task Respond(NetworkStream stream,string response) => stream.WriteAsync(Encoding.ASCII.GetBytes(response),token).AsTask();
const string response = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npass";
string fake = "http://fixture.invalid:81/file?part=1";
var httpRelay = Fixture(relay, async (received,s) =>
{
    Check(received.StartsWith("GET " + fake + " HTTP/1.1\r\n"),"relayReceivedAbsoluteForm");
    Check(!received.Contains("DO_NOT_RELAY"),"httpCredentialsStripped");
    await Respond(s,response);
});
string http = await Send(engine.Port,$"GET {fake} HTTP/1.1\r\nHost: fixture.invalid:81\r\nProxy-Authorization: Basic DO_NOT_RELAY\r\n\r\n");
Check(http.EndsWith("pass"),"httpThroughRelay"); await httpRelay;

// Some upstream proxies interpret an early FIN as cancellation, even when a
// plain HTTP request body was completely received and the response is pending.
foreach (var (kind, framing, wireBody) in new[] {
    ("get", "", ""),
    ("fixedPost", "Content-Length: 4\r\n", "data"),
    ("chunkedPost", "Transfer-Encoding: chunked\r\n", "4\r\ndata\r\n0\r\n\r\n")
})
{
    var relayWaits = Fixture(relay, async (_, stream) =>
    {
        var body = new byte[wireBody.Length];
        await stream.ReadExactlyAsync(body, token);
        if (Encoding.ASCII.GetString(body) != wireBody) throw new InvalidDataException(kind + " body mismatch");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(200);
        bool prematurelyClosed = false;
        try
        {
            if (await stream.ReadAsync(new byte[1], wait.Token) != 0) throw new InvalidDataException("Unexpected data after request");
            prematurelyClosed = true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        await Respond(stream, prematurelyClosed ? "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" : response);
    });
    string method = kind == "get" ? "GET" : "POST";
    string received = await Send(engine.Port, $"{method} {fake} HTTP/1.1\r\nHost: fixture.invalid\r\n{framing}\r\n{wireBody}");
    await relayWaits;
    Check(received.EndsWith("pass"), kind + "KeepsRelayOpenUntilResponse");
}

var tunnelRelay = Fixture(relay, async (received,s) =>
{
    Check(received.StartsWith("CONNECT fixture.invalid:443 HTTP/1.1\r\n"),"connectAuthority");
    Check(!received.Contains("DO_NOT_RELAY"),"connectCredentialsStripped");
    await Respond(s,"HTTP/1.1 200 Connection established\r\n\r\nX");
    var input = new byte[4]; await s.ReadExactlyAsync(input,token);
    await s.WriteAsync(input,token);
});
using(var connection = new TcpClient())
{
    await connection.ConnectAsync(IPAddress.Loopback,engine.Port,token); var stream = connection.GetStream();
    await Respond(stream,"CONNECT fixture.invalid:443 HTTP/1.1\r\nHost: fixture.invalid\r\nProxy-Authorization: Basic DO_NOT_RELAY\r\n\r\nping");
    Check((await Headers(stream)).StartsWith("HTTP/1.1 200"),"tunnelEstablished");
    var echo = new byte[5]; await stream.ReadExactlyAsync(echo,token);
    Check(Encoding.ASCII.GetString(echo)=="Xping","tunnelPreservesBothDirectionsAndBufferedBytes");
}
await tunnelRelay;
var halfClosedTunnel = Fixture(relay, async (_, stream) =>
{
    await Respond(stream, "HTTP/1.1 200 Connection established\r\n\r\n");
    var bytes = new byte[3];
    await stream.ReadExactlyAsync(bytes, token);
    if (await stream.ReadAsync(new byte[1], token) != 0) throw new InvalidDataException("Expected tunnel EOF");
    await Respond(stream, "after-eof");
});
using (var client = new TcpClient())
{
    await client.ConnectAsync(IPAddress.Loopback, engine.Port, token);
    var stream = client.GetStream();
    await Respond(stream, "CONNECT fixture.invalid:443 HTTP/1.1\r\nHost: fixture.invalid\r\n\r\n");
    await Headers(stream);
    await Respond(stream, "end");
    client.Client.Shutdown(SocketShutdown.Send);
    using var reader = new StreamReader(stream);
    Check(await reader.ReadToEndAsync(token) == "after-eof", "connectRelaysHalfCloseAndReadsFinalResponse");
    await halfClosedTunnel;
}
string direct = $"http://127.0.0.1:{Port(origin)}/direct";
router.Bypass=true;
var bypass = Fixture(origin,async (received,s) =>
{
    Check(received.StartsWith("GET /direct HTTP/1.1\r\n"),"originReceivedOriginForm");
    await Respond(s,response);
});
Check((await Send(engine.Port,$"GET {direct} HTTP/1.1\r\nHost: local\r\n\r\n")).EndsWith("pass"),"bypassConfirmed");
await bypass; router.Bypass=false;
using(var unavailable = Listen())
{
    router.Address=new Uri("http://127.0.0.1:"+Port(unavailable)); unavailable.Stop();
    Check((await Send(engine.Port,$"GET {direct} HTTP/1.1\r\nHost: local\r\n\r\n")).StartsWith("HTTP/1.1 502"),"noDirectFallbackOnFailedRelay");
    Check(!origin.Pending(),"failedRelayDidNotContactLiveOrigin");
}
router.Address=new Uri("http://127.0.0.1:"+engine.Port);
Check((await Send(engine.Port,$"GET {direct} HTTP/1.1\r\nHost: local\r\n\r\n")).StartsWith("HTTP/1.1 502"),"selfRelayRejected");
router.Address=new Uri("http://127.0.0.1:"+Port(relay));
foreach (var (name,line) in new[]{("http407","GET "+fake+" HTTP/1.1"),("connect407","CONNECT fixture.invalid:443 HTTP/1.1")})
{
    var fixture=Fixture(relay,(h,s)=>Respond(s,"HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"SENSITIVE\"\r\nContent-Length: 0\r\n\r\n"));
    string denied=await Send(engine.Port,line+"\r\nHost: fixture.invalid\r\n\r\n");
    Check(denied.StartsWith("HTTP/1.1 407") && !denied.Contains("SENSITIVE") && denied.Contains("upstream proxy requires authentication"),name);
    await fixture;
}
if (args.Contains("--live"))
{
#pragma warning disable SYSLIB0014
    var defaultProxy=WebRequest.GetSystemWebProxy();
#pragma warning restore SYSLIB0014
    var target=new Uri("https://speed.cloudflare.com/__down?bytes=65536");
    var actual=defaultProxy.IsBypassed(target)?null:defaultProxy.GetProxy(target);
    findings["systemTargetRoute"]=actual==null || actual==target?"DIRECT":actual.Scheme+"://"+actual.Host+":"+actual.Port;
    await using var live = new ProxyEngine(defaultProxy); live.Start(0);
    using var handler = new HttpClientHandler{UseProxy=true,Proxy=new WebProxy("http://127.0.0.1:"+live.Port)};
    using var client=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(15)};
    var body=await client.GetByteArrayAsync(target,token);
    Check(body.Length==65536,"systemRouteRealTLSVerified");
    var snapshot=new WinInetSettings().Read();
    findings["realWinInetFlags"]=snapshot.Flags;
    var frozen=new FrozenProxy(snapshot);
    var resolved=frozen.IsBypassed(target)?null:frozen.GetProxy(target);
    findings["frozenSnapshotRoute"]=resolved==null?"DIRECT":resolved.Scheme+"://"+resolved.Host+":"+resolved.Port;
    live.SetUpstream(frozen);
    using var secondHandler=new HttpClientHandler{UseProxy=true,Proxy=new WebProxy("http://127.0.0.1:"+live.Port)};
    using var second=new HttpClient(secondHandler){Timeout=TimeSpan.FromSeconds(12)};
    body=await second.GetByteArrayAsync(target,token);
    Check(body.Length==65536,"frozenRouteRealTLSVerified");
}
string json=JsonSerializer.Serialize(findings,new JsonSerializerOptions{WriteIndented=true});
File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"chain-results.json"),json);
Console.WriteLine(json);

sealed class Router(Uri start):IWebProxy
{
    public Uri Address=start;
    public bool Bypass;
    public ICredentials? Credentials {get;set;}
    public Uri GetProxy(Uri destination)=>Address;
    public bool IsBypassed(Uri host)=>Bypass;
}
