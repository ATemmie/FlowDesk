using System.Net;
using System.Text.RegularExpressions;

namespace Flow.Desktop;

// Resolve with the captured settings, even after WinINet points at FlowDesk.
internal sealed class FrozenProxy : IWebProxy
{
    readonly Dictionary<string,string> entries = new(StringComparer.OrdinalIgnoreCase);
    readonly string? all;
    readonly bool manual, bypassLocalNames, implicitLoopback;
    readonly List<Regex> wildcards = [];
    readonly List<IPNetwork> networks = [];
    public ICredentials? Credentials { get => null; set => throw new NotSupportedException(); }

    public FrozenProxy(ProxySnapshot original)
    {
        if ((original.Flags & ~3) != 0) throw new NotSupportedException("当前启用了 PAC、自动检测或其他代理配置。请使用专用浏览器模式。");
        manual=(original.Flags&2)!=0;
        if (!manual) return;
        string spec=original.Server.Trim();
        if (spec.Length==0) throw new NotSupportedException("Windows 的手动代理地址为空。");
        if (!spec.Contains('=')) all=spec;
        else
        {
            foreach (var item in spec.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                int split=item.IndexOf('=');
                if(split<=0 || split==item.Length-1 || !entries.TryAdd(item[..split].Trim(),item[(split+1)..].Trim()))
                    throw new NotSupportedException("当前手动代理的格式暂不支持。");
            }
        }
        foreach(var protocol in new[]{"http","https"})
        {
            var route=Entry(protocol);
            if(route!=null) Parse(route);
            else if(entries.ContainsKey("socks")) throw new NotSupportedException("当前配置需要 SOCKS 上游。此模式支持 HTTP 上游。");
        }
        bool subtractLoopback=false;
        foreach(var bypass in original.Bypass.Split([';',' ', '\t'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            if(bypass.Equals("<local>",StringComparison.OrdinalIgnoreCase)){bypassLocalNames=true;continue;}
            if(bypass.Equals("<-loopback>",StringComparison.OrdinalIgnoreCase)){subtractLoopback=true;continue;}
            if(IPNetwork.TryParse(bypass,out var subnet)){networks.Add(subnet);continue;}
            string pattern=bypass;
            if(pattern.StartsWith('.')) pattern="*"+pattern;
            if(pattern.Contains('<') || pattern.Contains('>') || pattern.Replace("://","").Contains('/'))
                throw new NotSupportedException("系统代理包含暂不支持的绕过规则。");
            string regex=Regex.Escape(pattern).Replace(@"\*",".*").Replace(@"\?",".");
            wildcards.Add(new Regex("^"+regex+"$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking));
        }
        implicitLoopback=!subtractLoopback;
    }
    string? Entry(string scheme) => all ?? entries.GetValueOrDefault(scheme);
    static Uri Parse(string route)
    {
        if(route.Contains(';') || route.Contains(',') || route.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(route.Contains("://")?route:"http://"+route,UriKind.Absolute,out var uri) ||
            uri.Scheme!="http" || uri.Host.Length==0 || uri.UserInfo.Length!=0 || uri.AbsolutePath!="/" ||
            uri.Query.Length!=0 || uri.Fragment.Length!=0 || uri.Port<=0)
            throw new NotSupportedException("当前上游包含身份凭据、多个候选地址或不支持的协议。");
        return uri;
    }
    public Uri GetProxy(Uri destination) => IsBypassed(destination)?destination:Parse(Entry(destination.Scheme)!);
    public bool IsBypassed(Uri destination)
    {
        if(!manual || Entry(destination.Scheme)==null) return true;
        if(implicitLoopback && destination.IsLoopback) return true;
        string host=destination.IdnHost.Trim('[',']');
        bool ip=IPAddress.TryParse(host,out var address);
        if(bypassLocalNames && !ip && !host.Contains('.')) return true;
        if(ip && networks.Any(n=>n.Contains(address!))) return true;
        string name=destination.HostNameType==UriHostNameType.IPv6?"["+host+"]":host;
        string withPort=name+":"+destination.Port;
        return wildcards.Any(r=>r.IsMatch(name)||r.IsMatch(withPort)||r.IsMatch(destination.Scheme+"://"+name)||r.IsMatch(destination.Scheme+"://"+withPort));
    }
    public string LocalServer(int port)
    {
        if(port is <1 or >65535) throw new ArgumentOutOfRangeException(nameof(port));
        string loop="127.0.0.1:"+port;
        foreach(var scheme in new[]{"http","https"})
            if(manual && Entry(scheme) is string raw && Parse(raw) is var relay && relay.IsLoopback && relay.Port==port)
                throw new InvalidOperationException("当前代理已经指向同一端口，无法再次接入。");
        // WinINet's non-web protocol settings remain outside our HTTP forwarder.
        var parts=new List<string>{"http="+loop,"https="+loop};
        if(all!=null){parts.Add("ftp="+all);parts.Add("gopher="+all);}
        foreach(var (key,value) in entries)
            if(!key.Equals("http",StringComparison.OrdinalIgnoreCase)&&!key.Equals("https",StringComparison.OrdinalIgnoreCase))
                parts.Add(key+"="+value);
        return string.Join(';',parts);
    }
}

internal sealed class ProxyTakeover(IProxySettings store, ProxySnapshot original, int port)
{
    internal readonly ProxySnapshot Target=original with {Flags=original.Flags|3,Server=new FrozenProxy(original).LocalServer(port)};
    bool attempted;
    public bool IsCurrent()
    {
        var current=store.Read();
        return current.Flags==Target.Flags && current.Server.Equals(Target.Server,StringComparison.OrdinalIgnoreCase);
    }
    public void Attach()
    {
        if(store.Read()!=original) throw new InvalidOperationException("代理设置已被其他程序更改，请重新接入。");
        attempted=true;
        try
        {
            store.Write(Target.Flags,Target.Server);
            if(!IsCurrent()) throw new InvalidOperationException("Windows 没有确认带宽台的代理地址。");
        }
        catch { Release(); throw; }
    }
    public void Release()
    {
        if(!attempted) return;
        if(IsCurrent())
        {
            // Bypass and PAC are never written, including when another app
            // adjusted them during the lease.
            store.Write(original.Flags,original.Server);
            var actual=store.Read();
            if(actual.Flags!=original.Flags || !actual.Server.Equals(original.Server,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Windows 未确认恢复原代理设置。");
        }
        attempted=false;
    }
}
