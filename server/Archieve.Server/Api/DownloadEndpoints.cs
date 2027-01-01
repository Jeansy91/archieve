using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Archieve.Server.Api;

/// <param name="Versions">All versions, newest first. Null lets Archieve sort again.</param>
public record VersionOrderChange(List<string>? Versions);

public record GameFileList(long Size, List<GameFile> Files);

/// <summary>What the desktop client needs to install a game. Everyone signed in may download.</summary>
public static class DownloadEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/games/{id:guid}/versions", GetVersions).RequireAuthorization();
        api.MapGet("/games/{id:guid}/files", GetFiles).RequireAuthorization();
        api.MapPut("/games/{id:guid}/versions/order", ChangeOrder).RequireAuthorization(SessionAuth.AdminPolicy);
        // Package and path are parameters, because "#", "%" and ".." do not survive in an address unharmed.
        api.MapGet("/games/{id:guid}/file", GetFile).RequireAuthorization();
    }

    private static async Task<IResult> GetVersions(Guid id, ArchieveDb db, GamePackages packages)
    {
        if (await db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return UnknownGame();
        try
        {
            return Results.Ok(packages.Read(game.Folder, game.VersionOrder));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Unreadable();
        }
    }

    private static async Task<IResult> ChangeOrder(
        Guid id, VersionOrderChange body, ArchieveDb db, GamePackages packages, GameMedia media)
    {
        if (body.Versions is { } order && (order.Count is 0 or > 1000 || order.Any(v => string.IsNullOrEmpty(v) || v.Length > 255)))
            return Problems.Invalid("Diese Reihenfolge ist ungültig.");
        if (await db.Games.SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return UnknownGame();
        await media.UpdateAsync(game, () =>
        {
            game.VersionOrder = body.Versions;
            return Task.CompletedTask;
        });
        await db.SaveChangesAsync();
        return await GetVersions(id, db, packages);
    }

    /// <param name="package">See <see cref="GamePackage.Name"/>.</param>
    private static async Task<IResult> GetFiles(Guid id, ArchieveDb db, GameFiles files, string package = "")
    {
        if (await FolderOfAsync(db, id) is not { } folder)
            return UnknownGame();
        try
        {
            return files.List(folder, package) is { } list
                ? Results.Ok(new GameFileList(list.Sum(f => f.Size), list))
                : Problems.NotFound("Diese Version gibt es nicht.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Unreadable();
        }
    }

    /// <summary>
    /// Answers range requests, so an interrupted download can go on where it stopped. With "compress=zstd" it goes
    /// on from the byte "from" instead, see <see cref="FileRest"/>.
    /// </summary>
    /// <param name="from">Counts bytes of the file, not of the compressed answer.</param>
    private static async Task<IResult> GetFile(
        Guid id, ArchieveDb db, GameFiles files, HttpRequest request, CancellationToken ct,
        string package = "", string path = "", string compress = "", long from = 0)
    {
        if (await FolderOfAsync(db, id) is not { } folder)
            return UnknownGame();
        try
        {
            if (files.Find(folder, package, path) is not { } file)
                return Problems.NotFound("Diese Datei gibt es nicht.");
            var entityTag = new EntityTagHeaderValue($"\"{GameFiles.VersionOf(file)}\"");
            if (compress == "zstd")
            {
                // With "If-Match" the client never glues the parts of two versions together.
                if (request.Headers.IfMatch.Count > 0 && !request.GetTypedHeaders().IfMatch.Any(
                        wanted => wanted.Equals(EntityTagHeaderValue.Any) || wanted.Compare(entityTag, useStrongComparison: true)))
                    return Problems.Changed("Diese Datei hat sich geändert. Versuche es noch einmal.");
                if (from < 0 || from > file.Length)
                    return Problems.Invalid("Diese Stelle gibt es in der Datei nicht.");
                return await FileRest.OpenAsync(file, from, file.Length, entityTag.ToString(), ct);
            }
            // With "If-Range" a file that has changed in the meantime is sent from the start.
            return Results.File(
                new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true),
                "application/octet-stream",
                entityTag: entityTag,
                enableRangeProcessing: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Unreadable();
        }
    }

    private static Task<string?> FolderOfAsync(ArchieveDb db, Guid id) =>
        db.Games.Where(g => g.Id == id && !g.IsMissing).Select(g => g.Folder).SingleOrDefaultAsync();

    private static IResult UnknownGame() => Problems.NotFound("Dieses Spiel gibt es nicht mehr.");

    private static IResult Unreadable() =>
        Problems.Conflict("Die Dateien dieses Spiels sind gerade nicht erreichbar. Versuche es später noch einmal.");
}
