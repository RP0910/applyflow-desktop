using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Browser;

internal static class GreenhouseLocationDns
{
    public const string Host = "api-geocode-earth-proxy.greenhouse.io";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public static async Task<string?> HostResolverRulesAsync()
    {
        try
        {
            if (await SystemHostWorksAsync()) return null;
            foreach (var ip in await PublicAddressesAsync())
            {
                if (await CanConnectAsync(ip))
                    return $"MAP {Host} {ip}";
            }
        }
        catch
        {
            // Keep the browser on system DNS when the lookup override cannot be prepared.
        }
        return null;
    }

    private static async Task<bool> SystemHostWorksAsync()
    {
        IPAddress[] addresses;
        try { addresses = await Dns.GetHostAddressesAsync(Host); }
        catch { return false; }
        foreach (var address in addresses)
        {
            if (!IsPublic(address)) continue;
            if (await CanConnectAsync(address)) return true;
        }
        return false;
    }

    private static async Task<List<IPAddress>> PublicAddressesAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://cloudflare-dns.com/dns-query?name={Host}&type=A");
        req.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
        using var res = await Http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var json = JsonUtil.ParseNode(await res.Content.ReadAsStringAsync()) as JsonObject;
        var found = new List<IPAddress>();
        if (json?["Answer"] is not JsonArray answers) return found;
        foreach (var item in answers)
        {
            if (item is not JsonObject row) continue;
            if (row["type"].AsInt() != 1) continue;
            if (!IPAddress.TryParse(row["data"].AsString(), out var ip) || !IsPublic(ip)) continue;
            if (!found.Contains(ip)) found.Add(ip);
        }
        return found;
    }

    private static async Task<bool> CanConnectAsync(IPAddress address)
    {
        try
        {
            using var client = new TcpClient(address.AddressFamily);
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            await client.ConnectAsync(address, 443, cancel.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPublic(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal) return false;
        if (address.AddressFamily != AddressFamily.InterNetwork) return true;
        var b = address.GetAddressBytes();
        if (b[0] == 10 || b[0] == 127 || b[0] == 0) return false;
        if (b[0] == 169 && b[1] == 254) return false;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
        if (b[0] == 192 && b[1] == 168) return false;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
        return true;
    }
}
