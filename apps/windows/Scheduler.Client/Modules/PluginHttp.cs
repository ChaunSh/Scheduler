using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scheduler.Client.Modules;

/// <summary>HTTPS for one script invocation, independent of Scheduler's services and credentials.</summary>
internal sealed class PluginHttp : IDisposable
{
    private const int MaxResponse = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        MaxDepth = 4,
    };

    private sealed record Request(string Url, string Method = "GET",
        Dictionary<string, string>? Headers = null, string? Body = null);

    private readonly HashSet<string> _hosts;
    private readonly HttpClient _client;
    private int _remaining = 4;

    internal PluginHttp(string[] hosts, HttpMessageHandler? handler = null)
    {
        _hosts = new(hosts, StringComparer.Ordinal);
        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0,
            ConnectCallback = ConnectAsync,
        });
    }

    // Only global unicast destinations. Reject mapped and transition paths to private networks.
    private static readonly IPNetwork[] Excluded = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(IPNetwork.Parse).ToArray();
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    internal static bool Public(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork ||
            (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 && GlobalV6.Contains(address)))
        && !Excluded.Any(range => range.Contains(address));

    private static readonly IPNetwork SyntheticRange = IPNetwork.Parse("198.18.0.0/15");

    // TUN clients may supply synthetic DNS addresses. Accept them only on their virtual
    // interface's own subnet and pin the socket to that interface, never the LAN.
    private static int? TunnelIndex(IPAddress address)
    {
        if (!OperatingSystem.IsWindows() || !SyntheticRange.Contains(address)) return null;
        const NetworkInterfaceType virtualAdapter = (NetworkInterfaceType)53; // IF_TYPE_PROP_VIRTUAL
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is not (virtualAdapter or NetworkInterfaceType.Tunnel)) continue;
            var properties = adapter.GetIPProperties();
            foreach (var local in properties.UnicastAddresses)
            {
                if (!SyntheticRange.Contains(local.Address) || local.PrefixLength < 15) continue;
                if (local.Address.Equals(address)) return null;
                var network = local.Address.GetAddressBytes();
                var mask = local.IPv4Mask.GetAddressBytes();
                for (int i = 0; i < network.Length; i++) network[i] &= mask[i];
                if (new IPNetwork(new IPAddress(network), local.PrefixLength).Contains(address))
                    return properties.GetIPv4Properties().Index;
            }
        }
        return null;
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        if (endpoint.Port != 443 || !_hosts.Contains(endpoint.Host)) throw new PluginException("NetworkDenied");
        // Connect directly to the checked address. The HTTP stack still verifies TLS for the named host.
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, token);
        var targets = addresses.Select(ip => (ip, index: TunnelIndex(ip))).ToArray();
        if (targets.Length == 0 || targets.Any(t => t.index == null && !Public(t.ip))) throw new PluginException("NetworkDenied");
        foreach (var (address, index) in targets)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (index is int tunnel)
                {
                    const SocketOptionName unicastInterface = (SocketOptionName)31; // Windows IP_UNICAST_IF
                    socket.SetSocketOption(SocketOptionLevel.IP, unicastInterface, IPAddress.HostToNetworkOrder(tunnel));
                }
                await socket.ConnectAsync(new IPEndPoint(address, 443), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException();
    }

    internal async Task<string> SendAsync(string json, PluginSession? session = null, CancellationToken ct = default)
    {
        if (--_remaining < 0 || json.Length > 1024 * 1024) throw new PluginException("NetworkLimit");
        try
        {
            var options = JsonSerializer.Deserialize<Request>(json, Json) ?? throw new PluginException("NetworkDenied");
            if (!PluginSchema.Https(options.Url, _hosts, out var uri)
                || uri.Fragment.Length != 0 || options.Method is not ("GET" or "POST")
                || (options.Method == "GET" && options.Body != null)) throw new PluginException("NetworkDenied");

            using var request = new HttpRequestMessage(options.Method == "GET" ? HttpMethod.Get : HttpMethod.Post, uri);
            if (options.Method == "POST")
            {
                var body = options.Body ?? "";
                if (Utf8.GetByteCount(body) > 256 * 1024) throw new PluginException("NetworkLimit");
                request.Content = new StringContent(body, Utf8, "text/plain");
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in options.Headers ?? [])
            {
                if (!seen.Add(name) || value is null || value.Length > 4096 || value.Any(c => c is < ' ' or > '~'))
                    throw new PluginException("NetworkDenied");
                switch (name.ToLowerInvariant())
                {
                    case "x-requested-with" when value == "XMLHttpRequest":
                    case "accept": case "authorization": case "x-api-key":
                        request.Headers.Add(name, value);
                        break;
                    case "content-type" when request.Content != null:
                        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(value);
                        break;
                    default: throw new PluginException("NetworkDenied");
                }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, session?.Revoked ?? default);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var jar = session?.ForHost(uri.IdnHost);
            if (jar != null && jar.GetCookieHeader(uri) is { Length: > 0 } cookie)
                request.Headers.Add("Cookie", cookie);
            return await ReadAsync(request, jar, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        { throw new PluginException("NetworkDenied"); }
        catch (HttpRequestException ex) when (ex.GetBaseException() is PluginException denied) { throw denied; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        { throw new PluginException("NetworkFailed"); }
    }

    private async Task<string> ReadAsync(HttpRequestMessage request, CookieContainer? jar, CancellationToken token)
    {
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (jar != null && response.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (var update in updates)
                try { jar.SetCookies(request.RequestUri!, update); } catch (CookieException) { }
        if (response.Content.Headers.ContentLength > MaxResponse) throw new PluginException("NetworkLimit");
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var bytes = new byte[MaxResponse + 1];
        int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (count > MaxResponse) throw new PluginException("NetworkLimit");
        string body;
        try { body = Utf8.GetString(bytes, 0, count).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw new PluginException("NetworkFailed"); }
        return JsonSerializer.Serialize(new
        {
            ok = response.IsSuccessStatusCode, status = (int)response.StatusCode,
            contentType = response.Content.Headers.ContentType?.ToString() ?? "", body,
        });
    }

    public void Dispose() => _client.Dispose();
}
