using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <summary>What the client reports about its PC.</summary>
/// <param name="Games">The games installed on the PC.</param>
public record DeviceRegistration(string? Name, string? System, List<DeviceFolder>? Folders, List<Guid>? Games);

public record DeviceId(Guid Id);

/// <summary>The install orders waiting for a PC.</summary>
/// <param name="Orders">The active ones, oldest first.</param>
public record DeviceOrders(Guid Device, string Revision, List<DeviceOrder> Orders);

public record DeviceOrder(Guid Id, Guid GameId, string Title, string? Folder);

public record OrderReport(string? State, long Done, long Total, string? Error);

public record DeviceInfo(
    Guid Id, string Name, string System, bool IsOnline, DateTime LastSeenAt, List<DeviceFolder> Folders, List<Guid> Games);

/// <summary>An order to install a game on one of the user's PCs.</summary>
/// <param name="Folder">Null: the default folder of the PC.</param>
public record InstallRequest(Guid GameId, Guid DeviceId, string? Folder);

public record InstallDevice(Guid Id, string Name, bool IsOnline);

public record InstallGame(Guid Id, string Title, string? Cover, string? Picture);

public record Install(
    Guid Id, InstallDevice Device, InstallGame Game, string? Folder, string State, long Done, long Total,
    string? Error, DateTime CreatedAt);

/// <summary>
/// Installing from the web: a PC with the client says what it is and asks for orders, the browser of the same
/// user gives them. Everyone only sees their own, admins too.
/// </summary>
public static class DeviceEndpoints
{
    private const int MaxName = 64;
    private const int MaxPath = 1000;
    private const int MaxFolders = 32;
    private const int MaxGames = 20_000;
    private const int MaxError = 1000;
    private const int MaxOrders = 200;
    private const int MaxDevices = 20;
    private const long MaxBody = 2 * 1024 * 1024;
    private static readonly TimeSpan KeepFinished = TimeSpan.FromDays(7);
    private static readonly TimeSpan SaveContactEvery = TimeSpan.FromMinutes(5);

    public static void Map(RouteGroupBuilder api)
    {
        // For the client on the PC.
        var device = api.MapGroup("/device").RequireAuthorization().AddEndpointFilter(async (context, next) =>
            SessionAuth.BearerToken(context.HttpContext.Request) is null
                ? Problems.Forbidden("Das geht nur mit dem Client auf deinem PC.")
                : await next(context));
        device.MapPut("", Register).WithMetadata(new RequestSizeLimitAttribute(MaxBody));
        device.MapDelete("", Unregister);
        device.MapGet("/orders", Poll);
        device.MapPut("/orders/{id:guid}", Report).WithMetadata(new RequestSizeLimitAttribute(MaxBody));

        // For the browser.
        var user = api.MapGroup("").RequireAuthorization();
        user.MapGet("/devices", ListDevices);
        user.MapDelete("/devices/{id:guid}", RemoveDevice);
        user.MapGet("/installs", ListInstalls);
        user.MapPost("/installs", Add);
        user.MapPost("/installs/{id:guid}/retry", Retry);
        user.MapDelete("/installs/{id:guid}", Delete);
    }

    private static async Task<IResult> Register(
        DeviceRegistration? body, ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time)
    {
        var name = body?.Name?.Trim() ?? "";
        if (body is null || name.Length is 0 or > MaxName || name.Any(char.IsControl))
            return Problems.Invalid($"Der Name des PCs muss 1 bis {MaxName} Zeichen lang sein.");
        if (body.System is not { } system || !GamePackages.Systems.Contains(system))
            return Problems.Invalid("Als System gibt es windows, linux und mac.");
        if (body.Folders is not { Count: <= MaxFolders } folders
            || folders.Any(f => f?.Path is not { Length: > 0 and <= MaxPath } path || path.Any(char.IsControl) || f.Free < 0)
            || folders.Select(f => f.Path).Distinct().Count() != folders.Count
            || (folders.Count > 0 && folders.Count(f => f.IsDefault) != 1))
            return Problems.Invalid("Diese Installationsordner sind ungültig.");
        if (body.Games is not { Count: <= MaxGames } games)
            return Problems.Invalid("Diese Liste der installierten Spiele ist ungültig.");

        var session = SessionAuth.SessionId(principal);
        var now = time.GetUtcNow().UtcDateTime;
        // Only games that exist are kept. A client reports again and again, so one that appears later is not lost.
        var known = (await db.Games.AsNoTracking().Select(g => g.Id).ToListAsync()).ToHashSet();
        // The transaction takes SQLite's write lock, so two registrations at once do not add two devices.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var device = await db.Devices.SingleOrDefaultAsync(d => d.SessionId == session);
        if (device is null)
        {
            if (await OwnDevices(db, principal, time).CountAsync() >= MaxDevices)
                return Problems.Conflict(
                    $"Du hast schon {MaxDevices} PCs verbunden. Entferne zuerst einen, den du nicht mehr brauchst.");
            db.Devices.Add(device = new Device { SessionId = session, Name = name, System = system, LastSeenAt = now });
            // PCs that went with their session leave something behind in the hub.
            hub.Prune();
        }
        device.Name = name;
        device.System = system;
        device.Folders = folders;
        device.Games = [.. games.Distinct().Where(known.Contains)];
        if (now - device.LastSeenAt >= SaveContactEvery)
            device.LastSeenAt = now;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        hub.Contact(device.Id);
        return Results.Ok(new DeviceId(device.Id));
    }

    private static async Task<IResult> Unregister(ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub)
    {
        var session = SessionAuth.SessionId(principal);
        var id = await db.Devices.Where(d => d.SessionId == session).Select(d => (Guid?)d.Id).SingleOrDefaultAsync();
        if (id is { } device)
        {
            await db.Devices.Where(d => d.Id == device).ExecuteDeleteAsync();
            hub.Remove(device);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> Poll(
        ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time, IHostApplicationLifetime lifetime,
        CancellationToken ct, string? seen = null)
    {
        var session = SessionAuth.SessionId(principal);
        var device = await db.Devices.AsNoTracking().Where(d => d.SessionId == session)
            .Select(d => new { d.Id, d.LastSeenAt }).SingleOrDefaultAsync(ct);
        if (device is null)
            return NotRegistered();
        await ContactAsync(db, hub, time, device.Id, device.LastSeenAt);

        if (seen is not null)
        {
            using var end = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
            await hub.WaitAsync(device.Id, seen, end.Token);
            if (ct.IsCancellationRequested)
                return Results.Empty;
        }

        // Read before the orders: what changes in between is then asked for again.
        var revision = hub.Revision(device.Id);
        var now = time.GetUtcNow().UtcDateTime;
        // One query, so that a PC which has just been removed never gets an empty list, which would cancel its work.
        // Games that are missing at the moment stay in the list for the same reason.
        var found = await db.Devices.AsNoTracking()
            .Where(d => d.SessionId == session && d.Session.ExpiresAt > now)
            .Select(d => new
            {
                d.Id,
                Orders = d.Orders.Where(o => o.FinishedAt == null).OrderBy(o => o.CreatedAt).ThenBy(o => o.Id)
                    .Select(o => new DeviceOrder(o.Id, o.GameId, o.Game.Title, o.Folder)).ToList(),
            })
            .SingleOrDefaultAsync(ct);
        return found is null ? NotRegistered() : Results.Ok(new DeviceOrders(found.Id, revision, found.Orders));

        static IResult NotRegistered() => Problems.NotFound("Dieser PC ist nicht angemeldet.");
    }

    private static async Task<IResult> Report(
        Guid id, OrderReport? body, ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time)
    {
        if (body?.State is not (InstallOrder.Waiting or InstallOrder.Loading or InstallOrder.Unpacking
                or InstallOrder.Failed or InstallOrder.Done)
            || body.Done < 0 || body.Total < 0)
            return Problems.Invalid("Diese Meldung zum Fortschritt ist ungültig.");

        var session = SessionAuth.SessionId(principal);
        // Held while reading and writing, so that a cancel or another report cannot come in between.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var order = await db.InstallOrders.Include(o => o.Device)
            .SingleOrDefaultAsync(o => o.Id == id && o.Device.SessionId == session);
        if (order is null)
            return Problems.NotFound("Diesen Auftrag gibt es nicht mehr.");
        var device = order.Device;
        if (order.FinishedAt is null)
        {
            order.State = body.State;
            order.Error = Cut(body.Error);
            if (body.State is InstallOrder.Done or InstallOrder.Failed)
                order.FinishedAt = time.GetUtcNow().UtcDateTime;
            if (body.State == InstallOrder.Done && !device.Games.Contains(order.GameId))
                device.Games = [.. device.Games, order.GameId];
            await db.SaveChangesAsync();
            hub.Report(device.Id, id, body.Done, body.Total);
        }
        await transaction.CommitAsync();
        await ContactAsync(db, hub, time, device.Id, device.LastSeenAt);
        return Results.NoContent();

        static string? Cut(string? error) => error is not { Length: > MaxError }
            ? error
            // Not in the middle of a character that takes two.
            : error[..(char.IsHighSurrogate(error[MaxError - 1]) ? MaxError - 1 : MaxError)];
    }

    private static async Task<List<DeviceInfo>> ListDevices(
        ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time, CancellationToken ct)
    {
        var devices = await OwnDevices(db, principal, time).AsNoTracking().ToListAsync(ct);
        return [.. devices.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Id).Select(d =>
        {
            var seen = hub.LastSeen(d.Id, d.LastSeenAt);
            return new DeviceInfo(d.Id, d.Name, d.System, hub.IsOnline(seen), seen, d.Folders, d.Games);
        })];
    }

    private static async Task<IResult> RemoveDevice(
        Guid id, ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time)
    {
        var session = await OwnDevices(db, principal, time).Where(d => d.Id == id)
            .Select(d => (Guid?)d.SessionId).SingleOrDefaultAsync();
        if (session is null)
            return UnknownDevice();
        // The device and its orders go with the session.
        await db.Sessions.Where(s => s.Id == session).ExecuteDeleteAsync();
        hub.Remove(id);
        return Results.NoContent();
    }

    private static async Task<List<Install>> ListInstalls(
        ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time, CancellationToken ct)
    {
        await RemoveOldAsync(db, hub, time);
        var orders = await OwnOrders(db, principal, time).AsNoTracking().Include(o => o.Device).Include(o => o.Game)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).ToListAsync(ct);
        return [.. orders.Select(o => InstallOf(o, o.Game, hub))];
    }

    private static async Task<IResult> Add(
        InstallRequest? body, ClaimsPrincipal principal, ArchieveDb db, GamePackages packages, DeviceHub hub,
        TimeProvider time)
    {
        if (body is null)
            return Problems.Invalid("Gib an, welches Spiel auf welchen PC soll.");
        await RemoveOldAsync(db, hub, time);
        var system = await OwnDevices(db, principal, time).Where(d => d.Id == body.DeviceId)
            .Select(d => d.System).SingleOrDefaultAsync();
        if (system is null)
            return UnknownDevice();
        if (await db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == body.GameId && !g.IsMissing) is not { } game)
            return Problems.NotFound("Dieses Spiel gibt es nicht mehr.");
        if (!game.IsReady)
            return NotReleased();

        // Read before the transaction, which should not hold up others while a drive wakes up.
        bool? isAvailable;
        try
        {
            isAvailable = packages.Read(game.Folder, game.VersionOrder, game.HiddenVersions).Versions
                .Any(v => v.System == system && v.IsOffered);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            isAvailable = null;
        }

        // The transaction takes SQLite's write lock, so two requests at once cannot both add the order.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var device = await OwnDevices(db, principal, time).Include(d => d.Orders)
            .SingleOrDefaultAsync(d => d.Id == body.DeviceId);
        if (device is null)
            return UnknownDevice();
        if (device.Folders.Count == 0)
            return Problems.Conflict("Auf diesem PC ist noch kein Installationsordner gewählt. Wähle zuerst einen im Client.");
        if (body.Folder is not null && device.Folders.All(f => f.Path != body.Folder))
            return Problems.Invalid("Diesen Ordner gibt es auf dem PC nicht.");
        if (device.Games.Contains(game.Id))
            return Problems.Conflict("Dieses Spiel ist auf diesem PC schon installiert.");
        var old = device.Orders.Find(o => o.GameId == game.Id);
        if (old is { FinishedAt: null })
            return Problems.Conflict("Dieses Spiel wird auf diesem PC schon installiert.");
        if (isAvailable is null)
            return DownloadEndpoints.Unreadable();
        if (isAvailable == false)
            return Problems.Conflict("Von diesem Spiel gibt es keine Version für das System dieses PCs.");
        if (device.Orders.Count - (old is null ? 0 : 1) >= MaxOrders)
            return Problems.Conflict("Für diesen PC gibt es schon zu viele Aufträge. Räume zuerst die Liste auf.");

        if (old is not null)
        {
            db.InstallOrders.Remove(old);
            // Saved first, because there is only room for one order per game.
            await db.SaveChangesAsync();
        }
        var order = new InstallOrder
        {
            DeviceId = device.Id,
            Device = device,
            GameId = game.Id,
            Folder = body.Folder,
            CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        db.InstallOrders.Add(order);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        if (old is not null)
            hub.Forget(device.Id, old.Id);
        hub.Change(device.Id);
        return Results.Ok(InstallOf(order, game, hub));
    }

    private static IResult NotReleased() =>
        Problems.Conflict("Dieses Spiel ist noch nicht freigegeben und lässt sich deshalb nicht installieren.");

    private static async Task<IResult> Retry(
        Guid id, ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var order = await OwnOrders(db, principal, time).Include(o => o.Device).Include(o => o.Game)
            .SingleOrDefaultAsync(o => o.Id == id);
        if (order is null)
            return UnknownOrder();
        if (order.State != InstallOrder.Failed)
            return Problems.Conflict("Nur eine fehlgeschlagene Installation lässt sich noch einmal versuchen.");
        if (!order.Game.IsReady)
            return NotReleased();
        order.State = InstallOrder.Waiting;
        order.Error = null;
        order.FinishedAt = null;
        await db.SaveChangesAsync();
        hub.Forget(order.DeviceId, id);
        await transaction.CommitAsync();
        hub.Change(order.DeviceId);
        return Results.Ok(InstallOf(order, order.Game, hub));
    }

    private static async Task<IResult> Delete(
        Guid id, ClaimsPrincipal principal, ArchieveDb db, DeviceHub hub, TimeProvider time)
    {
        var device = await OwnOrders(db, principal, time).Where(o => o.Id == id)
            .Select(o => (Guid?)o.DeviceId).SingleOrDefaultAsync();
        if (device is null)
            return UnknownOrder();
        await db.InstallOrders.Where(o => o.Id == id).ExecuteDeleteAsync();
        hub.Forget(device.Value, id);
        hub.Change(device.Value);
        return Results.NoContent();
    }

    /// <summary>The PCs of the signed-in user whose session is still valid.</summary>
    private static IQueryable<Device> OwnDevices(ArchieveDb db, ClaimsPrincipal principal, TimeProvider time)
    {
        var user = SessionAuth.UserId(principal);
        var now = time.GetUtcNow().UtcDateTime;
        return db.Devices.Where(d => d.Session.UserId == user && d.Session.ExpiresAt > now);
    }

    private static IQueryable<InstallOrder> OwnOrders(ArchieveDb db, ClaimsPrincipal principal, TimeProvider time)
    {
        var user = SessionAuth.UserId(principal);
        var now = time.GetUtcNow().UtcDateTime;
        return db.InstallOrders.Where(o => o.Device.Session.UserId == user && o.Device.Session.ExpiresAt > now);
    }

    private static async Task ContactAsync(
        ArchieveDb db, DeviceHub hub, TimeProvider time, Guid device, DateTime stored)
    {
        hub.Contact(device);
        var now = time.GetUtcNow().UtcDateTime;
        if (now - stored >= SaveContactEvery)
            await db.Devices.Where(d => d.Id == device).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now));
    }

    private static async Task RemoveOldAsync(ArchieveDb db, DeviceHub hub, TimeProvider time)
    {
        var before = time.GetUtcNow().UtcDateTime - KeepFinished;
        var old = db.InstallOrders.Where(o => o.FinishedAt < before);
        var gone = await old.Select(o => new { o.DeviceId, o.Id }).ToListAsync();
        await old.ExecuteDeleteAsync();
        foreach (var order in gone)
            hub.Forget(order.DeviceId, order.Id);
    }

    private static Install InstallOf(InstallOrder order, Game game, DeviceHub hub)
    {
        var device = order.Device;
        var (done, total) = hub.ProgressOf(order.DeviceId, order.Id);
        return new Install(
            order.Id,
            new InstallDevice(device.Id, device.Name, hub.IsOnline(hub.LastSeen(device.Id, device.LastSeenAt))),
            new InstallGame(
                game.Id, game.Title, LibraryEndpoints.CoverAddress(game),
                LibraryEndpoints.PictureAddresses(game).FirstOrDefault()),
            order.Folder, order.State, done, total, order.Error, order.CreatedAt);
    }

    private static IResult UnknownDevice() => Problems.NotFound("Diesen PC gibt es nicht.");

    private static IResult UnknownOrder() => Problems.NotFound("Diesen Auftrag gibt es nicht mehr.");
}
