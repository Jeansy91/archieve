using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

public record NameChange(string Current, string Target);

/// <summary>What of one game is to be renamed, all of it or nothing.</summary>
/// <param name="Kind">"folder" or "name", see <see cref="StorageFinding"/>. A folder has exactly one name.</param>
public record Renaming(Guid GameId, string Kind, List<NameChange> Names);

public record Renamed(Guid GameId, string Title, string Kind, List<NameChange> Names);

/// <summary>What could not be renamed.</summary>
/// <param name="Message">German, shown as it is.</param>
public record NotRenamed(Guid GameId, string Title, string Kind, string Message);

/// <summary>What one request did.</summary>
/// <param name="UndoId">Null if there is nothing to undo, and after an undo.</param>
public record RenameResult(Guid? UndoId, List<Renamed> Renamed, List<NotRenamed> Failed, StorageReport Report);

/// <summary>
/// Gives folders of games and their versions the names that <see cref="StorageCheck"/> proposes. It never takes a
/// name from a client, nothing is ever overwritten, and what cannot be finished is put back.
/// </summary>
public partial class StorageRenamer(
    StorageSettings settings, StorageCheck check, GamesFolder folder, GamePackages packages, GameMedia media,
    LibraryScanner scanner, StartGuessSignal guesses, WishList wishes, StorageJobs jobs, StorageOriginals originals,
    IServiceScopeFactory scopes,
    ILogger<StorageRenamer> logger)
{
    private const int MaxUndos = 50;
    private const string Changed = "Der Ordner hat sich inzwischen geändert. Prüfe ihn noch einmal.";

    // One request at a time, which also guards the undos.
    private readonly SemaphoreSlim _lock = new(1, 1);
    // In memory only, oldest first.
    private readonly List<(Guid Id, List<Done> Steps)> _undos = [];

    /// <summary>A rename that happened, with what an undo needs to put everything back as it was.</summary>
    private record Done(Renaming Renaming, VersionState? Versions = null);

    /// <summary>
    /// What an admin said about the versions before and after a rename, and which versions could only be installed
    /// after it.
    /// </summary>
    private record VersionState(
        List<string>? OrderBefore, List<string>? OrderAfter, List<HiddenVersion> HiddenBefore,
        List<HiddenVersion> HiddenAfter, List<(string System, string? Version)> Gained);

    private const string Converting =
        "Archieve wandelt gerade eine Version dieses Spiels um. Warte, bis das fertig ist, oder brich den Auftrag ab.";

    private sealed class Refused(string message) : Exception(message);

    /// <summary>Renames what still fits the proposals of the current rules.</summary>
    /// <returns>Null while a scan is running.</returns>
    public async Task<RenameResult?> RenameAsync(List<Renaming> wanted)
    {
        await _lock.WaitAsync();
        try
        {
            using var hold = scanner.Hold();
            if (hold is null)
                return null;
            // Versions first: what they should be called also depends on the name of their folder.
            var (done, renamed, failed) = await RunAsync(
                [.. wanted.OrderBy(w => w.Kind == "folder").Select(w => new Done(w))], isUndo: false);
            Guid? undoId = null;
            if (done.Count > 0)
            {
                undoId = Guid.NewGuid();
                _undos.Add((undoId.Value, done));
                if (_undos.Count > MaxUndos)
                    _undos.RemoveAt(0);
            }
            return await FinishAsync(undoId, renamed, failed);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Takes one earlier request back.</summary>
    /// <returns>Not known: never there or used up. No result while a scan is running.</returns>
    public async Task<(bool IsKnown, RenameResult? Result)> UndoAsync(Guid undoId)
    {
        await _lock.WaitAsync();
        try
        {
            var index = _undos.FindIndex(u => u.Id == undoId);
            if (index < 0)
                return (false, null);
            using var hold = scanner.Hold();
            if (hold is null)
                return (true, null);
            var steps = _undos[index].Steps;
            var latestFirst = Enumerable.Reverse(steps).ToList();
            var back = latestFirst.Select(s => s with
            {
                Renaming = s.Renaming with { Names = [.. s.Renaming.Names.Select(n => new NameChange(n.Target, n.Current))] },
            }).ToList();
            var (done, renamed, failed) = await RunAsync(back, isUndo: true);
            // What failed may be tried again.
            var left = latestFirst.Where((_, i) => !done.Any(d => ReferenceEquals(d.Renaming.Names, back[i].Renaming.Names)))
                .Reverse().ToList();
            if (left.Count == 0)
                _undos.RemoveAt(index);
            else
                _undos[index] = (undoId, left);
            return (true, await FinishAsync(null, renamed, failed));
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<RenameResult> FinishAsync(Guid? undoId, List<Renamed> renamed, List<NotRenamed> failed)
    {
        if (renamed.Count > 0)
        {
            check.Resolve([.. renamed.SelectMany(r => r.Names.Select(n => (r.GameId, r.Kind, n.Current)))]);
            guesses.Wake();
            try
            {
                await wishes.CheckAsync(CancellationToken.None);
            }
            catch (Exception e)
            {
                // The names are changed, which the answer has to say.
                logger.LogError(e, "Checking the wish list failed.");
            }
        }
        return new RenameResult(undoId, renamed, failed, check.Report());
    }

    private async Task<(List<Done>, List<Renamed>, List<NotRenamed>)> RunAsync(List<Done> steps, bool isUndo)
    {
        var done = new List<Done>();
        var renamed = new List<Renamed>();
        var failed = new List<NotRenamed>();
        var rules = settings.Current;
        // What other games want to be called, before anything is renamed: of two that want the same name, none gets it.
        var wanted = isUndo || steps.All(s => s.Renaming.Kind != "folder") ? [] : await WantedFoldersAsync(rules);

        foreach (var step in steps)
        {
            var (id, kind, names) = step.Renaming;
            var title = "";
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
                if (await db.Games.SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
                    throw new Refused("Dieses Spiel gibt es nicht mehr.");
                title = game.Title;
                if (jobs.IsRunning(id))
                    throw new Refused(Converting);
                var result = kind == "folder"
                    ? await RenameFolderAsync(db, game, step, isUndo, rules, wanted)
                    : await RenameVersionsAsync(db, game, step, isUndo);
                done.Add(result);
                renamed.Add(new Renamed(id, game.Title, kind, names));
            }
            catch (Refused e)
            {
                failed.Add(new NotRenamed(id, title, kind, e.Message));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "{Game} cannot be renamed.", title);
                failed.Add(new NotRenamed(id, title, kind, kind == "folder"
                    ? "Archieve kann den Ordner nicht umbenennen. Prüfe, ob Archieve (Benutzer 1654) im Spieleordner selbst schreiben darf und ob kein anderes Programm den Ordner benutzt."
                    : "Archieve kann im Ordner des Spiels nicht umbenennen. Prüfe, ob Archieve (Benutzer 1654) dort schreiben darf und ob kein anderes Programm die Dateien benutzt."));
            }
            catch (Exception e)
            {
                // One game must not stop the others.
                logger.LogError(e, "Renaming {Game} failed.", title);
                failed.Add(new NotRenamed(id, title, kind, "Das Umbenennen hat nicht geklappt. Versuche es noch einmal. Mehr steht im Protokoll des Servers."));
            }
        }
        return (done, renamed, failed);
    }

    private async Task<List<(Guid Id, string Root, string Target)>> WantedFoldersAsync(StorageRules rules)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync();
        return [.. games.Select(g => (Game: g, Target: StorageCheck.FolderTarget(rules, g)))
            .Where(g => g.Target is not null && IsFolder(g.Game.Folder))
            .Select(g => (g.Game.Id, StorageCheck.Split(g.Game.Folder).Root, g.Target!))];
    }

    private bool IsFolder(string key)
    {
        try
        {
            return Directory.Exists(folder.PathOf(key));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private async Task<Done> RenameFolderAsync(
        ArchieveDb db, Game game, Done step, bool isUndo, StorageRules rules, List<(Guid Id, string Root, string Target)> wanted)
    {
        var (current, target) = step.Renaming.Names[0];
        var key = game.Folder;
        if (!IsFolder(key) || StorageCheck.Split(key).Name != current)
            throw new Refused(Changed);
        var newKey = StorageCheck.Split(key).Root + target;
        var path = folder.PathOf(key);
        var targetPath = folder.PathOf(newKey);
        // A game that is not found at the moment keeps its name: it may only be on a drive that is not connected.
        if (await db.Games.AnyAsync(g => g.Folder == newKey && g.Id != game.Id))
            throw new Refused($"Den Ordnernamen „{target}“ hat noch ein Spiel, das Archieve gerade nicht findet. Wähle für dieses Spiel einen anderen Namen.");

        var isMoved = false;
        var written = await media.MoveAsync(db, game, Move, MoveBack);
        if (!written)
            throw new Refused("Archieve kann die „game.nfo“ im Ordner nicht schreiben, ohne sie ginge das Spiel nach dem Umbenennen verloren. Prüfe, ob Archieve (Benutzer 1654) dort schreiben darf und ob dort keine „game.nfo“ eines anderen Programms liegt.");
        // The start guesser may have looked for the old folder meanwhile.
        await db.Games.Where(g => g.Id == game.Id && g.StartGuessState == "unreadable")
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.StartGuessState, (string?)null));
        return new Done(step.Renaming);

        string Move()
        {
            // "game.nfo" may just have said something else than the database.
            if (!isUndo && StorageCheck.FolderTarget(rules, game) != target)
                throw new Refused(Changed);
            var parent = Path.GetDirectoryName(path)!;
            if (!isUndo && wanted.Any(w => w.Id != game.Id && w.Root == StorageCheck.Split(key).Root
                    && StorageNames.SameName(w.Target, target)))
                throw new Refused(Taken(target));
            CheckFree(parent, current, target);
            Directory.Move(path, targetPath);
            isMoved = true;
            return newKey;
        }

        void MoveBack()
        {
            if (isMoved)
                TryMove(targetPath, path);
        }
    }

    private static string Taken(string target) =>
        $"„{target}“ gibt es schon oder ist doppelt vergeben. Benenne eines von beiden selbst um und prüfe noch einmal.";

    private static void CheckFree(string parent, string current, string target)
    {
        if (Directory.EnumerateFileSystemEntries(parent).Select(p => Path.GetFileName(p))
            .Any(e => e != current && StorageNames.SameName(e, target)))
            throw new Refused(Taken(target));
    }

    private static void Move(string from, string to)
    {
        if (Directory.Exists(from))
            Directory.Move(from, to);
        else
            File.Move(from, to);
    }

    private void TryMove(string from, string to)
    {
        try
        {
            Move(from, to);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{From} could not be renamed back to {To}.", from, to);
        }
    }

    private async Task<Done> RenameVersionsAsync(ArchieveDb db, Game game, Done step, bool isUndo)
    {
        var names = step.Renaming.Names;
        var moved = new List<(string From, string To)>();
        VersionState? state = null;

        await media.UpdateAsync(db, game, () =>
        {
            if (!IsFolder(game.Folder))
                throw new Refused(Changed);
            var path = folder.PathOf(game.Folder);
            var found = packages.PackagesOf(game.Folder);
            var targets = names.ToDictionary(n => n.Current, n => n.Target);
            if (isUndo)
            {
                if (names.Any(n => found.All(p => p.Name != n.Current)))
                    throw new Refused(Changed);
            }
            else
            {
                var proposed = StorageCheck.NameTargets(game, found, path);
                foreach (var name in names)
                {
                    var match = proposed.Find(p => p.Package.Name == name.Current && p.Target == name.Target);
                    if (match.Package is null)
                        throw new Refused(Changed);
                    if (match.IsTaken)
                        throw new Refused(Taken(name.Target));
                }
            }
            foreach (var name in names)
                CheckFree(path, name.Current, name.Target);

            var pairs = found.Where(p => targets.ContainsKey(p.Name))
                .Select(p => (Old: p, New: GamePackages.Renamed(p, targets[p.Name]))).ToList();
            if (pairs.Any(p => !p.New.IsArchive && !GamePackages.IsVersionFolder(p.New.Name)))
                throw new Refused("Unter dem neuen Namen würde Archieve den Ordner nicht mehr als Version erkennen. Benenne ihn selbst um.");
            var after = found.Select(p => targets.TryGetValue(p.Name, out var target) ? GamePackages.Renamed(p, target) : p)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var gained = CheckInstallable(
                game, found, after, targets, step.Versions?.Gained ?? [],
                version => $"Danach ließe sich Version „{version}“ nicht mehr installieren. Benenne alle Versionen dieses Spiels zusammen um.");

            var (orderBefore, hiddenBefore) = (game.VersionOrder, game.HiddenVersions);
            var changes = pairs.Where(p => p.Old.System != p.New.System || !Same(p.Old.Version, p.New.Version)).ToList();
            // An undo puts back exactly what was there, unless an admin changed it since.
            game.VersionOrder = isUndo && step.Versions is { } o && SameList(orderBefore, o.OrderAfter)
                ? o.OrderBefore
                : NewOrder(orderBefore, changes, found, after);
            game.HiddenVersions = isUndo && step.Versions is { } h && SameList(hiddenBefore, h.HiddenAfter)
                ? h.HiddenBefore
                : NewHidden(hiddenBefore, changes, found, after);
            game.RenamedVersions = NewRenamed(game.RenamedVersions, changes);
            state = new VersionState(orderBefore, game.VersionOrder, hiddenBefore, game.HiddenVersions, gained);

            try
            {
                foreach (var name in names)
                {
                    var (from, to) = (Path.Join(path, name.Current), Path.Join(path, name.Target));
                    Move(from, to);
                    moved.Add((from, to));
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

        return new Done(step.Renaming, state);

        void MoveBack()
        {
            foreach (var (from, to) in Enumerable.Reverse(moved))
                TryMove(to, from);
            moved.Clear();
        }
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameList<T>(List<T>? a, List<T>? b) => a is null ? b is null : b is not null && a.SequenceEqual(b);

    /// <summary>A rename must not make a version unreachable, for example by breaking a chain of updates.</summary>
    /// <param name="exempt">Versions that may get lost, because only the rename that is undone brought them.</param>
    /// <returns>The versions that can only be installed with the new names.</returns>
    private static List<(string System, string? Version)> CheckInstallable(
        Game game, List<GamePackage> before, List<GamePackage> after, Dictionary<string, string> targets,
        List<(string System, string? Version)> exempt, Func<string?, string> refusal)
    {
        var now = GamePackages.ContentOf(before, game.VersionOrder, game.HiddenVersions).Versions;
        var then = GamePackages.ContentOf(after, null).Versions;
        var kept = new HashSet<GameVersion>();
        foreach (var version in now)
        {
            var last = before.First(p => p.Name == version.Packages[^1] && p.System == version.System);
            var image = targets.TryGetValue(last.Name, out var target) ? GamePackages.Renamed(last, target) : last;
            if (then.FirstOrDefault(v => v.System == image.System && Same(v.Version, image.Version)) is { } found)
                kept.Add(found);
            else if (!exempt.Any(e => e.System == version.System && Same(e.Version, version.Version)))
                throw new Refused(refusal(version.Version));
        }
        return [.. then.Where(v => !kept.Contains(v)).Select(v => (v.System, v.Version))];
    }

    private static bool Has(List<GamePackage> found, string system, string? version) =>
        found.Any(p => p.System == system && Same(p.Version, version));

    // The new name takes the place of the old one. One that was there already keeps its own.
    private static List<string>? NewOrder(
        List<string>? order, List<(GamePackage Old, GamePackage New)> changes, List<GamePackage> before, List<GamePackage> after)
    {
        if (order is null)
            return null;
        var result = order.SelectMany(version =>
        {
            var renamed = changes.Where(c => Same(c.Old.Version, version)).ToList();
            if (renamed.Count == 0)
                return [version];
            var fresh = renamed.Where(c => !Has(before, c.New.System, c.New.Version)).Select(c => c.New.Version!);
            return after.Any(p => Same(p.Version, version)) ? fresh.Append(version) : fresh;
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return result.Count > 0 ? result : null;
    }

    // The same for what is hidden.
    private static List<HiddenVersion> NewHidden(
        List<HiddenVersion> hidden, List<(GamePackage Old, GamePackage New)> changes, List<GamePackage> before,
        List<GamePackage> after)
    {
        var fresh = changes.Where(c => !Has(before, c.New.System, c.New.Version)).ToList();
        var result = new List<HiddenVersion>();
        foreach (var entry in hidden)
        {
            var renamed = changes.Where(c => c.Old.System == entry.System && Same(c.Old.Version, entry.Version)).ToList();
            if (renamed.Count == 0)
            {
                // A leftover entry must not hide what only now gets this name.
                if (!fresh.Any(c => c.New.System == entry.System && Same(c.New.Version, entry.Version)))
                    result.Add(entry);
                continue;
            }
            result.AddRange(renamed.Where(fresh.Contains).Select(c => new HiddenVersion(c.New.System, c.New.Version)));
            if (Has(after, entry.System, entry.Version))
                result.Add(entry);
        }
        return [.. result.Distinct()];
    }

    private static List<RenamedVersion> NewRenamed(
        List<RenamedVersion> known, List<(GamePackage Old, GamePackage New)> changes)
    {
        var result = known;
        foreach (var (old, renamed) in changes)
        {
            // A name that was wrongly read as a complete version, or as another system, is not the same version.
            if (old.System != renamed.System || old.From is null != renamed.From is null
                || old.Version is not { } from || renamed.Version is not { } to)
                continue;
            result = [.. result
                .Select(r => r.System == old.System && Same(r.New, from) ? r with { New = to } : r)
                .Append(new RenamedVersion(old.System, from, to))
                .Where(r => !Same(r.Old, r.New))
                .DistinctBy(r => (r.System, r.Old.ToUpperInvariant(), r.New.ToUpperInvariant()))];
        }
        return result;
    }
}
