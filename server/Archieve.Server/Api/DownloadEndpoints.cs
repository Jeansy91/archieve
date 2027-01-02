using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Archieve.Server.Api;

/// <summary>The order of a game's versions, as an admin sorted them.</summary>
/// <param name="Versions">All versions, newest first. Null lets Archieve sort again.</param>
public record VersionOrderChange(List<string>? Versions);

/// <summary>The versions of a game that an admin wants to hide.</summary>
/// <param name="Hidden">All versions that are not offered.</param>
public record HiddenVersionsChange(List<HiddenVersion?>? Hidden);

public record GameFileList(long Size, List<GameFile> Files);

/// <summary>What the desktop client needs to install a game. Everyone signed in may download.</summary>
public static class DownloadEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/games/{id:guid}/versions", GetVersions).RequireAuthorization();
        api.MapGet("/games/{id:guid}/files", GetFiles).RequireAuthorization();
        api.MapPut("/games/{id:guid}/versions/order", ChangeOrder).RequireAuthorization(SessionAuth.AdminPolicy);
        api.MapPut("/games/{id:guid}/versions/hidden", ChangeHidden).RequireAuthorization(SessionAuth.AdminPolicy);
        // Package and path are parameters, because "#", "%" and ".." do not survive in an address unharmed.
        api.MapGet("/games/{id:guid}/file", GetFile).RequireAuthorization();
    }

    /// <param name="all">Also the hidden versions, for admins only.</param>
    private static Task<IResult> GetVersions(
        Guid id, ClaimsPrincipal principal, ArchieveDb db, GamePackages packages, bool all = false) =>
        VersionsAsync(id, db, packages, all && principal.IsInRole(SessionAuth.AdminPolicy));

    private static async Task<IResult> VersionsAsync(Guid id, ArchieveDb db, GamePackages packages, bool all)
    {
        if (await db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return UnknownGame();
        try
        {
            var content = WithFormerNames(packages.Read(game.Folder, game.VersionOrder, game.HiddenVersions), game);
            return Results.Ok(all ? content : Offered(content));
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
        await media.UpdateAsync(db, game, () =>
        {
            game.VersionOrder = body.Versions;
            return Task.CompletedTask;
        });
        return await VersionsAsync(id, db, packages, all: true);
    }

    private static async Task<IResult> ChangeHidden(
        Guid id, HiddenVersionsChange? body, ArchieveDb db, GamePackages packages, GameMedia media, WishList wishes)
    {
        if (body?.Hidden is not { Count: <= 1000 } hidden || hidden.Any(h => h is null
                || !GamePackages.Systems.Contains(h.System) || h.Version is { Length: > 255 }))
            return Problems.Invalid("Diese Liste der ausgeblendeten Versionen ist ungültig.");
        if (await db.Games.SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return UnknownGame();
        await media.UpdateAsync(db, game, () =>
        {
            game.HiddenVersions = [.. hidden
                .Select(h => new HiddenVersion(h!.System, string.IsNullOrWhiteSpace(h.Version) ? null : h.Version.Trim()))
                .Distinct()];
            return Task.CompletedTask;
        });
        // The game may be ready now.
        await wishes.CheckAsync(CancellationToken.None);
        return await VersionsAsync(id, db, packages, all: true);
    }

    // A name that a version of the system still has, means that one.
    private static GameContent WithFormerNames(GameContent content, Game game) => content with
    {
        Versions = [.. content.Versions.Select(version => version with
        {
            Formerly = [.. game.RenamedVersions
                .Where(r => r.System == version.System && r.New.Equals(version.Version, StringComparison.OrdinalIgnoreCase)
                    && !content.Versions.Any(v => v.System == r.System && r.Old.Equals(v.Version, StringComparison.OrdinalIgnoreCase)))
                .Select(r => r.Old)],
        })],
    };

    // Without the packages that only lead to hidden versions.
    private static GameContent Offered(GameContent content)
    {
        var offered = content.Versions.Where(v => v.IsOffered).ToList();
        var only = content.Versions.Where(v => !v.IsOffered).SelectMany(v => v.Packages.Select(p => (v.System, p)))
            .Except(offered.SelectMany(v => v.Packages.Select(p => (v.System, p)))).ToHashSet();
        return content with { Versions = offered, Packages = [.. content.Packages.Where(p => !only.Contains((p.System, p.Name)))] };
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
        Guid id, ArchieveDb db, GameFiles files, DownloadTracker downloads, HttpRequest request, CancellationToken ct,
        string package = "", string path = "", string compress = "", long from = 0)
    {
        if (await FolderOfAsync(db, id) is not { } folder)
            return UnknownGame();
        try
        {
            if (files.Find(folder, package, path) is not { } file)
                return Problems.NotFound("Diese Datei gibt es nicht.");
            // Lasts until the answer is sent, so that the package is not moved away under a running download.
            request.HttpContext.Response.RegisterForDispose(
                downloads.Begin(id, package == "" ? path.Split('/')[0] : package));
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
                GameFiles.OpenShared(file),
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

    internal static IResult Unreadable() =>
        Problems.Conflict("Die Dateien dieses Spiels sind gerade nicht erreichbar. Versuche es später noch einmal.");
}
