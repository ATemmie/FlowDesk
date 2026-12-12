using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Flow.Core;

public static class WindowsOwner
{
    // A value key avoids creating two IPAddress and two IPEndPoint objects for
    // every connection. Use IPv4-mapped bits for IPv4 and ignore IPv6 scope,
    // matching the normalization of the native rows and the socket lookups.
    readonly record struct SocketPair(UInt128 Local, UInt128 Remote, ushort LocalPort, ushort RemotePort);
    const ulong IPv4Prefix = 0xFFFF00000000;
    static UInt128 Address(ReadOnlySpan<byte> bytes) => bytes.Length == 4
        ? IPv4Prefix | BinaryPrimitives.ReadUInt32BigEndian(bytes)
        : BinaryPrimitives.ReadUInt128BigEndian(bytes);

    static UInt128 Address(IPAddress ip)
    {
        Span<byte> bytes = stackalloc byte[16];
        ip.TryWriteBytes(bytes, out int length);
        return Address(bytes[..length]);
    }

    sealed class Table
    {
        public readonly object Gate = new();
        public readonly Dictionary<SocketPair, uint> Pids = [];
        public readonly Dictionary<uint, string?> Images = [];
        public long Timestamp = -1;
    }
    static readonly Table[] tables = [new(), new(), new(), new()];
    static readonly int[] tableSizeHints = new int[4];
    static int TableIndex(bool tcp, bool ipv6) => (tcp ? 0 : 2) + (ipv6 ? 1 : 0);

    // The proxy passes the accepted socket's remote endpoint first.
    public static string? FindClient(IPEndPoint client, IPEndPoint listener)
        => Resolve(ProtocolType.Tcp, client, listener, freshOnMiss: true);

    internal static string? Resolve(ProtocolType protocol, IPEndPoint local, IPEndPoint remote, bool freshOnMiss = false)
    {
        if (!OperatingSystem.IsWindows()) return null;
        bool tcp = protocol == ProtocolType.Tcp;
        bool ipv6 = local.AddressFamily == AddressFamily.InterNetworkV6 && !local.Address.IsIPv4MappedToIPv6;
        var table = tables[TableIndex(tcp, ipv6)];
        var key = new SocketPair(Address(local.Address), tcp ? Address(remote.Address) : 0,
                                 (ushort)local.Port, tcp ? (ushort)remote.Port : (ushort)0);
        lock (table.Gate)
        {
            var age = Environment.TickCount64 - table.Timestamp;
            var pid = FindPid(table.Pids, key, tcp, ipv6);
            if (table.Timestamp < 0 || age >= 200 || pid == 0 && (freshOnMiss || age >= 30))
            {
                // Entries can vanish during a query; never reuse a stale owner on lookup errors.
                try { ReadTable(table.Pids, tcp, ipv6); }
                catch (Win32Exception) { table.Pids.Clear(); }
                table.Images.Clear();
                table.Timestamp = Environment.TickCount64;
                pid = FindPid(table.Pids, key, tcp, ipv6);
            }
            if (pid == 0) return null;
            if (!table.Images.TryGetValue(pid, out var image))
                table.Images[pid] = image = ReadImage(pid);
            return image;
        }
    }

    static uint FindPid(Dictionary<SocketPair, uint> pids, SocketPair pair, bool tcp, bool ipv6)
    {
        if (pids.TryGetValue(pair, out uint pid)) return pid;
        if (tcp) return 0;
        return pids.GetValueOrDefault(pair with { Local = ipv6 ? 0UL : IPv4Prefix });
    }

    // Keep the UI enumeration separate from the proxy's owner cache and lock.
    static readonly Dictionary<SocketPair, uint> established = [];
    public static Dictionary<string,int> EstablishedApps()
    {
        var counts = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<uint,string?>();
        lock (established)
        {
            for (int family = 0; family < 2; family++)
            {
                try { ReadTable(established, true, family == 1, establishedOnly: true); }
                catch (Win32Exception) { continue; }
                foreach (uint pid in established.Values)
                {
                    if (pid == 0 || pid == Environment.ProcessId) continue;
                    if (!names.TryGetValue(pid, out string? path)) names[pid] = path = ReadImage(pid);
                    if (path != null) counts[path] = counts.GetValueOrDefault(path) + 1;
                }
            }
            established.Clear();
        }
        return counts;
    }

    static void ReadTable(Dictionary<SocketPair, uint> result, bool tcp, bool ipv6, bool establishedOnly = false)
    {
        result.Clear();
        // Try a typical table directly. Querying for the size first makes
        // Windows walk all sockets twice, even for very small tables.
        int slot = TableIndex(tcp, ipv6);
        uint size = (uint)Math.Max(32 * 1024, Volatile.Read(ref tableSizeHints[slot]));
        int rowBytes = tcp ? (ipv6 ? 56 : 24) : (ipv6 ? 28 : 12);
        int addressBytes = ipv6 ? 16 : 4;
        int source = tcp && !ipv6 ? 4 : 0;
        int destination = ipv6 ? 24 : 12;
        int portOffset = ipv6 ? 20 : 4;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(checked((int)size));
            try
            {
                size = (uint)buffer.Length;
                uint status = tcp
                    ? GetExtendedTcpTable(buffer, ref size, false, ipv6 ? 23 : 2, 5, 0)
                    : GetExtendedUdpTable(buffer, ref size, false, ipv6 ? 23 : 2, 1, 0);
                if (status == 122) continue;
                if (status != 0) throw new Win32Exception((int)status);
                int rows = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                if (rows < 0 || rows > (buffer.Length - 4) / rowBytes) throw new Win32Exception(13);
                // Bursts of short connections leave many TIME_WAIT rows. Keep a
                // size hint (never the rows) so the next scan usually fits too.
                Volatile.Write(ref tableSizeHints[slot], Math.Min(rows * rowBytes, 4 * 1024 * 1024) + 1024);
                if (!establishedOnly) result.EnsureCapacity(rows);
                for (int index = 0; index < rows; index++)
                {
                    var row = buffer.AsSpan(4 + index * rowBytes, rowBytes);
                    if (establishedOnly && BinaryPrimitives.ReadUInt32LittleEndian(row[(ipv6 ? 48 : 0)..]) != 5) continue;
                    var pair = new SocketPair(
                        Address(row.Slice(source, addressBytes)),
                        tcp ? Address(row.Slice(destination, addressBytes)) : 0,
                        BinaryPrimitives.ReadUInt16BigEndian(row[(source + portOffset)..]),
                        tcp ? BinaryPrimitives.ReadUInt16BigEndian(row[(destination + portOffset)..]) : (ushort)0);
                    uint owner = BinaryPrimitives.ReadUInt32LittleEndian(row[^4..]);
                    // SO_REUSEADDR can make UDP ownership ambiguous.
                    if (!result.TryAdd(pair, owner) && result[pair] != owner) result[pair] = 0;
                }
                return;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        throw new Win32Exception(122);
    }

    public static string? ReadImage(uint pid) => ReadImage(pid, null);

    public static string? ReadImage(uint pid, Dictionary<string,int>? priorPaths)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return null;
        // Most paths fit in 512 chars. Retry the same handle for long paths,
        // never cache a PID across snapshots where Windows may reuse it.
        int capacity = 512;
        while (true)
        {
            var buffer = ArrayPool<char>.Shared.Rent(capacity);
            try
            {
                int size = capacity;
                if (QueryFullProcessImageName(process, 0, buffer, ref size))
                {
                    // Reuse only a path confirmed by the current OS query, never an old PID mapping.
                    if (priorPaths != null && priorPaths.GetAlternateLookup<ReadOnlySpan<char>>()
                        .TryGetValue(buffer.AsSpan(0,size),out string? path,out _)) return path;
                    return new string(buffer, 0, size);
                }
                if (capacity == 32768 || Marshal.GetLastPInvokeError() != 122) return null;
                capacity = 32768;
            }
            finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
        }
    }

    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable([Out] byte[] buffer, ref uint size, bool sort, int family, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedUdpTable([Out] byte[] buffer, ref uint size, bool sort, int family, int tableClass, uint reserved);
    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] path, ref int size);
}
