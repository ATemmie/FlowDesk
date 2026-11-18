using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Flow.Core;

public static class WindowsOwner
{
    internal readonly record struct SocketPair(IPEndPoint Local, IPEndPoint? Remote);
    sealed class Table
    {
        public readonly object Gate = new();
        public Dictionary<SocketPair, uint> Pids = [];
        public Dictionary<uint, string?> Images = [];
        public long Timestamp = -1;
    }
    static readonly Table[] tables = [new(), new(), new(), new()];

    // The proxy passes the accepted socket's remote endpoint first.
    public static string? FindClient(IPEndPoint client, IPEndPoint listener)
        => Resolve(ProtocolType.Tcp, client, listener, freshOnMiss: true);

    internal static string? Resolve(ProtocolType protocol, IPEndPoint local, IPEndPoint remote, bool freshOnMiss = false)
    {
        if (!OperatingSystem.IsWindows()) return null;
        local = Normalize(local);
        remote = Normalize(remote);
        bool tcp = protocol == ProtocolType.Tcp;
        bool ipv6 = local.AddressFamily == AddressFamily.InterNetworkV6;
        var table = tables[(tcp ? 0 : 2) + (ipv6 ? 1 : 0)];
        var key = new SocketPair(local, tcp ? remote : null);
        lock (table.Gate)
        {
            var age = Environment.TickCount64 - table.Timestamp;
            var pid = FindPid(table.Pids, key);
            if (table.Timestamp < 0 || age >= 200 || pid == 0 && (freshOnMiss || age >= 30))
            {
                // Entries can vanish during a query; never reuse a stale owner on lookup errors.
                try { table.Pids = ReadTable(tcp, ipv6); }
                catch (Win32Exception) { table.Pids.Clear(); }
                table.Images.Clear();
                table.Timestamp = Environment.TickCount64;
                pid = FindPid(table.Pids, key);
            }
            if (pid == 0) return null;
            if (!table.Images.TryGetValue(pid, out var image))
                table.Images[pid] = image = ReadImage(pid);
            return image;
        }
    }

    static uint FindPid(Dictionary<SocketPair, uint> pids, SocketPair pair)
    {
        if (pids.TryGetValue(pair, out uint pid)) return pid;
        if (pair.Remote is not null) return 0;
        var any = pair.Local.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        return pids.GetValueOrDefault(new(new(any, pair.Local.Port), null));
    }

    static IPEndPoint Normalize(IPEndPoint endpoint)
    {
        if (endpoint.Address.IsIPv4MappedToIPv6) return new(endpoint.Address.MapToIPv4(), endpoint.Port);
        if (endpoint.AddressFamily == AddressFamily.InterNetworkV6 && endpoint.Address.ScopeId != 0)
            return new(new IPAddress(endpoint.Address.GetAddressBytes()), endpoint.Port);
        return endpoint;
    }

    public static Dictionary<string,int> EstablishedApps()
    {
        var counts = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<uint,string?>();
        foreach (bool ipv6 in new[] { false, true })
        {
            Dictionary<SocketPair,uint> entries;
            try { entries=ReadTable(true,ipv6,establishedOnly:true); }
            catch(Win32Exception) { continue; }
            foreach(uint pid in entries.Values)
            {
                if(pid==0 || pid==Environment.ProcessId) continue;
                if(!names.TryGetValue(pid,out string? path)) names[pid]=path=ReadImage(pid);
                if(path!=null) counts[path]=counts.GetValueOrDefault(path)+1;
            }
        }
        return counts;
    }
    static Dictionary<SocketPair, uint> ReadTable(bool tcp, bool ipv6,bool establishedOnly=false)
    {
        uint size = 0;
        uint Query(nint buffer) => tcp
            ? GetExtendedTcpTable(buffer, ref size, false, ipv6 ? 23 : 2, 5, 0)
            : GetExtendedUdpTable(buffer, ref size, false, ipv6 ? 23 : 2, 1, 0);
        uint status = Query(0);
        int rowBytes = tcp ? (ipv6 ? 56 : 24) : (ipv6 ? 28 : 12);
        for (int attempt = 0; status == 122 && attempt < 5; attempt++)
        {
            int capacity = checked((int)size);
            var buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                status = Query(buffer);
                if (status != 0) continue;
                var result = new Dictionary<SocketPair, uint>();
                int rows = Marshal.ReadInt32(buffer);
                if (rows < 0 || rows > (capacity - 4) / rowBytes) throw new Win32Exception(13);
                var row = new byte[rowBytes];
                for (int index = 0; index < rows; index++)
                {
                    Marshal.Copy(buffer + 4 + index * rowBytes, row, 0, rowBytes);
                    if(establishedOnly && BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(ipv6?48:0))!=5) continue;
                    var source = ReadEndpoint(row, ipv6, tcp && !ipv6 ? 4 : 0);
                    var destination = tcp ? ReadEndpoint(row, ipv6, ipv6 ? 24 : 12) : null;
                    var pair = new SocketPair(source, destination);
                    uint owner = BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(rowBytes - 4));
                    // SO_REUSEADDR can make UDP ownership ambiguous.
                    if (!result.TryAdd(pair, owner) && result[pair] != owner) result[pair] = 0;
                }
                return result;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        if (status == 0) return [];
        throw new Win32Exception((int)status);
    }

    static IPEndPoint ReadEndpoint(byte[] row, bool ipv6, int offset)
    {
        var ip = new IPAddress(row.AsSpan(offset, ipv6 ? 16 : 4));
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(offset + (ipv6 ? 20 : 4)));
        return Normalize(new(ip, port));
    }

    static string? ReadImage(uint pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return null;
        int size = 32768;
        var path = new StringBuilder(size);
        return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : null;
    }

    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(nint buffer, ref uint size, bool sort, int family, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedUdpTable(nint buffer, ref uint size, bool sort, int family, int tableClass, uint reserved);
    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
}
