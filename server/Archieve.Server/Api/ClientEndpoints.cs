using System.Text;

namespace Archieve.Server.Api;

/// <summary>Where the installer of the Windows client lies. The Docker image brings it along.</summary>
public record ClientFolder(string Path);

public record ClientInstaller(string Name, long Size);

/// <summary>What the server offers of the Windows client.</summary>
/// <param name="Installer">Null if this server has none, like an image that was built by hand.</param>
/// <param name="Signature">Text of the minisign file next to the installer, null without one. The client checks it.</param>
public record ClientInfo(ClientInstaller? Installer, string? Signature);

/// <summary>The Windows client itself. Everyone signed in may download it.</summary>
public static class ClientEndpoints
{
    private const int MaxSignatureBytes = 4 * 1024;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/client", GetClient).RequireAuthorization();
        api.MapGet("/client/installer", GetInstaller).RequireAuthorization();
    }

    private static IResult GetClient(ClientFolder folder)
    {
        try
        {
            return Results.Ok(Find(folder) is { } file
                ? new ClientInfo(new ClientInstaller(file.Name, file.Length), ReadSignature(file))
                : new ClientInfo(null, null));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Results.Ok(new ClientInfo(null, null));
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

    /// <summary>A signature that cannot be read or is too large counts as none, the installer is offered anyway.</summary>
    private static string? ReadSignature(FileInfo installer)
    {
        try
        {
            using var stream = new FileStream(installer.FullName + ".minisig", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxSignatureBytes + 1];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return length <= MaxSignatureBytes ? Encoding.UTF8.GetString(buffer, 0, length) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IResult Missing() => Problems.NotFound("Dieser Server hat keinen Installer für den Windows-Client.");
}
