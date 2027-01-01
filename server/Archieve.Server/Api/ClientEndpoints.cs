namespace Archieve.Server.Api;

/// <summary>Where the installer of the Windows client lies. The Docker image brings it along.</summary>
public record ClientFolder(string Path);

public record ClientInstaller(string Name, long Size);

/// <param name="Installer">Null if this server has none, like an image that was built by hand.</param>
public record ClientInfo(ClientInstaller? Installer);

/// <summary>The Windows client itself. Everyone signed in may download it.</summary>
public static class ClientEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/client", GetClient).RequireAuthorization();
        api.MapGet("/client/installer", GetInstaller).RequireAuthorization();
    }

    private static IResult GetClient(ClientFolder folder)
    {
        try
        {
            return Results.Ok(new ClientInfo(Find(folder) is { } file ? new ClientInstaller(file.Name, file.Length) : null));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Results.Ok(new ClientInfo(null));
        }
    }

    /// <summary>Answers range requests, so an interrupted download can go on where it stopped.</summary>
    private static IResult GetInstaller(ClientFolder folder)
    {
        try
        {
            if (Find(folder) is not { } file)
                return Missing();
            return Results.File(
                new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true),
                "application/octet-stream",
                file.Name,
                lastModified: file.LastWriteTimeUtc,
                enableRangeProcessing: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Missing();
        }
    }

    private static FileInfo? Find(ClientFolder folder)
    {
        var directory = new DirectoryInfo(folder.Path);
        return directory.Exists
            ? directory.EnumerateFiles("*-setup.exe").MaxBy(f => f.LastWriteTimeUtc)
            : null;
    }

    private static IResult Missing() => Problems.NotFound("Dieser Server hat keinen Installer für den Windows-Client.");
}
