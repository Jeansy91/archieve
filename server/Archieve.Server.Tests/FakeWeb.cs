using System.Net;
using System.Text;

namespace Archieve.Server.Tests;

/// <summary>
/// Stands in for the internet: known addresses, everything else is not found. An address may name parts of the
/// query, "host/path?name=value&amp;other=value". The most specific one that fits answers.
/// </summary>
public sealed class FakeWeb : HttpMessageHandler
{
    public const string Key = "schluessel";
    public static readonly byte[] Picture = [0xFF, 0xD8, 0xFF, 1];

    private readonly Dictionary<string, string> _pages = [];

    public Dictionary<string, HttpStatusCode> Failures { get; } = [];

    /// <summary>Addresses, "host/path", that answer with exactly this content.</summary>
    public Dictionary<string, Func<HttpContent>> Files { get; } = [];

    /// <summary>Hosts that answer by themselves, whatever the request carries. They get the request's body too.</summary>
    public Dictionary<string, Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>>> Services { get; } = [];
    public int Requests { get; private set; }
    public List<(Uri Address, string Agent)> Log { get; } = [];

    /// <summary>JSON text, or "bild" for a picture, "bild:name" for one that differs from the others.</summary>
    public string this[string address] { set => _pages[address] = value; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Services.TryGetValue(request.RequestUri!.Host, out var service))
            return await service(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct), ct);
        return Answer(request);
    }

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        Requests++;
        var uri = request.RequestUri!;
        lock (Log)
            Log.Add((uri, request.Headers.UserAgent.ToString()));

        // The key belongs to SteamGridDB's API and to nobody else.
        var key = request.Headers.Authorization?.Parameter;
        if (key != (uri.Host == "www.steamgriddb.com" ? Key : null))
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        if (Failures.TryGetValue(uri.Host, out var failure))
            return new HttpResponseMessage(failure);
        if (Files.TryGetValue(uri.Host + uri.AbsolutePath, out var file))
            return new HttpResponseMessage { Content = file() };
        if (PageFor(uri) is not { } page)
            return uri.AbsolutePath.EndsWith(".jpg") || uri.AbsolutePath.EndsWith(".png") || uri.Host == "www.steamgriddb.com"
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json("{}");
        return page.StartsWith("bild", StringComparison.Ordinal)
            ? new HttpResponseMessage { Content = new ByteArrayContent([.. Picture, .. Encoding.UTF8.GetBytes(page[4..])]) }
            : Json(page);
    }

    private string? PageFor(Uri uri)
    {
        var query = uri.Query.TrimStart('?').Split('&').Select(Uri.UnescapeDataString).ToHashSet();
        return _pages.Select(p => (Address: p.Key.Split('?', 2), Page: p.Value))
            .Where(p => p.Address[0] == uri.Host + uri.AbsolutePath && (p.Address.Length == 1 || p.Address[1].Split('&').All(query.Contains)))
            .OrderByDescending(p => p.Address.Length == 1 ? 0 : p.Address[1].Length)
            .Select(p => p.Page).FirstOrDefault();
    }

    private static HttpResponseMessage Json(string text) =>
        new() { Content = new StringContent(text, Encoding.UTF8, "application/json") };
}
