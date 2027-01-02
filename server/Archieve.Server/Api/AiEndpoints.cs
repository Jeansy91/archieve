using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <summary>The key itself is never sent to anybody.</summary>
/// <param name="Provider">"claude", "openai", "gemini", "other" or null.</param>
/// <param name="Address">Only for "other".</param>
/// <param name="Written">Games with a written description.</param>
/// <param name="Waiting">Games the writer still has to do.</param>
/// <param name="PausedUntil">The writer goes on then by itself.</param>
/// <param name="UnsureCount">Games the writer leaves alone because nobody knows for sure which game they are.</param>
public record AiInfo(
    string? Provider, string Model, string? Address, bool HasKey, int Written, int Waiting, DateTimeOffset? PausedUntil,
    string? Problem, int UnsureCount);

/// <summary>New settings for the AI writer, as an admin sends them.</summary>
/// <param name="Provider">Null switches the writer off and deletes the key.</param>
/// <param name="Key">Null keeps the stored one, as long as provider and address stay. Empty deletes it.</param>
public record AiChange(string? Provider, string? Address, string? Model, string? Key)
{
    public override string ToString() => $"{Provider} {Model}";
}

/// <summary>How far a requested new text of one game is.</summary>
/// <param name="State">"idle", "writing", "paused" or "failed".</param>
/// <param name="Problem">Why the writer pauses, or why it gave up on this game.</param>
/// <param name="PausedUntil">Only for "paused": it goes on then by itself.</param>
public record WritingStatus(string State, string? Problem = null, DateTimeOffset? PausedUntil = null);

/// <summary>Which AI writes the descriptions, for admins only.</summary>
public static class AiEndpoints
{
    private const int MaxModel = 200;
    private const int MaxKey = 500;
    private const string NoGame = "Dieses Spiel gibt es nicht mehr.";

    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("/ai", Get);
        admin.MapPut("/ai", Put);
        admin.MapPost("/ai/models", Models);
        admin.MapGet("/games/{id:guid}/description/rewrite", Rewriting);
        admin.MapPost("/games/{id:guid}/description/rewrite", Rewrite);
    }

    private static async Task<AiInfo> Get(AiSettings settings, WriterSchedule schedule, ArchieveDb db)
    {
        var config = settings.Current;
        var games = db.Games.Where(g => !g.IsMissing);
        var missing = config switch
        {
            { Provider: null } => null,
            { Key: null } when config.Provider != AiSettings.Other => "Es fehlt noch der API-Schlüssel.",
            { Model: "" } => "Wähle noch ein Modell.",
            _ => null,
        };
        return new AiInfo(
            config.Provider, config.Model, config.Address, config.Key is not null,
            await games.CountAsync(g => g.DescriptionBy != null),
            await games.CountAsync(g => g.MatchState != "unsure" && g.MatchState != "none"
                && (g.WritingRequested || g.DescriptionBy == null && g.WriterCheckedAt == null)),
            schedule.PausedUntil, missing ?? schedule.Problem,
            await games.CountAsync(g => g.MatchState == "unsure"));
    }

    private static async Task<IResult> Put(AiChange body, AiSettings settings, WriterSchedule schedule, ArchieveDb db)
    {
        if (body.Provider is null)
            settings.Change(_ => AiConfig.Off);
        else
        {
            if (Check(body.Provider, body.Address, body.Key, out var address, out var key) is { } problem)
                return problem;
            var model = body.Model?.Trim() ?? "";
            if (body.Provider == AiSettings.Gemini && model.StartsWith("models/", StringComparison.Ordinal))
                model = model[7..];
            if (model == "")
                model = body.Provider switch
                {
                    AiSettings.Claude => "claude-sonnet-5-6",
                    AiSettings.Gemini => "gemini-3.8-flash",
                    _ => "",
                };
            if (model.Length > MaxModel || model.Any(char.IsControl))
                return Problems.Invalid($"Der Name des Modells darf höchstens {MaxModel} Zeichen lang sein.");
            var leaks = false;
            settings.Change(old =>
            {
                var next = body.Key is not null ? key
                    : old.Provider == body.Provider && old.Address == address ? old.Key
                    : null;
                // The model is shown and stored with the texts.
                leaks = next is { Length: >= 8 } && model.Contains(next, StringComparison.Ordinal);
                return leaks ? null : new AiConfig(body.Provider, address, model, next);
            });
            if (leaks)
                return Problems.Invalid("Als Modell ist der Schlüssel eingetragen. Gib den Namen eines Modells an.");
        }
        return Results.Ok(await Get(settings, schedule, db));
    }

    private static async Task<IResult> Models(AiChange body, AiSettings settings, AiClient client, CancellationToken ct)
    {
        if (body.Provider is null)
            return Problems.Invalid("Wähle zuerst einen Anbieter.");
        if (Check(body.Provider, body.Address, body.Key, out var address, out var key) is { } problem)
            return problem;
        var stored = settings.Current;
        // The stored key only goes where it went before.
        if (body.Key is null && stored.Provider == body.Provider && stored.Address == address)
            key = stored.Key;
        if (key is null && body.Provider != AiSettings.Other)
            return Problems.Invalid("Gib den API-Schlüssel an.");
        try
        {
            var models = await client.ModelsAsync(new AiConfig(body.Provider, address, "", key), ct);
            return Results.Ok(key is { Length: >= 8 } ? models.Where(m => !m.Contains(key, StringComparison.Ordinal)) : models);
        }
        catch (WriterException e)
        {
            // Not 401: that would mean the user's own sign-in.
            return Problems.Invalid(e.Message);
        }
    }

    // `address` comes back with a slash at the end, both are null if they do not apply.
    private static IResult? Check(string provider, string? givenAddress, string? givenKey, out string? address, out string? key)
    {
        address = null;
        key = string.IsNullOrWhiteSpace(givenKey) ? null : givenKey.Trim();
        if (!AiSettings.Providers.Contains(provider))
            return Problems.Invalid("Diesen Anbieter gibt es nicht. Möglich sind claude, openai, gemini und other.");
        // Anything else cannot be sent, and the error would quote it.
        if (key is not null && (key.Length > MaxKey || key.Any(c => c is < '!' or > '~')))
            return Problems.Invalid("Der Schlüssel enthält Zeichen, die in Schlüsseln nicht vorkommen, oder ist zu lang.");
        if (provider != AiSettings.Other)
            return null;
        if (!Uri.TryCreate(givenAddress?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            return Problems.Invalid("Gib die Adresse des Dienstes an, zum Beispiel http://192.168.1.10:11434/v1/. "
                + "Sie beginnt mit http:// oder https:// und enthält weder Anmeldedaten noch ? oder #.");
        address = uri.AbsoluteUri.TrimEnd('/') + "/";
        return null;
    }

    private static async Task<IResult> Rewriting(Guid id, ArchieveDb db, IDescriptionWriter writer, WriterSchedule schedule)
    {
        if (await db.Games.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return Problems.NotFound(NoGame);
        var status = !game.WritingRequested || !writer.IsConfigured ? new WritingStatus("idle")
            : !schedule.CanTry(id) ? new WritingStatus("failed", schedule.FailureOf(id))
            : schedule.PausedUntil is { } until ? new WritingStatus("paused", schedule.Problem, until)
            : new WritingStatus("writing");
        return Results.Ok(status);
    }

    private static async Task<IResult> Rewrite(Guid id, DetailsFetcher fetcher, IDescriptionWriter writer, WishList wishes)
    {
        if (!writer.IsConfigured)
            return Problems.Conflict("Richte zuerst eine KI ein, die die Texte schreibt.");
        var requested = await fetcher.RequestWritingAsync(id);
        // Asking confirms a guessed entry, which may make the game ready.
        if (requested == WritingRequest.Accepted)
            await wishes.CheckAsync(CancellationToken.None);
        return requested switch
        {
            WritingRequest.Accepted => Results.Accepted(),
            WritingRequest.NoEntry => Problems.Conflict(
                "Zu diesem Spiel gibt es laut Zuordnung keinen Eintrag. Ordne zuerst einen zu."),
            WritingRequest.NotMatched => Problems.Conflict(
                "Das Spiel ist noch nicht zugeordnet, weil eine Webseite nicht antwortet. Versuche es später noch einmal."),
            _ => Problems.NotFound(NoGame),
        };
    }
}
