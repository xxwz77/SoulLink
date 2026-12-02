using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal static class LocalWebPeer
{
    private const int OwnerPidConnections = 4;
    private const uint InsufficientBuffer = 122;
    private static readonly Lazy<SecurityIdentifier?> CurrentUser = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User;
    });

    internal static bool IsLoopback(IPAddress? address) => address != null &&
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    internal static bool IsCurrentUser(HttpListenerRequest request)
    {
        var peer = request.RemoteEndPoint;
        var listener = request.LocalEndPoint;
        string? host = request.Url?.DnsSafeHost;
        if (!OperatingSystem.IsWindows() || peer == null || listener == null ||
            !IsLoopback(peer.Address) || !IsLoopback(listener.Address) ||
            !(string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
              IPAddress.TryParse(host, out var address) && IsLoopback(address)) ||
            request.Headers["Sec-Fetch-Site"] is not (null or "none" or "same-origin"))
            return false;

        try
        {
            uint pid = FindPeerPid(peer, listener);
            if (pid == 0) return false;
            using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (process.IsInvalid || !OpenProcessToken(process, 0x0008, out var token)) return false; // TOKEN_QUERY
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                return CurrentUser.Value is { } current && current.Equals(identity.User);
        }
        catch (Exception error) when (error is SystemException) { return false; }
    }

    private static uint FindPeerPid(IPEndPoint peer, IPEndPoint listener)
    {
        IPAddress source = peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address;
        IPAddress destination = listener.Address.IsIPv4MappedToIPv6 ? listener.Address.MapToIPv4() : listener.Address;
        if (source.AddressFamily != destination.AddressFamily) return 0;

        bool v6 = source.AddressFamily == AddressFamily.InterNetworkV6;
        uint family = v6 ? 23u : 2u; // AF_INET6 / AF_INET
        int size = 16 * 1024;
        for (int attempt = 0; attempt < 3 && size <= 4 * 1024 * 1024; attempt++)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                size = buffer.Length;
                uint result = GetExtendedTcpTable(buffer, ref size, false, family, OwnerPidConnections, 0);
                if (result == InsufficientBuffer) continue;
                if (result != 0 || size < sizeof(uint) || size > buffer.Length) return 0;
                return ReadPeerPid(buffer.AsSpan(0, size), source, peer.Port, destination, listener.Port, v6);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        return 0;
    }

    private static uint ReadPeerPid(ReadOnlySpan<byte> table, IPAddress source, int sourcePort,
        IPAddress destination, int destinationPort, bool v6)
    {
        // MIB_TCPROW_OWNER_PID and MIB_TCP6ROW_OWNER_PID.
        int rowSize = v6 ? 56 : 24;
        int addressSize = v6 ? 16 : 4;
        int sourceAddressAt = v6 ? 0 : 4;
        int sourcePortAt = v6 ? 20 : 8;
        int destinationAddressAt = v6 ? 24 : 12;
        int destinationPortAt = v6 ? 44 : 16;
        int stateAt = v6 ? 48 : 0;
        int pidAt = v6 ? 52 : 20;
        uint rows = BinaryPrimitives.ReadUInt32LittleEndian(table);
        if (rows > (table.Length - sizeof(uint)) / rowSize) return 0;

        Span<byte> sourceAddress = stackalloc byte[addressSize];
        Span<byte> destinationAddress = stackalloc byte[addressSize];
        if (!source.TryWriteBytes(sourceAddress, out _) || !destination.TryWriteBytes(destinationAddress, out _))
            return 0;
        // From the client side, the request's remote endpoint is the local socket.
        for (int i = 0; i < rows; i++)
        {
            var row = table.Slice(sizeof(uint) + i * rowSize, rowSize);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[sourcePortAt..]) == sourcePort &&
                BinaryPrimitives.ReadUInt16BigEndian(row[destinationPortAt..]) == destinationPort &&
                row.Slice(sourceAddressAt, addressSize).SequenceEqual(sourceAddress) &&
                row.Slice(destinationAddressAt, addressSize).SequenceEqual(destinationAddress) &&
                BinaryPrimitives.ReadUInt32LittleEndian(row[stateAt..]) is >= 5 and <= 8)
                return BinaryPrimitives.ReadUInt32LittleEndian(row[pidAt..]);
        }
        return 0;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort,
        uint family, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}
