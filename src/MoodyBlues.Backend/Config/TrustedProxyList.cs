using System.Net;
using System.Net.Sockets;

namespace MoodyBlues.Backend.Config;

/// <summary>
/// The reverse proxies allowed to set X-Forwarded-For/Proto (<c>MOODYBLUES_TRUSTED_PROXIES</c>). Entries are
/// comma-separated hostnames, IP addresses or CIDR ranges. Hostnames (for example the proxy's Docker container
/// name) are resolved once at startup; a proxy container that restarts with a new address needs a backend
/// restart. Anything not listed is not believed, so another container on the same Docker network cannot spoof
/// a client address to dodge the rate limits.
/// </summary>
public static class TrustedProxyList
{
    /// <summary>Splits the raw setting into trimmed, non-empty entries.</summary>
    public static string[] Parse(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Turns the entries into addresses and networks. <paramref name="resolveHost"/> maps a hostname to its
    /// addresses (DNS by default; replaced in tests). An entry that is neither an address, a CIDR range nor
    /// a resolvable hostname throws, so a typo cannot silently leave the proxy untrusted or, worse, trusted too widely.
    /// </summary>
    public static (IPAddress[] Addresses, IPNetwork[] Networks) Resolve(
        IEnumerable<string> entries,
        Func<string, IPAddress[]>? resolveHost = null)
    {
        resolveHost ??= Dns.GetHostAddresses;
        var addresses = new List<IPAddress>();
        var networks = new List<IPNetwork>();
        foreach (string entry in entries)
        {
            if (entry.Contains('/'))
            {
                if (!IPNetwork.TryParse(entry, out IPNetwork network))
                {
                    throw new InvalidOperationException($"MOODYBLUES_TRUSTED_PROXIES: '{entry}' is not a valid CIDR range.");
                }

                networks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out IPAddress? address))
            {
                addresses.Add(address);
            }
            else
            {
                IPAddress[] resolved;
                try
                {
                    resolved = resolveHost(entry);
                }
                catch (SocketException ex)
                {
                    throw new InvalidOperationException($"MOODYBLUES_TRUSTED_PROXIES: could not resolve '{entry}': {ex.Message}", ex);
                }

                if (resolved.Length == 0)
                {
                    throw new InvalidOperationException($"MOODYBLUES_TRUSTED_PROXIES: '{entry}' resolved to no addresses.");
                }

                addresses.AddRange(resolved);
            }
        }

        return ([.. addresses], [.. networks]);
    }
}
