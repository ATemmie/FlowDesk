using System.Globalization;
using System.Text;

namespace Flow.Core;

internal sealed class ProxyProtocolException(int status, string message) : IOException(message)
{
    public int Status { get; } = status;
}

// Keep bytes read past the request headers: browsers can send a POST body or
// the start of a tunnel immediately, in the same TCP read as the headers.
internal sealed class ProxyInput(Stream stream)
{
    readonly byte[] buffer = new byte[8192];
    int offset, count;

    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
    {
        if (offset == count) return await stream.ReadAsync(destination, token).ConfigureAwait(false);
        int size = Math.Min(destination.Length, count - offset);
        buffer.AsMemory(offset, size).CopyTo(destination);
        offset += size;
        return size;
    }

    public async ValueTask<string> LineAsync(CancellationToken token)
    {
        using var line = new MemoryStream();
        while (line.Length <= 8192)
        {
            if (offset == count)
            {
                count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                offset = 0;
                if (count == 0) throw new EndOfStreamException();
            }
            int end = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
            int bytes = end < 0 ? count - offset : end - offset;
            line.Write(buffer, offset, bytes);
            offset += bytes;
            if (line.Length > 8192) break;
            if (end >= 0)
            {
                offset++;
                int length = (int)line.Length;
                var data = line.GetBuffer();
                if (length == 0 || data[length - 1] != '\r')
                    throw new ProxyProtocolException(400, "Invalid HTTP line ending");
                return Encoding.Latin1.GetString(data, 0, length - 1);
            }
        }
        throw new ProxyProtocolException(431, "Request header line too large");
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
    static bool Token(string name) => name.Length > 0 && name.All(c =>
        char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_".Contains(c) || c == (char)96 || c is '|' or '~');

    public static async Task<ProxyRequest> ReadAsync(ProxyInput input, CancellationToken token)
    {
        string requestLine = await input.LineAsync(token).ConfigureAwait(false);
        var parts = requestLine.Split(' ');
        if (parts.Length != 3 || !Token(parts[0]) || parts[2] is not ("HTTP/1.1" or "HTTP/1.0"))
            throw new ProxyProtocolException(400, "Invalid request line");
        var headers = new List<KeyValuePair<string, string>>();
        int total = requestLine.Length;
        while (true)
        {
            string line = await input.LineAsync(token).ConfigureAwait(false);
            if (line.Length == 0) break;
            total += line.Length + 2;
            if (total > 32768 || headers.Count >= 128) throw new ProxyProtocolException(431, "Request headers too large");
            int colon = line.IndexOf(':');
            if (colon <= 0 || !Token(line[..colon])) throw new ProxyProtocolException(400, "Invalid request header");
            string value = line[(colon + 1)..].Trim(' ', '\t');
            if (value.Any(c => c < ' ' && c != '\t' || c == 127))
                throw new ProxyProtocolException(400, "Invalid request header");
            headers.Add(new(line[..colon], value));
        }

        string method = parts[0], target = parts[1];
        bool tunnel = method == "CONNECT";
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
