using System.Net;
using System.Text;

namespace Archieve.Server.Tests;

/// <summary>Stands in for the internet: known addresses without their query, everything else is not found.</summary>
public sealed class FakeWeb : HttpMessageHandler
{
    public const string Key = "schluessel";
    public static readonly byte[] Picture = [0xFF, 0xD8, 0xFF, 1];

    private readonly Dictionary<string, string> _pages = [];

    public Dictionary<string, HttpStatusCode> Failures { get; } = [];
    public int Requests { get; private set; }

    /// <summary>JSON text, or "bild" for a picture.</summary>
    public string this[string address] { set => _pages[address] = value; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        var uri = request.RequestUri!;

        // The key belongs to SteamGridDB's API and to nobody else.
        var key = request.Headers.Authorization?.Parameter;
        if (key != (uri.Host == "www.steamgriddb.com" ? Key : null))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        if (Failures.TryGetValue(uri.Host, out var failure))
            return Task.FromResult(new HttpResponseMessage(failure));
        if (!_pages.TryGetValue(uri.Host + uri.AbsolutePath, out var page))
            return Task.FromResult(uri.AbsolutePath.EndsWith(".jpg") || uri.AbsolutePath.EndsWith(".png") || uri.Host == "www.steamgriddb.com"
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json("{}"));
        return Task.FromResult(page == "bild"
            ? new HttpResponseMessage { Content = new ByteArrayContent(Picture) }
            : Json(page));
    }

    private static HttpResponseMessage Json(string text) =>
        new() { Content = new StringContent(text, Encoding.UTF8, "application/json") };
}
