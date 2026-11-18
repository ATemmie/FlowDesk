using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Flow.Core;

namespace Flow.Desktop;

internal static class LocalCheck
{
    public static async Task<string> RunAsync(CancellationToken token)
    {
        const int size = 512 * 1024;
        const int downRate=256*1024, upRate=128*1024;
        var bytes = new byte[size];
        new Random(29).NextBytes(bytes);
        await using var proxy = new ProxyEngine();
        proxy.SetRules([new(Environment.ProcessPath!, downRate, upRate)]);
        proxy.Start(0);
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        int port = ((IPEndPoint)origin.LocalEndpoint).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port, token);
        var target = client.GetStream();
        var serverTask = origin.AcceptTcpClientAsync(token);
        await target.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{port} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"), token);
        var head = new List<byte>();
        var single = new byte[1];
        while (head.Count < 4096)
        {
            await target.ReadExactlyAsync(single, token); head.Add(single[0]);
            if (head.Count >= 4 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10) break;
        }
        if (!Encoding.ASCII.GetString(head.ToArray()).StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
            throw new IOException("测速连接未能通过代理。");
        using var peer = await serverTask;
        var source = peer.GetStream();
        var received = new byte[size];
        var warmup=bytes.AsMemory(0,64*1024);
        await target.WriteAsync(warmup,token); await source.ReadExactlyAsync(received.AsMemory(0,warmup.Length),token);
        var timer = Stopwatch.StartNew();
        var uploadWrite = target.WriteAsync(bytes, token);
        await source.ReadExactlyAsync(received, token); await uploadWrite;
        double up = size / timer.Elapsed.TotalSeconds;
        if (!bytes.AsSpan().SequenceEqual(received)) throw new IOException("上传数据校验失败。");
        await source.WriteAsync(warmup,token); await target.ReadExactlyAsync(received.AsMemory(0,warmup.Length),token);
        timer.Restart();
        var downWrite = source.WriteAsync(bytes, token);
        await target.ReadExactlyAsync(received, token); await downWrite;
        double down = size / timer.Elapsed.TotalSeconds;
        if (!bytes.AsSpan().SequenceEqual(received)) throw new IOException("下载数据校验失败。");
        bool ok = down > downRate * .75 && down < downRate * 1.25 && up > upRate * .75 && up < upRate * 1.25;
        return $"{(ok ? "测速通过" : "实测偏离目标")}  ·  下载 {down/1024:0} / 256 KiB/s   ·   上传 {up/1024:0} / 128 KiB/s   ·   数据校验通过";
    }
}
