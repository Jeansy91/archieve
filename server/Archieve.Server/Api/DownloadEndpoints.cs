using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Archieve.Server.Api;

/// <param name="IsArchive">The only file is a ZIP or 7z that the client has to unpack.</param>
public record GameFileList(bool IsArchive, long Size, List<GameFile> Files);

/// <summary>What the desktop client needs to install a game. Everyone signed in may download.</summary>
public static class DownloadEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/games/{id:guid}/files", GetFiles).RequireAuthorization();
        // The path is a parameter, because "#", "%" and ".." do not survive in an address unharmed.
        api.MapGet("/games/{id:guid}/file", GetFile).RequireAuthorization();
    }

    private static async Task<IResult> GetFiles(Guid id, ArchieveDb db, GameFiles files)
    {
        if (await FolderOfAsync(db, id) is not { } folder)
            return UnknownGame();
        try
        {
            var list = files.List(folder);
            return Results.Ok(new GameFileList(files.IsArchive(folder), list.Sum(f => f.Size), list));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Unreadable();
        }
    }

    /// <summary>Answers range requests, so an interrupted download can go on where it stopped.</summary>
    private static async Task<IResult> GetFile(Guid id, ArchieveDb db, GameFiles files, string path = "")
    {
        if (await FolderOfAsync(db, id) is not { } folder)
            return UnknownGame();
        try
        {
            if (files.Find(folder, path) is not { } file)
                return Problems.NotFound("Diese Datei gibt es nicht.");
            // With "If-Range" a file that has changed in the meantime is sent from the start.
            return Results.File(
                new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true),
                "application/octet-stream",
                entityTag: new EntityTagHeaderValue($"\"{GameFiles.VersionOf(file)}\""),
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
