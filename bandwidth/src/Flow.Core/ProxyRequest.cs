using System.Buffers;
using System.Globalization;
using System.Text;

namespace Flow.Core;

internal sealed class ProxyProtocolException(int status, string message) : IOException(message)
{
    public int Status { get; } = status;
}

// Keep bytes read past the request headers: browsers can send a POST body or
// the start of a tunnel immediately, in the same TCP read as the headers.
internal sealed class ProxyInput(Stream stream) : IDisposable
{
    const int MaxLine = 8192;
    byte[]? buffer;
    int offset, count;

    public void Dispose()
    {
        // Headers may contain credentials. Clear the buffer before reuse.
        if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        buffer = null;
    }

    public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
    {
        if (offset == count) return stream.ReadAsync(destination, token);
        int size = Math.Min(destination.Length, count - offset);
        buffer!.AsMemory(offset, size).CopyTo(destination);
        offset += size;
        return new(size);
    }

    public async ValueTask<string> LineAsync(CancellationToken token)
    {
        // Direct downloads never parse a header on the upstream side.
        buffer ??= ArrayPool<byte>.Shared.Rent(MaxLine);
        MemoryStream? split = null;
        while (true)
        {
            if (offset == count)
            {
                count = await stream.ReadAsync(buffer.AsMemory(0, MaxLine), token).ConfigureAwait(false);
                offset = 0;
                if (count == 0) throw new EndOfStreamException();
            }
            int end = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
            int bytes = end < 0 ? count - offset : end - offset;
            if ((split?.Length ?? 0) + bytes > MaxLine)
                throw new ProxyProtocolException(431, "Request header line too large");
            if (end < 0)
            {
                (split ??= new MemoryStream()).Write(buffer, offset, bytes);
                offset = count;
                continue;
            }
            int start = offset;
            offset = end + 1;
            if (split == null) return DecodeLine(buffer.AsSpan(start, bytes));
            split.Write(buffer, start, bytes);
            return DecodeLine(split.GetBuffer().AsSpan(0, (int)split.Length));
        }
    }

    static string DecodeLine(ReadOnlySpan<byte> line)
    {
        if (line.IsEmpty || line[^1] != '\r')
            throw new ProxyProtocolException(400, "Invalid HTTP line ending");
        return Encoding.Latin1.GetString(line[..^1]);
    }
}

internal sealed record ProxyRequest(Uri Destination, string Host, int Port, bool Tunnel, byte[] Head, long Length, bool Chunked)
{
    string HostLiteral => Destination.HostNameType == UriHostNameType.IPv6 ? "[" + Host + "]" : Host;

    public byte[] UpstreamHead()
    {
        if (Tunnel)
        {
            string authority = HostLiteral + ":" + Port.ToString(CultureInfo.InvariantCulture);
            return Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
        }
        int pathStart = Array.IndexOf(Head, (byte)' ') + 1;
        var prefix = Encoding.ASCII.GetBytes("http://" + HostLiteral + (Destination.IsDefaultPort ? "" : ":" + Port));
        var absolute = new byte[Head.Length + prefix.Length];
        Head.AsSpan(0, pathStart).CopyTo(absolute);
        prefix.CopyTo(absolute, pathStart);
        Head.AsSpan(pathStart).CopyTo(absolute.AsSpan(pathStart + prefix.Length));
        return absolute;
    }
    static bool Token(ReadOnlySpan<char> name)
    {
        foreach (char c in name)
            if (!char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_".Contains(c) && c != (char)96 && c is not ('|' or '~'))
                return false;
        return !name.IsEmpty;
    }

    static bool InvalidHeaderValue(ReadOnlySpan<char> value)
    {
        foreach (char c in value)
            if (c < ' ' && c != '\t' || c == 127) return true;
        return false;
    }

    public static async Task<ProxyRequest> ReadAsync(ProxyInput input, CancellationToken token)
    {
        string requestLine = await input.LineAsync(token).ConfigureAwait(false);
        var parts = requestLine.Split(' ');
        if (parts.Length != 3 || !Token(parts[0]) || parts[2] is not ("HTTP/1.1" or "HTTP/1.0"))
            throw new ProxyProtocolException(400, "Invalid request line");
        string method = parts[0], target = parts[1];
        bool tunnel = method == "CONNECT";
        var headers = new List<KeyValuePair<string, string>>();
        int total = requestLine.Length, headerCount = 0;
        while (true)
        {
            string line = await input.LineAsync(token).ConfigureAwait(false);
            if (line.Length == 0) break;
            total += line.Length + 2;
            if (total > 32768 || ++headerCount > 128) throw new ProxyProtocolException(431, "Request headers too large");
            int colon = line.IndexOf(':');
            if (colon <= 0 || !Token(line.AsSpan(0, colon)) || InvalidHeaderValue(line.AsSpan(colon + 1)))
                throw new ProxyProtocolException(400, "Invalid request header");
            if (!tunnel) headers.Add(new(line[..colon], line.AsSpan(colon + 1).Trim(" \t").ToString()));
        }

        if (target.Any(c => c <= ' ' || c == '\\' || c == 127) || target.Contains('#'))
            throw new ProxyProtocolException(400, "Invalid request target");
        if (tunnel)
        {
            int colon = target.LastIndexOf(':');
            if (colon <= 0 || target.IndexOfAny(['/', '?', '@']) >= 0 ||
                !int.TryParse(target[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
                throw new ProxyProtocolException(400, "CONNECT requires host and port");
        }
        if (!Uri.TryCreate(tunnel ? "https://" + target : target, UriKind.Absolute, out var uri) ||
            uri.Scheme != (tunnel ? Uri.UriSchemeHttps : Uri.UriSchemeHttp) || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || uri.Port < 1)
            throw new ProxyProtocolException(400, "Use an absolute HTTP URL or CONNECT");
        string host = uri.IdnHost.Trim('[', ']');
        if (tunnel) return new(uri, host, uri.Port, true, [], 0, false);

        IEnumerable<string> Values(string key) => headers.Where(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Select(p => p.Value);
        var lengths = Values("Content-Length").ToArray();
        var transfers = Values("Transfer-Encoding").ToArray();
        long length = 0;
        if (lengths.Length > 1 || (lengths.Length == 1 && (!long.TryParse(lengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out length) || length < 0)) ||
            (lengths.Length > 0 && transfers.Length > 0)) throw new ProxyProtocolException(400, "Invalid request body framing");
        if (transfers.Length > 0 && (transfers.Length != 1 || !transfers[0].Equals("chunked", StringComparison.OrdinalIgnoreCase)))
            throw new ProxyProtocolException(501, "Unsupported request transfer encoding");
        if (Values("Upgrade").Any()) throw new ProxyProtocolException(501, "Use CONNECT for protocol upgrades");
        if (Values("Host").Count() > 1) throw new ProxyProtocolException(400, "Multiple Host headers");

        var omit = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Host", "Connection", "Proxy-Connection", "Proxy-Authorization", "Proxy-Authenticate", "Keep-Alive", "TE", "Trailer", "Content-Length", "Transfer-Encoding", "Upgrade" };
        foreach (var connection in Values("Connection"))
            foreach (var name in connection.Split(',', StringSplitOptions.TrimEntries)) omit.Add(name);
        string hostHeader = uri.HostNameType == UriHostNameType.IPv6 ? "[" + host + "]" : host;
        var head = new StringBuilder().Append(method).Append(' ').Append(uri.PathAndQuery).Append(" HTTP/1.1\r\nHost: ")
            .Append(hostHeader).Append(uri.IsDefaultPort ? "" : ":" + uri.Port).Append("\r\n");
        foreach (var pair in headers)
            if (!omit.Contains(pair.Key)) head.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
        if (lengths.Length != 0) head.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (transfers.Length != 0) head.Append("Transfer-Encoding: chunked\r\n");
        head.Append("Connection: close\r\n\r\n");
        return new(uri, host, uri.Port, false, Encoding.Latin1.GetBytes(head.ToString()), length, transfers.Length != 0);
    }
}
