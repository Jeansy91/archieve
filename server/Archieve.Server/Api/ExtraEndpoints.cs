using System.IO.Compression;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Archieve.Server.Api;

/// <summary>Soundtracks, manuals and the like, for everyone signed in.</summary>
public static class ExtraEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/games/{id:guid}/extras", GetExtras).RequireAuthorization();
        api.MapGet("/games/{id:guid}/extras/songs", GetSongs).RequireAuthorization();
        api.MapGet("/games/{id:guid}/extras/archive", GetArchive).RequireAuthorization();
        api.MapGet("/games/{id:guid}/extra", GetExtra).RequireAuthorization();
        api.MapGet("/games/{id:guid}/extra/preview", GetPreview).RequireAuthorization();
    }

    private static Task<IResult> GetExtras(Guid id, ArchieveDb db, GameExtras extras) =>
        WithGameAsync(db, id, game => Task.FromResult(Results.Ok(extras.List(game))));

    private static Task<IResult> GetSongs(Guid id, HttpContext http, ArchieveDb db, GameExtras extras, SongTags tags) =>
        WithGameAsync(db, id, async game => Results.Ok(await tags.ReadAsync(
            extras.List(game).SelectMany(e => e.Files).Where(f => f.View == "audio")
                .Select(f => (f.Path, extras.Find(game, f.Path)?.File)).Where(f => f.File is not null)!,
            http.RequestAborted)));

    /// <summary>All files of a group, for example an album, as one ZIP file.</summary>
    private static Task<IResult> GetArchive(
        Guid id, HttpContext http, ArchieveDb db, GameExtras extras, string kind = "", string group = "") =>
        WithGameAsync(db, id, game =>
        {
            var files = extras.List(game).Find(e => e.Kind == kind)?.Files.FindAll(f => f.Group == group);
            if (files is not { Count: > 0 })
                return Task.FromResult(Problems.NotFound("Dieses Extra gibt es nicht."));
            // The archive still writes the end of each file that way.
            http.Features.GetRequiredFeature<IHttpBodyControlFeature>().AllowSynchronousIO = true;
            return Task.FromResult(Results.Stream(async output =>
            {
                await using var archive = await ZipArchive.CreateAsync(
                    output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, http.RequestAborted);
                foreach (var file in files)
                {
                    if (extras.Find(game, file.Path) is not { } found)
                        throw new FileNotFoundException("The file is gone.", file.Path);
                    // Music and pictures are compressed already.
                    await archive.CreateEntryFromFileAsync(found.File.FullName, file.Name, CompressionLevel.NoCompression, http.RequestAborted);
                }
            }, "application/zip", $"{(group is "" ? kind : group.Replace('/', ' '))}.zip"));
        });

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
            if (extras.Find(game, path) is not { View: "image" or "audio" } found
                || await previews.GetAsync(found.File, found.View == "audio", large, http.RequestAborted) is not { } content)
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
