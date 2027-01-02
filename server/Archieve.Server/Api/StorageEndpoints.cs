using Archieve.Server.Auth;
using Archieve.Server.Library;

namespace Archieve.Server.Api;

public record RenameName(string? Current, string? Target);

/// <summary>What is to be renamed of one game.</summary>
/// <param name="Kind">"folder" or "name", see <see cref="StorageFinding"/>.</param>
/// <param name="Names">All of them are renamed or none.</param>
public record RenameItem(Guid GameId, string? Kind, List<RenameName?>? Names);

public record RenameRequest(List<RenameItem?>? Items);

/// <summary>The rules for storing versions and what in the games folders deviates from them, for admins only.</summary>
public static class StorageEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/manage/storage").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("", Get);
        admin.MapPut("/rules", Put);
        admin.MapPost("/check", Check);
        admin.MapPost("/rename", Rename);
        admin.MapPost("/rename/{undoId:guid}/undo", Undo);
    }

    private const int MaxItems = 200;
    private const int MaxNames = 1000;
    // More than a file system takes, so that a name that is too long only fails for its game.
    private const int MaxName = 1000;

    private static async Task<IResult> Rename(RenameRequest? body, StorageRenamer renamer)
    {
        if (body?.Items is not { Count: > 0 and <= MaxItems } items)
            return Problems.Invalid($"Wähle 1 bis {MaxItems} Einträge zum Umbenennen aus.");
        if (!items.All(IsValid))
            return Problems.Invalid("Diese Angaben zum Umbenennen sind ungültig. Lade die Seite neu und versuche es noch einmal.");
        var wanted = items.Select(i => new Renaming(
            i!.GameId, i.Kind!, [.. i.Names!.Select(n => new NameChange(n!.Current!, n.Target!))]));
        return await renamer.RenameAsync([.. wanted]) is { } result ? Results.Ok(result) : Scanning();
    }

    private static async Task<IResult> Undo(Guid undoId, StorageRenamer renamer)
    {
        var (isKnown, result) = await renamer.UndoAsync(undoId);
        if (!isKnown)
            return Problems.NotFound("Das lässt sich nicht mehr rückgängig machen.");
        return result is not null ? Results.Ok(result) : Scanning();
    }

    private static bool IsValid(RenameItem? item) =>
        item is { Kind: "folder", Names.Count: 1 } or { Kind: "name", Names.Count: > 0 and <= MaxNames }
        && item.Names.All(n => n is { Current.Length: > 0 and <= MaxName, Target.Length: > 0 and <= MaxName })
        && item.Names.Select(n => n!.Current).Distinct().Count() == item.Names.Count;

    private static IResult Scanning() =>
        Problems.Conflict("Archieve liest gerade die Ordner ein. Versuche es gleich noch einmal.");

    private static StorageReport Get(StorageCheck check)
    {
        check.StartFirst();
        return check.Report();
    }

    private static IResult Put(StorageRules body, StorageSettings settings, StorageCheck check)
    {
        if (StorageSettings.Problem(body) is { } problem)
            return Problems.Invalid(problem);
        var changed = body != settings.Current;
        settings.Save(body);
        if (changed)
            check.Again();
        else
            check.Start();
        return Results.Ok(check.Report());
    }

    private static StorageReport Check(StorageCheck check)
    {
        check.Start();
        return check.Report();
    }
}
