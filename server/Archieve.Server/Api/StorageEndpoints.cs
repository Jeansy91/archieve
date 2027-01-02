using Archieve.Server.Auth;
using Archieve.Server.Library;

namespace Archieve.Server.Api;

/// <summary>The rules for storing versions and what in the games folders deviates from them, for admins only.</summary>
public static class StorageEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/manage/storage").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("", Get);
        admin.MapPut("/rules", Put);
        admin.MapPost("/check", Check);
    }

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
