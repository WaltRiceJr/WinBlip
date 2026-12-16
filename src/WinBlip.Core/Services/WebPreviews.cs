using System.Net;
using System.Net.Sockets;
using System.Text;
using HtmlAgilityPack;

namespace WinBlip.Core.Services;

public sealed record WebCard(string Title, string Description, byte[]? Image);

/// <summary>Fetch only on request. Neither URLs nor page content are written to disk.</summary>
public sealed class WebPreviews
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All, MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectCallback = ConnectPublicAsync
    });
    private static readonly SemaphoreSlim Slots = new(3);
    private readonly Dictionary<string, (DateTime Created, Task<WebCard?> Task)> _cache = new();
    private readonly HttpClient _client;

    public WebPreviews() : this(Client) { }
    internal WebPreviews(HttpClient client) => _client = client;

    public void Clear() { lock (_cache) _cache.Clear(); }

    public Task<WebCard?> GetAsync(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !Allowed(uri))
            return Task.FromResult<WebCard?>(null);
        var key = uri.GetLeftPart(UriPartial.Query);
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.Created < TimeSpan.FromMinutes(20))
                return hit.Task;
            if (_cache.Count >= 16) _cache.Remove(_cache.MinBy(pair => pair.Value.Created).Key);
            var task = LoadAsync(uri);
            _cache[key] = (DateTime.UtcNow, task);
            return task;
        }
    }

    public static bool Allowed(Uri uri) => uri.Scheme is "https" or "http" && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && uri.AbsoluteUri.Length <= 4096 && !uri.IsLoopback
        && (IPAddress.TryParse(uri.IdnHost, out var ip) ? IsPublic(ip) : uri.IdnHost.Contains('.')
            && !uri.IdnHost.TrimEnd('.').EndsWith(".local", StringComparison.OrdinalIgnoreCase));

    internal static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 16)
            return (b[0] & 0xe0) == 0x20 && !ip.IsIPv6Teredo && ip.ScopeId == 0
                && !(b[0] == 0x20 && (b[1] == 2 || b[1] == 1 && (b[2] < 2 || b[2] == 13 && b[3] == 184)));
        return b[0] is not (0 or 10 or 127 or >= 224)
            && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99))
            && !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100)) && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    // Connect to the checked addresses themselves, including after redirects and for images.
    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0 || !addresses.All(IsPublic)) throw new HttpRequestException("Non-public address");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private async Task<WebCard?> LoadAsync(Uri uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        try
        {
            await Slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (page, html) = await FetchAsync(uri, false, ct).ConfigureAwait(false);
                var (title, summary, picture) = Parse(Encoding.UTF8.GetString(html));
                byte[]? image = null;
                if (!string.IsNullOrWhiteSpace(picture) && Uri.TryCreate(page, picture, out var src) && Allowed(src))
                {
                    try
                    {
                        var bytes = (await FetchAsync(src, true, ct).ConfigureAwait(false)).Data;
                        if (IsImage(bytes)) image = bytes;
                    }
                    catch (Exception) { /* The text card is usable without artwork. */ }
                }
                return title == "" && summary == "" && image is null ? null : new(title, summary, image);
            }
            finally { Slots.Release(); }
        }
        catch (Exception) { return null; }
    }

    private async Task<(Uri Page, byte[] Data)> FetchAsync(Uri uri, bool image, CancellationToken ct)
    {
        for (int hop = 0; hop <= 3 && Allowed(uri); hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("WinBlip/1.0");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } target)
            {
                uri = new Uri(uri, target);
                continue;
            }
            response.EnsureSuccessStatusCode();
            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (!image && type is not ("text/html" or "application/xhtml+xml")) throw new InvalidDataException();
            int limit = image ? 3 << 20 : 256 << 10;
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16384];
            while (buffer.Length < limit)
            {
                int n = await stream.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
                if (n == 0) break;
                buffer.Write(chunk, 0, n);
            }
            if (image && buffer.Length >= limit) throw new InvalidDataException();
            return (uri, buffer.ToArray());
        }
        throw new InvalidDataException();
    }

    internal static bool IsImage(ReadOnlySpan<byte> data) =>
        data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
        || data.StartsWith(new byte[] { 255, 216, 255 }) || data.StartsWith("GIF89a"u8) || data.StartsWith("GIF87a"u8)
        || data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8);

    internal static (string Title, string Summary, string Image) Parse(string html)
    {
        var doc = new HtmlDocument { OptionMaxNestedChildNodes = 128, OptionAutoCloseOnEnd = true };
        doc.LoadHtml(html);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in doc.DocumentNode.Descendants("meta"))
        {
            var name = node.GetAttributeValue("property", node.GetAttributeValue("name", ""));
            var value = WebUtility.HtmlDecode(node.GetAttributeValue("content", "")).Trim();
            if (value.Length > 0) tags.TryAdd(name, value);
        }
        string First(params string[] keys) => keys.Select(k => tags.GetValueOrDefault(k)).FirstOrDefault(v => v != null) ?? "";
        var title = First("og:title", "twitter:title");
        if (title == "") title = WebUtility.HtmlDecode(doc.DocumentNode.Descendants("title").FirstOrDefault()?.InnerText ?? "");
        var summary = First("og:description", "twitter:description", "description");
        static string Clean(string value) => Model.TextUtil.OneLine(value[..Math.Min(value.Length, 400)]).Trim();
        return (Clean(title), Clean(summary), First("og:image:secure_url", "og:image", "twitter:image", "twitter:image:src"));
    }
}
