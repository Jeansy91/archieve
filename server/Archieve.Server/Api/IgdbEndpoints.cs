using Archieve.Server.Auth;
using Archieve.Server.Library;

namespace Archieve.Server.Api;

/// <summary>The secret itself is never sent to anybody.</summary>
/// <param name="Problem">Why IGDB is not asked although there is an access, or null.</param>
public record IgdbInfo(string? ClientId, bool HasSecret, string? Problem);

/// <summary>New access data for IGDB.</summary>
/// <param name="ClientId">Empty switches IGDB off and deletes the secret.</param>
/// <param name="ClientSecret">Empty keeps the stored one, as long as the client ID stays.</param>
public record IgdbChange(string? ClientId, string? ClientSecret)
{
    public override string ToString() => $"IGDB {ClientId}";
}

/// <summary>The access to IGDB, for admins only.</summary>
public static class IgdbEndpoints
{
    private const int MaxLength = 200;

    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/igdb").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("", Get);
        admin.MapPut("", Put);
    }

    private static IgdbInfo Get(IgdbSettings settings)
    {
        var config = settings.Current;
        return new(config.ClientId, config.ClientSecret is not null, settings.Problem);
    }

    private static async Task<IResult> Put(
        IgdbChange body, IgdbSettings settings, Igdb igdb, SourcePauses pauses, DetailsFetcher fetcher, CancellationToken ct)
    {
        var stored = settings.Current;
        var clientId = body.ClientId?.Trim();
        if (string.IsNullOrEmpty(clientId))
        {
            settings.Save(IgdbConfig.Off);
            pauses.Forget(igdb.Name);
            return Results.Ok(Get(settings));
        }
        var secret = body.ClientSecret?.Trim() is { Length: > 0 } given ? given
            : clientId == stored.ClientId ? stored.ClientSecret
            : null;
        if (secret is null)
            return Problems.Invalid("Gib auch das Client-Secret an.");
        // Anything else cannot be sent.
        if (new[] { clientId, secret }.Any(v => v.Length > MaxLength || v.Any(c => c is < '!' or > '~')))
            return Problems.Invalid("Client-ID oder Client-Secret enthält Zeichen, die dort nicht vorkommen, oder ist zu lang.");

        var config = new IgdbConfig(clientId, secret);
        switch (await igdb.TestAsync(config, ct))
        {
            case IgdbAccess.Refused:
                return Problems.Invalid("Twitch lehnt den Zugang ab. Prüfe Client-ID und Client-Secret.");
            case IgdbAccess.Silent:
                return Problems.Conflict("IGDB antwortet gerade nicht. Versuche es später noch einmal.");
        }
        settings.Save(config);
        pauses.Forget(igdb.Name);
        // IGDB may prove what was only guessed without it. Also after saving again, as a restart drops that work.
        await fetcher.ReopenUnsureAsync();
        return Results.Ok(Get(settings));
    }
}
