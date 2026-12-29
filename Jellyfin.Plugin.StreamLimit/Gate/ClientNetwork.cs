using System;
using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.StreamLimit.Gate;

/// <summary>
/// Turns a client address into the network it belongs to, so devices behind the same
/// connection compare equal.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Public IPv4: the address itself (a home shares one through NAT).</item>
/// <item>Public IPv6: the /64 prefix, since every device of a home has its own address in it.</item>
/// <item>Private, loopback and link-local addresses: one single <see cref="Local"/> network,
/// since devices of the server's own LAN each have a different private address.</item>
/// </list>
/// An unknown address gives null, which the rule never holds against anyone.
/// </remarks>
public static class ClientNetwork
{
    /// <summary>
    /// The network of every client on the server's own local network.
    /// </summary>
    public const string Local = "local";

    /// <summary>
    /// Gets the network of an address.
    /// </summary>
    /// <param name="address">The client address.</param>
    /// <returns>The network key, null when the address is unknown.</returns>
    public static string? FromAddress(IPAddress? address)
    {
        if (address is null || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IsLocal(address))
        {
            return Local;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>
    /// Gets the network of a session's remote end point (an address, with or without a port).
    /// </summary>
    /// <param name="endPoint">The remote end point.</param>
    /// <returns>The network key, null when it is empty or not an address.</returns>
    public static string? FromEndPoint(string? endPoint)
    {
        if (string.IsNullOrWhiteSpace(endPoint))
        {
            return null;
        }

        if (IPAddress.TryParse(endPoint, out var address))
        {
            return FromAddress(address);
        }

        return IPEndPoint.TryParse(endPoint, out var parsed) ? FromAddress(parsed.Address) : null;
    }

    private static bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] == 10
               || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
               || (bytes[0] == 192 && bytes[1] == 168)
               || (bytes[0] == 169 && bytes[1] == 254);
    }
}
