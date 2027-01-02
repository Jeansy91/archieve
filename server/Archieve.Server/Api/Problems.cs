namespace Archieve.Server.Api;

/// <summary>Errors whose text the UI shows to the user as it is.</summary>
public static class Problems
{
    public static IResult Invalid(string message) => Create(StatusCodes.Status400BadRequest, message);
    public static IResult Unauthorized(string message) => Create(StatusCodes.Status401Unauthorized, message);
    public static IResult Forbidden(string message) => Create(StatusCodes.Status403Forbidden, message);
    public static IResult NotFound(string message) => Create(StatusCodes.Status404NotFound, message);
    public static IResult Conflict(string message) => Create(StatusCodes.Status409Conflict, message);
    public static IResult Changed(string message) => Create(StatusCodes.Status412PreconditionFailed, message);
    public static IResult TooManyRequests(string message) => Create(StatusCodes.Status429TooManyRequests, message);

    /// <summary>A sign-in that still needs the second factor, marked so that clients ask for the code.</summary>
    public static IResult SecondFactor(int status, string message) => Results.Problem(
        detail: message, statusCode: status, extensions: new Dictionary<string, object?> { ["secondFactor"] = true });

    private static IResult Create(int status, string message) => Results.Problem(detail: message, statusCode: status);
}

public static class Validation
{
    public const int MinPassword = 10;
    private const int MaxPassword = 200;
    private const int MaxName = 40;

    public static IResult? Check(string? name, string? password)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length is 0 or > MaxName || trimmed.Any(char.IsControl))
            return Problems.Invalid($"Der Name muss 1 bis {MaxName} Zeichen lang sein.");
        return CheckPassword(password);
    }

    public static IResult? CheckPassword(string? password) =>
        (password?.Length ?? 0) is < MinPassword or > MaxPassword
            ? Problems.Invalid($"Das Passwort muss {MinPassword} bis {MaxPassword} Zeichen lang sein.")
            : null;
}
