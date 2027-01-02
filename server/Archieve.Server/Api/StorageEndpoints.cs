using Archieve.Server.Auth;
using Archieve.Server.Library;

namespace Archieve.Server.Api;

public record RenameName(string? Current, string? Target);

/// <summary>What is to be renamed of one game.</summary>
/// <param name="Kind">"folder" or "name", see <see cref="StorageFinding"/>.</param>
/// <param name="Names">All of them are renamed or none.</param>
public record RenameItem(Guid GameId, string? Kind, List<RenameName?>? Names);

public record RenameRequest(List<RenameItem?>? Items);

/// <summary>A version to turn into an update, as a finding names it.</summary>
public record ConvertItem(Guid GameId, string? Current, string? Target);

public record ConvertRequest(List<ConvertItem?>? Items);

/// <summary>One original, as the list names it.</summary>
public record OriginalItem(Guid GameId, string? Name);

public record OriginalsRequest(List<OriginalItem?>? Items);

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
        admin.MapPut("/packing", PutPacking);
        admin.MapPost("/convert", Convert);
        admin.MapPost("/jobs/{id:guid}/cancel", Cancel);
        admin.MapPost("/jobs/clear", Clear);
        admin.MapGet("/originals", (StorageOriginals originals) => originals.List());
        admin.MapPost("/originals/restore", Restore);
        admin.MapPost("/originals/delete", Delete);
    }

    private const int MaxConversions = 1000;

    private static IResult PutPacking(PackSettings body, StorageSettings settings, StorageCheck check)
    {
        if (StorageSettings.Problem(body) is { } problem)
            return Problems.Invalid(problem);
        settings.Save(body);
        return Results.Ok(check.Report());
    }

    private static async Task<IResult> Convert(
        ConvertRequest? body, SevenZip sevenZip, StorageConverter converter, StorageCheck check)
    {
        if (body?.Items is not { Count: > 0 and <= MaxConversions } items)
            return Problems.Invalid($"Wähle 1 bis {MaxConversions} Versionen zum Umwandeln aus.");
        if (!items.All(i => i is { Current.Length: > 0 and <= MaxName, Target.Length: > 0 and <= MaxName }))
            return Problems.Invalid("Diese Angaben zum Umwandeln sind ungültig. Lade die Seite neu und versuche es noch einmal.");
        if (!sevenZip.IsAvailable)
            return Problems.Conflict("Auf diesem Server fehlt 7-Zip, ohne das Archieve nicht umwandeln kann.");
        await converter.EnqueueAsync([.. items.Select(i => (i!.GameId, i.Current!, i.Target!))]);
        return Results.Ok(check.Report());
    }

    private static IResult Cancel(Guid id, StorageJobs jobs, StorageCheck check) =>
        jobs.Cancel(id) ? Results.Ok(check.Report()) : Problems.NotFound("Diesen Auftrag gibt es nicht mehr.");

    private static StorageReport Clear(StorageJobs jobs, StorageCheck check)
    {
        jobs.Clear();
        return check.Report();
    }

    private static async Task<IResult> Restore(OriginalItem? body, StorageRenamer renamer, StorageOriginals originals)
    {
        if (body?.Name is not { Length: > 0 and <= MaxName } name)
            return Problems.Invalid("Wähle das Original, das zurück soll.");
        var (isKnown, problem) = await renamer.RestoreAsync(body.GameId, name);
        if (!isKnown)
            return Problems.NotFound("Dieses Original gibt es nicht mehr.");
        return problem is null ? Results.Ok(originals.List()) : Problems.Conflict(problem);
    }

    private static async Task<IResult> Delete(OriginalsRequest? body, StorageRenamer renamer)
    {
        if (body?.Items is not { Count: > 0 and <= MaxConversions } items
            || !items.All(i => i is { Name.Length: > 0 and <= MaxName }))
            return Problems.Invalid($"Wähle 1 bis {MaxConversions} Originale zum Löschen aus.");
        return Results.Ok(await renamer.DeleteOriginalsAsync([.. items.Select(i => (i!.GameId, i.Name!))]));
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
