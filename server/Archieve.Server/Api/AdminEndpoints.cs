using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

public record InviteInfo(Guid Id, DateTime CreatedAt, DateTime ExpiresAt);

/// <summary>The token is only returned here, once. Afterwards nobody can read it again.</summary>
public record NewInvite(Guid Id, string Token, DateTime ExpiresAt);

public record RoleChange(bool IsAdmin);

/// <summary>Users and invites, for admins only.</summary>
public static class AdminEndpoints
{
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromDays(7);

    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("/users", ListUsers);
        admin.MapPut("/users/{id:guid}/role", ChangeRole);
        admin.MapDelete("/users/{id:guid}", DeleteUser);
        admin.MapGet("/invites", ListInvites);
        admin.MapPost("/invites", CreateInvite);
        admin.MapDelete("/invites/{id:guid}", DeleteInvite);
    }

    private static async Task<List<UserInfo>> ListUsers(ArchieveDb db) =>
        [.. (await db.Users.OrderBy(u => u.NameKey).ToListAsync()).Select(UserInfo.From)];

    // Admins cannot demote or delete themselves, so the one doing it always remains.
    private static async Task<IResult> ChangeRole(Guid id, RoleChange body, ClaimsPrincipal principal, ArchieveDb db)
    {
        if (id == SessionAuth.UserId(principal))
            return Problems.Conflict("Du kannst deine eigene Rolle nicht ändern.");
        var changed = await db.Users.Where(u => u.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsAdmin, body.IsAdmin));
        return changed == 0 ? Problems.NotFound("Diesen Nutzer gibt es nicht mehr.") : Results.NoContent();
    }

    private static async Task<IResult> DeleteUser(Guid id, ClaimsPrincipal principal, WishList wishes)
    {
        if (id == SessionAuth.UserId(principal))
            return Problems.Conflict("Du kannst dich nicht selbst löschen.");
        // Through the wish list, which drops wishes that nobody wishes any more.
        return await wishes.DeleteUserAsync(id) ? Results.NoContent() : Problems.NotFound("Diesen Nutzer gibt es nicht mehr.");
    }

    private static async Task<List<InviteInfo>> ListInvites(ArchieveDb db, TimeProvider time)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return await db.Invites.Where(i => i.ExpiresAt > now).OrderByDescending(i => i.CreatedAt)
            .Select(i => new InviteInfo(i.Id, i.CreatedAt, i.ExpiresAt)).ToListAsync();
    }

    private static async Task<NewInvite> CreateInvite(ArchieveDb db, TimeProvider time)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await db.Invites.Where(i => i.ExpiresAt <= now).ExecuteDeleteAsync();

        var token = Tokens.Create();
        var invite = new Invite { TokenHash = Tokens.Hash(token), CreatedAt = now, ExpiresAt = now + InviteLifetime };
        db.Invites.Add(invite);
        await db.SaveChangesAsync();
        return new NewInvite(invite.Id, token, invite.ExpiresAt);
    }

    private static async Task<IResult> DeleteInvite(Guid id, ArchieveDb db)
    {
        await db.Invites.Where(i => i.Id == id).ExecuteDeleteAsync();
        return Results.NoContent();
    }
}
