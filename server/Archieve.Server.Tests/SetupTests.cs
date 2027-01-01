using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Archieve.Server.Tests;

public partial class SetupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> SetupAsync(HttpClient client, string? token) =>
        client.PostAsJsonAsync("/api/setup", new RegisterRequest(token, "Jens", TestServer.Password), Ct);

    private static async Task<bool> SetupRequiredAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<Status>("/api/status", Ct))!.SetupRequired;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public async Task Setup_needs_the_token(string? token)
    {
        var logs = new Log();
        await using var server = new TestServer(logs: logs);
        var client = server.CreateClient();

        var response = await SetupAsync(client, token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Das Token stimmt nicht.", body);
        Assert.DoesNotContain(Assert.Single(logs.Tokens), body);
        Assert.True(await SetupRequiredAsync(client));
    }

    [Fact]
    public async Task The_token_from_the_log_works_once_even_with_spaces_and_in_upper_case()
    {
        var logs = new Log();
        await using var server = new TestServer(logs: logs);
        var client = server.CreateClient();
        var token = Assert.Single(logs.Tokens);
        Assert.Contains("http://<your-server>:8080/einrichten", logs.ToString());
        Assert.DoesNotContain(token, await client.GetStringAsync("/api/status", Ct));

        var response = await SetupAsync(client, $"  {token.ToUpperInvariant()} ");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(token, await response.Content.ReadAsStringAsync(Ct));

        Assert.Null(server.Services.GetRequiredService<SetupToken>().Value);
        Assert.Equal(HttpStatusCode.Conflict, (await SetupAsync(server.CreateClient(), token)).StatusCode);
        Assert.Equal(token, Assert.Single(logs.Tokens));
    }

    [Fact]
    public async Task Every_start_without_accounts_has_a_new_token()
    {
        var logs = new Log();
        await using var server = new TestServer(logs: logs);
        server.CreateClient();
        var old = Assert.Single(logs.Tokens);

        // A second start with the same data folder.
        await using var restarted = server.WithWebHostBuilder(_ => { });
        var client = restarted.CreateClient();
        Assert.Equal(2, logs.Tokens.Count);
        Assert.NotEqual(old, logs.Tokens[1]);
        Assert.Equal(HttpStatusCode.Forbidden, (await SetupAsync(client, old)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetupAsync(client, logs.Tokens[1])).StatusCode);
    }

    [Fact]
    public async Task A_start_with_accounts_has_no_token()
    {
        var logs = new Log();
        await using var server = new TestServer(logs: logs);
        await server.CreateAdminAsync();

        await using var restarted = server.WithWebHostBuilder(_ => { });
        var client = restarted.CreateClient();
        Assert.Single(logs.Tokens);
        Assert.Null(restarted.Services.GetRequiredService<SetupToken>().Value);
        var login = await client.PostAsJsonAsync("/api/login", new Credentials("Jens", TestServer.Password), Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task A_start_that_restores_a_backup_with_accounts_has_no_token()
    {
        await using var before = new TestServer();
        await before.CreateAdminAsync();
        before.Services.GetRequiredService<Backups>().Save();
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(before.Data, "backups"), "*.db"));

        var logs = new Log();
        await using var server = new TestServer(logs: logs);
        var folder = Directory.CreateDirectory(Path.Combine(server.Data, "backups")).FullName;
        File.Copy(backup, Path.Combine(folder, Path.GetFileName(backup)));
        await File.WriteAllTextAsync(Path.Combine(server.Data, "archieve.db"), new string('x', 5000), Ct);

        var client = server.CreateClient();
        Assert.Contains("restored", logs.ToString());
        Assert.Empty(logs.Tokens);
        Assert.False(await SetupRequiredAsync(client));
        var login = await client.PostAsJsonAsync("/api/login", new Credentials("Jens", TestServer.Password), Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task Guessing_the_token_is_blocked()
    {
        await using var server = new TestServer(attemptsPerMinute: 3);
        var client = server.CreateClient();
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Forbidden, (await SetupAsync(client, "geraten")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SetupAsync(client, "geraten")).StatusCode);
    }

    private sealed partial class Log : ILoggerProvider, ILogger
    {
        private readonly StringBuilder _text = new();

        /// <summary>The setup tokens, which stand on lines of their own.</summary>
        public List<string> Tokens => [.. TokenLine().Matches(ToString()).Select(m => m.Groups[1].Value)];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_text)
                _text.AppendLine(formatter(state, exception)).AppendLine(exception?.ToString());
        }

        public override string ToString()
        {
            lock (_text)
                return _text.ToString();
        }

        public void Dispose()
        {
        }

        [GeneratedRegex(@"^\s*([0-9a-f]{32})\s*$", RegexOptions.Multiline)]
        private static partial Regex TokenLine();
    }
}
