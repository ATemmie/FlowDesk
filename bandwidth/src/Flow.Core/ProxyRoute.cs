using System.Globalization;
using System.Net;
using System.Text;

namespace Flow.Core;

internal static class ProxyRoute
{
    public static Uri? For(IWebProxy? provider, Uri destination)
    {
        if (provider == null) return null;
        try
        {
            if (provider.IsBypassed(destination)) return null;
            var relay = provider.GetProxy(destination);
            if (relay == destination) return null; // IWebProxy's documented DIRECT result.
            if (relay == null) throw new ProxyProtocolException(502, "The configured upstream proxy did not provide a route.");
            if (!relay.IsAbsoluteUri || relay.Scheme != "http" || relay.Port < 1 || relay.Host.Length == 0 ||
                relay.UserInfo.Length != 0 || relay.AbsolutePath != "/" || relay.Query.Length != 0 || relay.Fragment.Length != 0)
                throw new ProxyProtocolException(502, "Unsupported upstream proxy. Configure an HTTP proxy without embedded credentials.");
            return relay;
        }
        catch (ProxyProtocolException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new ProxyProtocolException(502, "Windows could not resolve the configured upstream proxy.");
        }
    }

    public static async Task<(int Status, byte[] Head)> ReadResponseAsync(ProxyInput input, CancellationToken token)
    {
        string first = await input.LineAsync(token).ConfigureAwait(false);
        var parts = first.Split(' ', 3);
        if (parts.Length < 2 || parts[0] is not ("HTTP/1.1" or "HTTP/1.0") ||
            parts[1].Length != 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status) ||
            status is < 100 or > 599)
            throw new ProxyProtocolException(502, "Invalid upstream proxy response.");
        var headers = new StringBuilder(first).Append("\r\n");
        for (int n = 0; n < 128 && headers.Length <= 32768; n++)
        {
            var line = await input.LineAsync(token).ConfigureAwait(false);
            headers.Append(line).Append("\r\n");
            if (line.Length == 0) return (status, Encoding.Latin1.GetBytes(headers.ToString()));
        }
        throw new ProxyProtocolException(502, "Upstream response headers too large.");
    }
}
