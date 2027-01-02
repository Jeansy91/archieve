using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>An original that could not be deleted.</summary>
/// <param name="Message">German, shown as it is.</param>
public record OriginalFailure(Guid GameId, string Name, string Message);

public record OriginalsDeleted(List<OriginalFailure> Failed, List<OriginalInfo> Originals);

// Putting kept originals back belongs here, because it must not run next to a rename.
public partial class StorageRenamer
{
    /// <summary>Moves an original back to its place and removes the update that had replaced it.</summary>
    /// <returns>Not known: there is no such original. A problem says why it stays, in German.</returns>
    public async Task<(bool IsKnown, string? Problem)> RestoreAsync(Guid gameId, string name)
    {
        await _lock.WaitAsync();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.SingleOrDefaultAsync(g => g.Id == gameId && !g.IsMissing) is not { } game
                || !IsFolder(game.Folder)
                || originals.In(folder.PathOf(game.Folder)).All(o => o.Name != name))
                return (false, null);
            if (jobs.IsRunning(gameId))
                return (true, Converting);
            try
            {
                await PutBackAsync(db, game, name);
            }
            catch (Refused e)
            {
                return (true, e.Message);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "{Original} of {Game} cannot be put back.", name, game.Title);
                return (true, "Archieve kann im Ordner des Spiels nicht schreiben. Prüfe, ob Archieve (Benutzer 1654) dort schreiben darf und ob kein anderes Programm die Dateien benutzt.");
            }
            guesses.Wake();
            check.Again();
            return (true, null);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task PutBackAsync(ArchieveDb db, Game game, string name)
    {
        var moved = new List<(string From, string To)>();
        string path = "", trash = "";
        Action? repoint = null;
        await media.UpdateAsync(db, game, () =>
        {
            path = folder.PathOf(game.Folder);
            var manifest = originals.In(path).FirstOrDefault(o => o.Name == name).Manifest
                ?? throw new Refused("Dieses Original gibt es nicht mehr.");
            if (!originals.IsFree(path, name))
                throw new Refused($"„{name}“ gibt es im Ordner des Spiels schon. Archieve überschreibt nichts: räume den Platz selbst frei.");
            var original = Path.Join(StorageOriginals.FolderOf(path), name);
            var replacedBy = manifest.ReplacedBy;
            // Only a plain name can stand for a package in the game's folder.
            var replacement = replacedBy is "." or ".." || replacedBy.AsSpan().IndexOfAny('/', '\\') >= 0
                ? throw new Refused("Die Angaben zu diesem Original sind beschädigt.")
                : Path.Join(path, replacedBy);
            var isThere = File.Exists(replacement) || Directory.Exists(replacement);
            if (isThere && !StorageOriginals.StampsOf(replacement).SequenceEqual(manifest.Replacement))
                throw new Refused($"„{replacedBy}“ wurde seit dem Umwandeln geändert. Archieve löscht es deshalb nicht. Verschiebe es selbst und versuche es noch einmal.");

            var before = packages.PackagesOf(game.Folder);
            // The manifest is only a file, it must not have anything else deleted.
            if (isThere && before.All(p => p.Name != replacedBy))
                throw new Refused($"„{replacedBy}“ ist kein Paket dieses Spiels. Archieve löscht es deshalb nicht. Verschiebe es selbst und versuche es noch einmal.");
            var stamps = StorageOriginals.StampsOf(original);
            var isArchive = File.Exists(original);
            var returning = GamePackages.Renamed(
                new GamePackage(name, null, null, "windows", isArchive, stamps.Sum(s => s.Size),
                    new DateTime(stamps.Count == 0 ? 0 : stamps.Max(s => s.Ticks), DateTimeKind.Utc)), name);
            var after = before.Where(p => p.Name != replacedBy).Append(returning)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            CheckInstallable(game, before, after, [], [],
                version => $"Ohne „{replacedBy}“ ließe sich Version „{version}“ nicht mehr installieren.");

            try
            {
                Move(original, Path.Join(path, name));
                moved.Add((original, Path.Join(path, name)));
                if (isThere)
                {
                    // Moved away in one step, so that a crash never leaves half an update behind.
                    trash = StorageOriginals.Create(path, "work", Guid.NewGuid().ToString("N"));
                    Move(replacement, Path.Join(trash, replacedBy));
                    moved.Add((replacement, Path.Join(trash, replacedBy)));
                    // The same version in another format: older originals that named it, now mean this one.
                    var removed = before.First(p => p.Name == replacedBy);
                    if ((removed.Version, removed.From, removed.System) == (returning.Version, returning.From, returning.System))
                        repoint = () => originals.Repoint(path, replacedBy, manifest.Replacement, name, stamps);
                }
            }
            catch
            {
                MoveBack();
                throw;
            }
            media.RememberPackages(db, game);
            return Task.CompletedTask;
        }, rollback: MoveBack);
        repoint?.Invoke();

        try
        {
            if (trash != "")
                Directory.Delete(trash, recursive: true);
            File.Delete(StorageOriginals.ManifestOf(path, name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Leftovers of {Original} could not be removed.", name);
        }
        StorageOriginals.Tidy(path);

        void MoveBack()
        {
            foreach (var (from, to) in Enumerable.Reverse(moved))
                TryMove(to, from);
            moved.Clear();
        }
    }

    /// <summary>Deletes originals for good. Only such that the list shows.</summary>
    public async Task<OriginalsDeleted> DeleteOriginalsAsync(List<(Guid GameId, string Name)> wanted)
    {
        await _lock.WaitAsync();
        try
        {
            var failed = new List<OriginalFailure>();
            var games = originals.Games().ToDictionary(g => g.Id, g => g.Path);
            foreach (var (gameId, name) in wanted.Distinct())
            {
                if (!games.TryGetValue(gameId, out var path) || originals.In(path).All(o => o.Name != name))
                {
                    failed.Add(new OriginalFailure(gameId, name, "Dieses Original gibt es nicht mehr."));
                    continue;
                }
                try
                {
                    var original = Path.Join(StorageOriginals.FolderOf(path), name);
                    if (Directory.Exists(original))
                        Directory.Delete(original, recursive: true);
                    else
                        File.Delete(original);
                    File.Delete(StorageOriginals.ManifestOf(path, name));
                    StorageOriginals.Tidy(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(e, "{Original} cannot be deleted.", name);
                    failed.Add(new OriginalFailure(gameId, name,
                        "Archieve kann das Original nicht löschen. Prüfe, ob Archieve (Benutzer 1654) dort schreiben darf."));
                }
            }
            return new OriginalsDeleted(failed, originals.List());
        }
        finally
        {
            _lock.Release();
        }
    }
}
