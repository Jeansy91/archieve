using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Archieve.Server.Api;

/// <summary>Soundtracks, manuals and the like, for everyone signed in.</summary>
public static class ExtraEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/games/{id:guid}/extras", GetExtras).RequireAuthorization();
        api.MapGet("/games/{id:guid}/extra", GetExtra).RequireAuthorization();
        api.MapGet("/games/{id:guid}/extra/preview", GetPreview).RequireAuthorization();
    }

    private static Task<IResult> GetExtras(Guid id, ArchieveDb db, GameExtras extras) =>
        WithGameAsync(db, id, game => Task.FromResult(Results.Ok(extras.List(game))));

    /// <param name="download">Save the file instead of showing it.</param>
    private static Task<IResult> GetExtra(
        Guid id, HttpContext http, ArchieveDb db, GameExtras extras, string path = "", bool download = false) =>
        WithGameAsync(db, id, game =>
        {
            if (extras.Find(game, path) is not { } found)
                return Task.FromResult(Problems.NotFound("Dieses Extra gibt es nicht."));
            http.Response.Headers.CacheControl = "private, no-cache";
            return Task.FromResult(Results.File(
                new FileStream(found.File.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true),
                found.Type,
                // With a name, the browser saves the file. What it cannot show is never opened in the page.
                fileDownloadName: download || found.View is null ? found.File.Name : null,
                entityTag: new EntityTagHeaderValue($"\"{GameFiles.VersionOf(found.File)}\""),
                enableRangeProcessing: true));
        });

    private static Task<IResult> GetPreview(
        Guid id, HttpContext http, ArchieveDb db, GameExtras extras, ExtraPreviews previews, string path = "", bool large = false) =>
        WithGameAsync(db, id, async game =>
        {
            if (extras.Find(game, path) is not { View: "image" } found
                || await previews.GetAsync(found.File, large, http.RequestAborted) is not { } content)
                return Problems.NotFound("Von dieser Datei gibt es keine Vorschau.");
            // The address contains the version of the file.
            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.Bytes(content, "image/webp");
        });

    private static async Task<IResult> WithGameAsync(ArchieveDb db, Guid id, Func<string, Task<IResult>> answer)
    {
        if (await db.Games.Where(g => g.Id == id && !g.IsMissing).Select(g => g.Folder).SingleOrDefaultAsync() is not { } game)
            return Problems.NotFound("Dieses Spiel gibt es nicht mehr.");
        try
        {
            return await answer(game);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Problems.Conflict("Die Extras dieses Spiels sind gerade nicht erreichbar. Versuche es später noch einmal.");
        }
    }
}
