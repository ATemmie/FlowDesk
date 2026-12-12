using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Flow.Core;

public sealed class ProxyEngine(IWebProxy? upstreamProxy = null) : IAsyncDisposable
{
    IWebProxy? currentUpstream = upstreamProxy;
    public void SetUpstream(IWebProxy? upstream) => Volatile.Write(ref currentUpstream, upstream);
    const int MaxConnections = 192;
    static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    static readonly byte[] Established = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
    static readonly byte[] EndChunks = "0\r\n\r\n"u8.ToArray();
    static readonly byte[] CrLf = "\r\n"u8.ToArray();
    readonly object gate = new();
    readonly ConcurrentDictionary<string, TrafficCounter> traffic = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Application> applications = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, AppLimit> rules = new(StringComparer.OrdinalIgnoreCase);
    Session? session;
    bool paused, disposed;
    int connectionCount;
    long unidentified;

    sealed class Application(TrafficCounter counter)
    {
        internal readonly TrafficCounter Counter = counter;
        internal readonly ProxyBandwidth Download = new();
        internal readonly ProxyBandwidth Upload = new();
    }

    sealed class Session(TcpListener listener)
    {
        internal readonly TcpListener Listener = listener;
        internal readonly CancellationTokenSource Shutdown = new();
        internal Task Work = Task.CompletedTask;
        internal Task? Stopping;
        internal readonly int Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public IReadOnlyDictionary<string, TrafficCounter> Traffic => traffic;
    public int Connections => Volatile.Read(ref connectionCount);
    public long UnidentifiedConnections => Interlocked.Read(ref unidentified);
    public int Port { get { lock (gate) return session?.Port ?? 0; } }
    public bool Running { get { lock (gate) return session is { Stopping: null } active && !active.Work.IsCompleted; } }
    public bool Paused
    {
        get { lock (gate) return paused; }
        set { lock (gate) { paused = value; ApplyRates(); } }
    }

    public void SetRules(IEnumerable<AppLimit> values)
    {
        var next = new Dictionary<string, AppLimit>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            next[Path.GetFullPath(value.Validate().Path)] = value;
        }
        lock (gate) { rules = next; ApplyRates(); }
    }

    void ApplyRates()
    {
        foreach (var (path, app) in applications) SetRates(path, app);
    }

    void SetRates(string path, Application app)
    {
        var rule = paused ? null : rules.GetValueOrDefault(path);
        app.Upload.SetRate(rule?.Upload ?? 0);
        app.Download.SetRate(rule?.Download ?? 0);
    }

    Application FindApplication(string path)
    {
        lock (gate)
        {
            if (!applications.TryGetValue(path, out var app))
            {
                app = new(traffic.GetOrAdd(path, _ => new()));
                applications.Add(path, app);
                SetRates(path, app);
            }
            return app;
        }
    }

    public void Start(int port = 17861)
    {
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session?.Stopping != null) throw new InvalidOperationException("代理正在停止，请稍后重试。");
            if (session != null) return;
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start(96);
                var created = new Session(listener);
                session = created;
                created.Work = Task.Run(() => AcceptAsync(created));
            }
            catch { listener.Stop(); throw; }
        }
    }

    async Task AcceptAsync(Session current)
    {
        var workers = new List<Task>();
        var token = current.Shutdown.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                workers.RemoveAll(t => t.IsCompleted);
                if (workers.Count == MaxConnections)
                {
                    await Task.WhenAny(workers).WaitAsync(token).ConfigureAwait(false);
                    continue;
                }
                var client = await current.Listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                workers.Add(HandleAsync(client, current.Port, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        finally
        {
            current.Shutdown.Cancel();
            current.Listener.Stop();
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    async Task HandleAsync(TcpClient client, int listenerPort, CancellationToken stopping)
    {
        Interlocked.Increment(ref connectionCount);
        using (client)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            bool committed = false;
            try
            {
                client.NoDelay = true;
                lifetime.CancelAfter(TimeSpan.FromSeconds(20));
                var token = lifetime.Token;
                var source = (IPEndPoint)client.Client.RemoteEndPoint!;
                var destination = (IPEndPoint)client.Client.LocalEndPoint!;
                string? path = null;
                for (int i = 0; i < 4 && path == null; i++)
                {
                    if (i > 0) await Task.Delay(35 * i, token).ConfigureAwait(false);
                    path = WindowsOwner.FindClient(source, destination);
                }
                if (string.IsNullOrWhiteSpace(path))
                {
                    Interlocked.Increment(ref unidentified);
                    throw new ProxyProtocolException(503, "Cannot identify the local client process");
                }
                var app = FindApplication(path);
                var localStream = client.GetStream();
                using var input = new ProxyInput(localStream);
                var request = await ProxyRequest.ReadAsync(input, token).ConfigureAwait(false);
                var provider = Volatile.Read(ref currentUpstream);
                var via = provider == null ? null : await Task.Run(() => ProxyRoute.For(provider, request.Destination), token).WaitAsync(token).ConfigureAwait(false);
                if ((request.Destination.IsLoopback && request.Port == listenerPort) || (via?.IsLoopback == true && via.Port == listenerPort))
                    throw new ProxyProtocolException(502, "The configured route points back to this proxy.");
                using var upstream = new TcpClient { NoDelay = true };
                lifetime.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    await upstream.ConnectAsync(via?.IdnHost.Trim('[', ']') ?? request.Host, via?.Port ?? request.Port, token).ConfigureAwait(false);
                }
                catch (SocketException) when (via != null)
                {
                    throw new ProxyProtocolException(502, "Unable to connect to the configured upstream proxy.");
                }
                var endpoint = (IPEndPoint)upstream.Client.RemoteEndPoint!;
                var remoteAddress = endpoint.Address.IsIPv4MappedToIPv6 ? endpoint.Address.MapToIPv4() : endpoint.Address;
                if (endpoint.Port == listenerPort && remoteAddress.Equals(IPAddress.Loopback))
                    throw new ProxyProtocolException(502, "The configured route points back to this proxy.");

                var remoteStream = upstream.GetStream();
                using var remoteInput = new ProxyInput(remoteStream);
                if (request.Tunnel)
                {
                    if (via != null)
                    {
                        await remoteStream.WriteAsync(request.UpstreamHead(), token).ConfigureAwait(false);
                        int code = 0;
                        for (int interim = 0; interim < 8; interim++)
                        {
                            code = (await ProxyRoute.ReadResponseAsync(remoteInput, token).ConfigureAwait(false)).Status;
                            if (code >= 200) break;
                        }
                        if (code == 407) throw new ProxyProtocolException(407, "The upstream proxy requires authentication. Configure access in that proxy.");
                        if (code is < 200 or >= 300) throw new ProxyProtocolException(502, $"The upstream proxy rejected CONNECT (HTTP {code}).");
                    }
                    await localStream.WriteAsync(Established, token).ConfigureAwait(false);
                    committed = true;
                }
                else
                {
                    await WriteAsync(app, true, via == null ? request.Head : request.UpstreamHead(), remoteStream, lifetime).ConfigureAwait(false);
                    committed = true;
                }
                lifetime.CancelAfter(IdleTimeout);
                var download = !request.Tunnel && via != null
                    ? DownloadThroughProxyAsync(remoteInput, localStream, app, lifetime)
                    : CopyAsync(remoteInput, localStream, app, false, null, lifetime);
                var upload = UploadAsync(request, input, remoteStream, app, lifetime);
                try
                {
                    var first = await Task.WhenAny(download, upload).ConfigureAwait(false);
                    await first.ConfigureAwait(false);
                    if (first == upload)
                    {
                        // HTTP body framing already marks the end of the request.
                        // A FIN here makes some forward proxies cancel a pending response.
                        if (request.Tunnel) HalfClose(upstream);
                        await download.ConfigureAwait(false);
                    }
                    else
                    {
                        HalfClose(client);
                        if (request.Tunnel) await upload.ConfigureAwait(false);
                    }
                }
                finally
                {
                    lifetime.Cancel();
                    try { await Task.WhenAll(download, upload).ConfigureAwait(false); }
                    catch (Exception ex) when (IsConnectionError(ex)) { }
                }
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                if (!committed && !stopping.IsCancellationRequested)
                {
                    int code = ex is ProxyProtocolException protocol ? protocol.Status : ex is OperationCanceledException ? 408 : 502;
                    try
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        string? message = ex is ProxyProtocolException ? ex.Message : null;
                        await client.GetStream().WriteAsync(ErrorResponse(code, message), deadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception writeError) when (IsConnectionError(writeError)) { }
                }
            }
            finally { Interlocked.Decrement(ref connectionCount); }
        }
    }

    static bool IsConnectionError(Exception ex) => ex is IOException or SocketException or OperationCanceledException
        or InvalidOperationException or ArgumentException or FormatException or System.ComponentModel.Win32Exception;

    static byte[] ErrorResponse(int code, string? detail)
    {
        string reason = code switch { 400 => "Bad Request", 407 => "Upstream Proxy Authentication Required", 408 => "Request Timeout",
            431 => "Request Header Fields Too Large", 501 => "Not Implemented", 503 => "Service Unavailable", _ => "Bad Gateway" };
        string message = detail ?? reason;
        string challenge = code == 407 ? "Proxy-Authenticate: FlowDesk-Upstream realm=\"Upstream proxy\"\r\n" : "";
        return Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\n{challenge}Connection: close\r\nContent-Type: text/plain; charset=us-ascii\r\nContent-Length: {Encoding.ASCII.GetByteCount(message)}\r\n\r\n{message}");
    }

    static async Task DownloadThroughProxyAsync(ProxyInput source, Stream target, Application app, CancellationTokenSource lifetime)
    {
        for (int interim = 0; interim < 8; interim++)
        {
            var response = await ProxyRoute.ReadResponseAsync(source, lifetime.Token).ConfigureAwait(false);
            if (response.Status == 407)
            {
                await target.WriteAsync(ErrorResponse(407, "The upstream proxy requires authentication. Configure access in that proxy."), lifetime.Token).ConfigureAwait(false);
                return;
            }
            await WriteAsync(app, false, response.Head, target, lifetime).ConfigureAwait(false);
            if (response.Status >= 200)
            {
                await CopyAsync(source, target, app, false, null, lifetime).ConfigureAwait(false);
                return;
            }
        }
        throw new ProxyProtocolException(502, "Too many interim responses from the upstream proxy.");
    }

    static void HalfClose(TcpClient client)
    {
        try { client.Client.Shutdown(SocketShutdown.Send); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    static async Task UploadAsync(ProxyRequest request, ProxyInput source, Stream target, Application app, CancellationTokenSource lifetime)
    {
        if (!request.Chunked)
        {
            await CopyAsync(source, target, app, true, request.Tunnel ? null : request.Length, lifetime).ConfigureAwait(false);
            return;
        }
        while (true)
        {
            string line = await source.LineAsync(lifetime.Token).ConfigureAwait(false);
            int extension = line.IndexOf(';');
            string hex = extension < 0 ? line : line[..extension];
            if (hex.Length == 0 || !long.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size) || size < 0)
                throw new ProxyProtocolException(400, "Invalid chunk size");
            if (size == 0)
            {
                // No trailer fields are advertised or relayed.
                await WriteAsync(app, true, EndChunks, target, lifetime).ConfigureAwait(false);
                return;
            }
            await WriteAsync(app, true, Encoding.ASCII.GetBytes(size.ToString("x", CultureInfo.InvariantCulture) + "\r\n"), target, lifetime).ConfigureAwait(false);
            await CopyAsync(source, target, app, true, size, lifetime).ConfigureAwait(false);
            if ((await source.LineAsync(lifetime.Token).ConfigureAwait(false)).Length != 0)
                throw new ProxyProtocolException(400, "Invalid chunk ending");
            await WriteAsync(app, true, CrLf, target, lifetime).ConfigureAwait(false);
        }
    }

    static async Task CopyAsync(ProxyInput source, Stream destination, Application app, bool upload, long? bytes, CancellationTokenSource lifetime)
    {
        if (bytes == 0) return;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (bytes != 0)
            {
                int maximum = (int)Math.Min(buffer.Length, bytes ?? buffer.Length);
                int count = await source.ReadAsync(buffer.AsMemory(0, maximum), lifetime.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (bytes.HasValue) throw new EndOfStreamException();
                    return;
                }
                await WriteAsync(app, upload, buffer.AsMemory(0, count), destination, lifetime).ConfigureAwait(false);
                if (bytes.HasValue) bytes -= count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    static async Task WriteAsync(Application app, bool upload, ReadOnlyMemory<byte> data, Stream destination, CancellationTokenSource lifetime)
    {
        var lane = upload ? app.Upload : app.Download;
        while (!data.IsEmpty)
        {
            int bytes = await lane.AllowAsync(data.Length, lifetime.Token).ConfigureAwait(false);
            await destination.WriteAsync(data[..bytes], lifetime.Token).ConfigureAwait(false);
            app.Counter.Add(upload, bytes);
            data = data[bytes..];
            lifetime.CancelAfter(IdleTimeout);
        }
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            if (session == null) return Task.CompletedTask;
            var current = session;
            if (current.Stopping != null) return current.Stopping;
            current.Shutdown.Cancel();
            current.Listener.Stop();
            return current.Stopping = FinishStopAsync(current);
        }
    }

    async Task FinishStopAsync(Session current)
    {
        try { await current.Work.ConfigureAwait(false); }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(session, current)) session = null;
                current.Shutdown.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        await StopAsync().ConfigureAwait(false);
    }
}
