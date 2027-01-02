using System.Security.Cryptography;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Auth;

public enum CodeResult { Accepted, Wrong, Locked }

/// <summary>The second factor of the sign-in: time-based codes and single-use recovery codes.</summary>
public class TwoFactor(ArchieveDb db, TwoFactorGuard guard, TimeProvider time, ILogger<TwoFactor> logger)
{
    private const int RecoveryCodeCount = 10;
    private const string RecoveryAlphabet = "abcdefghijklmnopqrstuvwxyz234567";

    public static string CreateSecret() => Totp.Encode(RandomNumberGenerator.GetBytes(Totp.SecretBytes));

    /// <summary>Checks a time-based or recovery code of an account that has two-factor sign-in, and uses it up.</summary>
    public async Task<CodeResult> UseAsync(User user, string? code)
    {
        var secret = user.TotpSecret!;
        var input = Normalize(code);
        if (input.Length != Totp.Digits || !input.All(char.IsAsciiDigit))
        {
            var hash = Tokens.Hash(input);
            var used = await db.RecoveryCodes.Where(c => c.UserId == user.Id && c.CodeHash == hash).ExecuteDeleteAsync();
            return used == 1 ? CodeResult.Accepted : CodeResult.Wrong;
        }

        if (!guard.TryTake(user.Id))
            return CodeResult.Locked;
        if (Totp.Match(Totp.DecodeSecret(secret)!, input, time.GetUtcNow()) is not { } step)
        {
            if (guard.IsLocked(user.Id))
                logger.LogWarning(
                    "Too many wrong codes for \"{Name}\". Whoever tried knows the password. If it was not the owner, it should be changed.",
                    user.Name);
            return CodeResult.Wrong;
        }
        // Only once: the step has to be later than the last one that was accepted.
        var changed = await db.Users
            .Where(u => u.Id == user.Id && u.TotpSecret == secret && (u.TotpLastStep == null || u.TotpLastStep < step))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpLastStep, step));
        if (changed != 1)
            return CodeResult.Wrong;
        guard.Clear(user.Id);
        return CodeResult.Accepted;
    }

    /// <summary>
    /// Turns two-factor sign-in on with a secret that the code proves the user has.
    /// </summary>
    /// <returns>The recovery codes, or null if it is on already.</returns>
    public async Task<string[]?> EnableAsync(Guid user, byte[] secret, long step)
    {
        var text = Totp.Encode(secret);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var changed = await db.Users.Where(u => u.Id == user && u.TotpSecret == null)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpSecret, text).SetProperty(u => u.TotpLastStep, step));
        if (changed != 1)
            return null;
        var codes = await ReplaceRecoveryCodesAsync(user);
        await transaction.CommitAsync();
        guard.Clear(user);
        return codes;
    }

    /// <summary>Must run inside a transaction.</summary>
    public async Task<string[]> ReplaceRecoveryCodesAsync(Guid user)
    {
        await db.RecoveryCodes.Where(c => c.UserId == user).ExecuteDeleteAsync();
        var codes = Enumerable.Range(0, RecoveryCodeCount)
            .Select(_ => RandomNumberGenerator.GetString(RecoveryAlphabet, 12)).ToArray();
        db.RecoveryCodes.AddRange(codes.Select(c => new RecoveryCode { UserId = user, CodeHash = Tokens.Hash(c) }));
        await db.SaveChangesAsync();
        return [.. codes.Select(c => $"{c[..4]}-{c[4..8]}-{c[8..]}")];
    }

    /// <summary>Turns it off. False if there is no such account.</summary>
    public static async Task<bool> RemoveAsync(ArchieveDb db, Guid user)
    {
        var changed = await db.Users.Where(u => u.Id == user).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.TotpSecret, (string?)null)
            .SetProperty(u => u.TotpLastStep, (long?)null));
        await db.RecoveryCodes.Where(c => c.UserId == user).ExecuteDeleteAsync();
        return changed == 1;
    }

    private static string Normalize(string? code) =>
        string.Concat((code ?? "").Where(c => c != '-' && !char.IsWhiteSpace(c))).ToLowerInvariant();
}
