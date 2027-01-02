using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

public class AiTests
{
    private const string Key = "sk-test-0123456789abcdef";
    private const string ClaudeHost = "api.anthropic.com";
    private const string OpenAiHost = "api.openai.com";
    private const string GeminiHost = "generativelanguage.googleapis.com";
    private const string LocalHost = "ollama.test";
    private const string Local = "http://ollama.test:11434/v1/";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static GameTexts Texts(
        string german = "Portal ist ein Rätsel, und die Kanone ist mit dir.",
        string english = "Portal is a puzzle and the cannon is with you.") => new(
        new("Denk mit Portalen!", german,
            [new("Die Kanone", "Sie ist das Herz der Sache.", [new("Portale:", "Zwei auf einmal, <b>und</b> das ist neu.")])],
            "Starte den Test."),
        new("Think with portals!", english,
            [new("The cannon", "It is the heart of the matter.", [new("Portals", "Two at a time, and that is new.")])],
            "Start the test."),
        "");

    private static string Answer(GameTexts? texts = null) =>
        JsonSerializer.Serialize(new { (texts ?? Texts()).German, (texts ?? Texts()).English }, JsonSerializerOptions.Web);

    // The answer of the check. Without weights it found nothing.
    private static string Review(GameTexts? texts, params string[] weights) => JsonSerializer.Serialize(new
    {
        problems = weights.Select(weight => new { language = "de", statement = "x", reason = "y", weight }),
        (texts ?? Texts()).German,
        (texts ?? Texts()).English,
    }, JsonSerializerOptions.Web);

    private const string Written = "**Denk mit Portalen!**";

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed record Request(HttpMethod Method, Uri Address, string? Authorization, JsonNode? Body)
    {
        public string System => Body?["system"]?.ToString() ?? Body?["messages"]?[0]?["content"]?.ToString() ?? "";
        public string User => Body!["messages"]!.AsArray()[^1]!["content"]!.ToString();
        public bool IsCheck => System.StartsWith("You check", StringComparison.Ordinal);
    }

    /// <summary>A provider that records what it gets. What it answers may be replaced while the test runs.</summary>
    private sealed class Provider
    {
        private readonly string _host;

        public List<Request> Requests { get; } = [];
        public Func<Request, HttpResponseMessage> Respond { get; set; }

        public Provider(FakeWeb web, string host, Func<Request, HttpResponseMessage>? respond = null)
        {
            _host = host;
            Respond = respond ?? Good;
            web.Services[host] = (message, body, _) =>
            {
                var request = new Request(message.Method, message.RequestUri!, message.Headers.Authorization?.ToString(),
                    body == "" ? null : JsonNode.Parse(body));
                lock (Requests)
                    Requests.Add(request);
                return Task.FromResult(Respond(request));
            };
        }

        /// <summary>Writes the usual text and finds nothing wrong with it.</summary>
        public HttpResponseMessage Good(Request request) => Reply(request.IsCheck ? Review(null) : Answer());

        public HttpResponseMessage Reply(string text) => _host == ClaudeHost ? Claude(text) : OpenAi(text);

        public static HttpResponseMessage OpenAi(string text) =>
            Json(new { choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = text } } } });

        public static HttpResponseMessage Claude(string text, string stop = "end_turn") => Json(new
        {
            id = "msg_1", type = "message", role = "assistant", model = "claude-sonnet-5-6", stop_reason = stop,
            content = new[] { new { type = "text", text } },
            usage = new { input_tokens = 1, output_tokens = 1 },
        });
    }

    private sealed class Log : ILoggerProvider, ILogger
    {
        private readonly StringBuilder _text = new();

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

        public void Dispose() { }
    }

    private static Task<HttpResponseMessage> PutAsync(
        HttpClient admin, string? provider, string? address = null, string? model = null, string? key = Key) =>
        admin.PutAsJsonAsync("/api/ai", new AiChange(provider, address, model, key), Ct);

    private static async Task<AiInfo> UseAsync(
        HttpClient admin, string provider, string? address = null, string? model = null, string? key = Key)
    {
        var response = await PutAsync(admin, provider, address, model, key);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AiInfo>(Ct))!;
    }

    private static async Task<AiInfo> InfoAsync(HttpClient admin) => (await admin.GetFromJsonAsync<AiInfo>("/api/ai", Ct))!;

    /// <summary>One step of the background, which may first have to finish a round.</summary>
    private static async Task<bool> WriteAsync(TestServer server) =>
        await Fetcher(server).WriteNextAsync(Ct) || await Fetcher(server).WriteNextAsync(Ct);

    private static async Task<(TestServer Server, HttpClient Admin, Guid Id)> StartAsync(FakeWeb web, Log? logs = null)
    {
        var server = new TestServer(web: web, logs: logs);
        var (admin, id) = await AddGameAsync(server);
        await LoadAsync(admin, id);
        return (server, admin, id);
    }

    // Long enough that a text needs sections.
    private static FakeWeb RichWeb()
    {
        var web = Web();
        web["store.steampowered.com/api/appdetails?l=german"] = Steam(
            "Rätsel mit Portalen.", string.Concat(Enumerable.Repeat("<p>Du löst mit 2 Portalen die Rätsel in diesem Labor.</p>", 15)));
        return web;
    }

    [Fact]
    public async Task Claude_writes_both_languages_and_checks_them()
    {
        var web = Web();
        var claude = new Provider(web, ClaudeHost);
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;

        var info = await UseAsync(admin, "claude");
        Assert.Equal(("claude", "claude-sonnet-5-6", null, true, 0, 1), (info.Provider, info.Model, info.Address, info.HasKey, info.Written, info.Waiting));
        Assert.True(await WriteAsync(server));

        Assert.Equal([false, true], claude.Requests.Select(r => r.IsCheck));
        foreach (var (request, effort) in claude.Requests.Zip(["medium", "high"]))
        {
            Assert.Equal(("https://api.anthropic.com/v1/messages", "Bearer " + Key), (request.Address.AbsoluteUri, request.Authorization));
            var body = request.Body!;
            Assert.Equal(("claude-sonnet-5-6", 32000), ((string)body["model"]!, (int)body["max_tokens"]!));
            Assert.Null(body["temperature"]);
            Assert.Null(body["thinking"]);
            Assert.Equal(effort, (string)body["output_config"]!["effort"]!);
            var format = body["output_config"]!["format"]!;
            Assert.Equal("json_schema", (string)format["type"]!);
            Assert.False((bool)format["schema"]!["additionalProperties"]!);
        }

        var writing = claude.Requests[0];
        Assert.StartsWith("You write game descriptions", writing.System);
        Assert.StartsWith("Title: Portal\n", writing.User);
        Assert.Contains("<source name=\"Steam\" language=\"de\">\nRätsel mit Portalen.", writing.User);
        Assert.Contains("- Eine Portalkanone", writing.User);
        Assert.Contains("<source name=\"Wikipedia\" language=\"en\">", writing.User);
        Assert.DoesNotContain("<p>", writing.User);
        Assert.DoesNotContain("<img", writing.User);
        var check = claude.Requests[1];
        Assert.StartsWith(writing.User, check.User);
        Assert.Contains("<text>\n{\"german\":{\"headline\":\"Denk mit Portalen!\"", check.User);
        var schema = check.Body!["output_config"]!["format"]!["schema"]!;
        Assert.Equal(["problems", "german", "english"], schema["required"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["error", "wording"],
            schema["properties"]!["problems"]!["items"]!["properties"]!["weight"]!["enum"]!.AsArray().Select(n => (string)n!));

        var page = await PageAsync(admin, id);
        Assert.Equal("claude-sonnet-5-6", page.DescriptionBy);
        Assert.Equal(
            Written + "\n\n**Portal** ist ein Rätsel, und die Kanone ist mit dir.\n\n## Die Kanone\n\nSie ist das Herz der Sache."
            + "\n\n- **Portale:** Zwei auf einmal, \\<b>und\\</b> das ist neu.\n\n**Starte den Test.**",
            page.Descriptions.De.Text);
        Assert.Contains("## The cannon", page.Descriptions.En.Text);
        info = await InfoAsync(admin);
        Assert.Equal((1, 0, null, null), (info.Written, info.Waiting, info.Problem, info.PausedUntil));
    }

    [Fact]
    public async Task A_Claude_model_without_effort_is_asked_without_it()
    {
        var web = Web();
        var claude = new Provider(web, ClaudeHost);
        claude.Respond = r => r.Body!["output_config"]!["effort"] is null
            ? claude.Good(r)
            : Json(new { type = "error", error = new { type = "invalid_request_error", message = "This model does not support the effort parameter." } },
                HttpStatusCode.BadRequest);
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "claude", model: "claude-old");

        Assert.True(await WriteAsync(server));
        Assert.Equal(4, claude.Requests.Count);
        Assert.Equal("claude-old", (await PageAsync(admin, id)).DescriptionBy);
    }

    [Theory]
    [InlineData("openai", null, "gpt-test", "https://api.openai.com/v1/chat/completions")]
    [InlineData("gemini", null, "gemini-3.8-flash", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    [InlineData("other", "http://ollama.test:11434/v1", "llama", "http://ollama.test:11434/v1/chat/completions")]
    public async Task The_others_are_asked_in_the_way_of_OpenAI(string provider, string? address, string model, string url)
    {
        var web = Web();
        var service = new Provider(web, new Uri(url).Host);
        service.Respond = r => service.Reply($"```json\n{(r.IsCheck ? Review(null) : Answer())}\n```");
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, provider, address, provider == "gemini" ? null : model);
        Assert.True(await WriteAsync(server));

        Assert.Equal(2, service.Requests.Count);
        foreach (var request in service.Requests)
        {
            Assert.Equal((url, "Bearer " + Key), (request.Address.AbsoluteUri, request.Authorization));
            var body = request.Body!.AsObject();
            Assert.Equal(["model", "messages", "response_format"], body.Select(p => p.Key));
            Assert.Equal(model, (string)body["model"]!);
            Assert.Equal(["system", "user"], body["messages"]!.AsArray().Select(m => (string)m!["role"]!));
            Assert.True((bool)body["response_format"]!["json_schema"]!["strict"]!);
        }
        var page = await PageAsync(admin, id);
        Assert.Equal(model, page.DescriptionBy);
        Assert.StartsWith(Written, page.Descriptions.De.Text);
    }

    [Fact]
    public async Task A_local_server_without_schemas_gets_the_schema_in_the_prompt_and_needs_no_key()
    {
        var web = Web();
        var service = new Provider(web, LocalHost);
        service.Respond = r => r.Body!["response_format"] is null ? service.Good(r) : Json("{}", HttpStatusCode.BadRequest);
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "other", Local, "llama", key: null);
        Assert.True(await WriteAsync(server));

        Assert.Equal(4, service.Requests.Count);
        Assert.All(service.Requests, r => Assert.Null(r.Authorization));
        Assert.Contains("additionalProperties", service.Requests[1].System);
        Assert.Equal("llama", (await PageAsync(admin, id)).DescriptionBy);
    }

    [Fact]
    public async Task Models_are_listed_with_the_stored_key_only_for_the_stored_provider()
    {
        var web = Web();
        var gemini = new Provider(web, GeminiHost, _ => Json(new { data = new[] { new { id = "models/gemini-3.8-flash" } } }));
        var claude = new Provider(web, ClaudeHost, _ => Json(new
        {
            data = new[] { new { type = "model", id = "claude-sonnet-5-6", display_name = "Sonnet", created_at = "2026-01-01T00:00:00Z" } },
            has_more = false, first_id = "claude-sonnet-5-6", last_id = "claude-sonnet-5-6",
        }));
        var local = new Provider(web, LocalHost, _ => Json(new { data = new[] { new { id = "llama" } } }));
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();

        Task<HttpResponseMessage> AskAsync(string provider, string? address = null, string? key = null) =>
            admin.PostAsJsonAsync("/api/ai/models", new AiChange(provider, address, null, key), Ct);
        async Task<List<string>> ModelsAsync(HttpResponseMessage response) =>
            (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<List<string>>(Ct))!;

        Assert.Equal(["gemini-3.8-flash"], await ModelsAsync(await AskAsync("gemini", key: Key)));
        Assert.Equal(["claude-sonnet-5-6"], await ModelsAsync(await AskAsync("claude", key: Key)));
        Assert.Equal("Bearer " + Key, claude.Requests.Single().Authorization);

        await UseAsync(admin, "gemini");
        await ModelsAsync(await AskAsync("gemini"));
        Assert.Equal("Bearer " + Key, gemini.Requests.Last().Authorization);
        // Elsewhere the stored key does not go.
        Assert.Equal(HttpStatusCode.BadRequest, (await AskAsync("claude")).StatusCode);
        Assert.Equal(["llama"], await ModelsAsync(await AskAsync("other", Local)));
        Assert.Null(local.Requests.Single().Authorization);

        gemini.Respond = _ => Json(new { error = new { message = "API key not valid: " + Key } }, HttpStatusCode.BadRequest);
        var refused = await AskAsync("gemini");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var text = await refused.Content.ReadFromJsonAsync<JsonNode>(Ct);
        Assert.Contains("lehnt den Schlüssel ab", (string)text!["detail"]!);
        Assert.DoesNotContain(Key, text.ToJsonString());
        local.Respond = _ => throw new HttpRequestException("down");
        Assert.Contains("nicht erreichbar", await (await AskAsync("other", Local)).Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task The_key_stays_in_its_file()
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost);
        var logs = new Log();
        var (server, admin, id) = await StartAsync(web, logs);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "gpt-test");
        // A provider that repeats the key in its errors, and one that puts it into the text.
        openAi.Respond = _ => Json(new { error = "Incorrect API key: " + Key }, HttpStatusCode.Unauthorized);
        Assert.True(await WriteAsync(server));
        openAi.Respond = _ => openAi.Reply(Answer(Texts(german: $"Portal ist mit dir und die {Key} ist das.")));
        await UseAsync(admin, "openai", model: "gpt-test", key: null);
        Assert.True(await WriteAsync(server));
        Assert.Null((await PageAsync(admin, id)).DescriptionBy);
        openAi.Respond = openAi.Good;
        Assert.True(await WriteAsync(server));
        Assert.Equal("gpt-test", (await PageAsync(admin, id)).DescriptionBy);

        var file = Path.Join(server.Data, "ai.json");
        Assert.Contains(Key, await File.ReadAllTextAsync(file, Ct));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.DoesNotContain(Key, await admin.GetStringAsync("/api/ai", Ct));
        Assert.DoesNotContain(Key, await File.ReadAllTextAsync(Path.Join(server.Games, "Portal", "game.nfo"), Ct));
        Assert.Contains("answered 401", logs.ToString());
        Assert.DoesNotContain(Key, logs.ToString());
        server.Services.GetRequiredService<Backups>().Save();
        Assert.NotEmpty(Directory.GetFiles(Path.Join(server.Data, "backups")));
        foreach (var other in Directory.EnumerateFiles(server.Data, "*", SearchOption.AllDirectories).Where(f => f != file))
        {
            FileStream stream;
            try
            {
                stream = new FileStream(other, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            catch (FileNotFoundException) when (other.EndsWith("-shm") || other.EndsWith("-wal"))
            {
                // SQLite removes these as soon as no connection is open, which can be right now.
                continue;
            }
            await using var _stream = stream;
            using var reader = new StreamReader(stream, Encoding.Latin1);
            Assert.DoesNotContain(Key, await reader.ReadToEndAsync(Ct));
        }
    }

    [Fact]
    public async Task A_key_never_goes_to_another_host()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        Assert.True((await UseAsync(admin, "other", Local, "llama")).HasKey);
        // The same address written differently.
        var info = await UseAsync(admin, "other", "http://ollama.test:11434/v1", "qwen", key: null);
        Assert.Equal((true, Local, "qwen"), (info.HasKey, info.Address, info.Model));
        Assert.False((await UseAsync(admin, "other", "http://elsewhere.test/v1/", "qwen", key: null)).HasKey);

        await UseAsync(admin, "openai", model: "gpt-test");
        info = await UseAsync(admin, "gemini", key: null);
        Assert.False(info.HasKey);
        Assert.Contains("Schlüssel", info.Problem);
        Assert.False(server.Services.GetRequiredService<IDescriptionWriter>().IsConfigured);

        await UseAsync(admin, "claude");
        Assert.True(server.Services.GetRequiredService<IDescriptionWriter>().IsConfigured);
        var response = await PutAsync(admin, null);
        info = (await response.Content.ReadFromJsonAsync<AiInfo>(Ct))!;
        Assert.Equal((null, false, ""), (info.Provider, info.HasKey, info.Model));
        Assert.DoesNotContain(Key, await File.ReadAllTextAsync(Path.Join(server.Data, "ai.json"), Ct));

        foreach (var (provider, address, key) in new (string, string?, string?)[]
        {
            ("grok", null, Key), ("other", null, Key), ("other", "ftp://x/", Key), ("other", "http://user:pw@x/", Key),
            ("other", "http://x/?a=1", Key), ("other", "http://x/#a", Key), ("openai", null, "zwei\nZeilen"),
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, provider, address, "m", key)).StatusCode);
    }

    [Fact]
    public async Task Only_admins_may_use_the_AI_settings()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        foreach (var (client, status) in new[] { (member, HttpStatusCode.Forbidden), (server.CreateClient(), HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(status, (await client.GetAsync("/api/ai", Ct)).StatusCode);
            Assert.Equal(status, (await PutAsync(client, "claude")).StatusCode);
            Assert.Equal(status, (await client.PostAsJsonAsync("/api/ai/models", new AiChange("claude", null, null, Key), Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsync($"/api/games/{Guid.NewGuid()}/description/rewrite", null, Ct)).StatusCode);
            Assert.Equal(status, (await client.GetAsync($"/api/games/{Guid.NewGuid()}/description/rewrite", Ct)).StatusCode);
        }
        var unknown = await admin.GetAsync($"/api/games/{Guid.NewGuid()}/description/rewrite", Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var nothing = await admin.PostAsync($"/api/games/{Guid.NewGuid()}/description/rewrite", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, nothing.StatusCode);
    }

    private static async Task<WritingStatus> StatusAsync(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<WritingStatus>($"/api/games/{id}/description/rewrite", Ct))!;

    private static async Task RewriteAsync(HttpClient admin, Guid id) =>
        (await admin.PostAsync($"/api/games/{id}/description/rewrite", null, Ct)).EnsureSuccessStatusCode();

    [Fact]
    public async Task A_requested_text_is_followed_until_it_is_there()
    {
        var web = Web();
        new Provider(web, OpenAiHost);
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "first");
        Assert.Equal(new WritingStatus("idle"), await StatusAsync(admin, id));
        Assert.True(await WriteAsync(server));

        await UseAsync(admin, "openai", model: "second", key: null);
        await RewriteAsync(admin, id);
        Assert.Equal(new WritingStatus("writing"), await StatusAsync(admin, id));
        Assert.True(await WriteAsync(server));
        Assert.Equal(new WritingStatus("idle"), await StatusAsync(admin, id));
        Assert.Equal("second", (await PageAsync(admin, id)).DescriptionBy);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 10)]
    public async Task A_requested_text_waits_through_a_pause(HttpStatusCode status, int minutes)
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost, _ => Json("{}", status));
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "m");
        await RewriteAsync(admin, id);
        Assert.True(await WriteAsync(server));

        var paused = await StatusAsync(admin, id);
        Assert.Equal(("paused", server.Clock.GetUtcNow() + TimeSpan.FromMinutes(minutes)), (paused.State, paused.PausedUntil));
        Assert.Equal((await InfoAsync(admin)).Problem, paused.Problem);
        Assert.NotNull(paused.Problem);

        openAi.Respond = openAi.Good;
        server.Clock.Advance(TimeSpan.FromMinutes(minutes));
        Assert.Equal(new WritingStatus("writing"), await StatusAsync(admin, id));
        Assert.True(await WriteAsync(server));
        Assert.Equal(new WritingStatus("idle"), await StatusAsync(admin, id));
    }

    [Fact]
    public async Task A_requested_text_fails_after_three_unusable_answers()
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost);
        openAi.Respond = _ => openAi.Reply("kein JSON");
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "m");
        await RewriteAsync(admin, id);

        Assert.True(await WriteAsync(server));
        Assert.Equal(new WritingStatus("writing"), await StatusAsync(admin, id));
        for (var i = 0; i < 5; i++)
            await Fetcher(server).WriteNextAsync(Ct);
        Assert.Equal(new WritingStatus("failed", "Die KI hat keinen brauchbaren Text geliefert."), await StatusAsync(admin, id));

        await RewriteAsync(admin, id);
        Assert.Equal(new WritingStatus("writing"), await StatusAsync(admin, id));
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var paths = new List<string>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(stop.Token);
                var stream = connection.GetStream();
                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer, stop.Token);
                lock (paths)
                    paths.Add(Encoding.ASCII.GetString(buffer, 0, read).Split(' ')[1]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{port}/elsewhere\r\n"
                    + "Content-Length: 0\r\nConnection: close\r\n\r\n"), stop.Token);
            }
        }, Ct);
        await using var server = new TestServer(network: true);
        var admin = await server.CreateAdminAsync();

        var response = await admin.PostAsJsonAsync(
            "/api/ai/models", new AiChange("other", $"http://127.0.0.1:{port}/v1/", null, Key), Ct);
        Assert.Contains("leitet weiter", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(["/v1/models"], paths);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serving);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("openai")]
    public async Task After_too_many_requests_the_writer_pauses_and_goes_on(string name)
    {
        var web = Web();
        var service = new Provider(web, name == "claude" ? ClaudeHost : OpenAiHost);
        var retryAfter = TimeSpan.Zero;
        service.Respond = _ =>
        {
            var response = Json(new { type = "error", error = new { type = "rate_limit_error", message = "slow down" } },
                HttpStatusCode.TooManyRequests);
            if (retryAfter > TimeSpan.Zero)
                response.Headers.RetryAfter = new(retryAfter);
            return response;
        };
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, name, model: "m");

        async Task PausedForAsync(TimeSpan wait)
        {
            var before = service.Requests.Count;
            Assert.True(await WriteAsync(server));
            Assert.Equal(before + 1, service.Requests.Count);
            Assert.Equal(server.Clock.GetUtcNow() + wait, (await InfoAsync(admin)).PausedUntil);
            server.Clock.Advance(wait - TimeSpan.FromSeconds(1));
            Assert.False(await WriteAsync(server));
            server.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        // Without counting the game as tried.
        foreach (var minutes in new[] { 1, 10, 60, 180, 180 })
            await PausedForAsync(TimeSpan.FromMinutes(minutes));
        retryAfter = TimeSpan.FromSeconds(30);
        await PausedForAsync(retryAfter);
        service.Respond = service.Good;
        Assert.True(await WriteAsync(server));
        Assert.Equal("m", (await PageAsync(admin, id)).DescriptionBy);
        var info = await InfoAsync(admin);
        Assert.Equal((null, null), (info.PausedUntil, info.Problem));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 10)]
    public async Task Nothing_unchecked_is_stored_and_the_text_waits_for_the_check(HttpStatusCode status, int minutes)
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost);
        openAi.Respond = r => r.IsCheck ? Json("{}", status) : openAi.Good(r);
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        var before = (await PageAsync(admin, id)).Descriptions;
        await UseAsync(admin, "openai", model: "m");

        Assert.True(await WriteAsync(server));
        var page = await PageAsync(admin, id);
        Assert.Equal((before, null), (page.Descriptions, page.DescriptionBy));
        Assert.Equal(server.Clock.GetUtcNow() + TimeSpan.FromMinutes(minutes), (await InfoAsync(admin)).PausedUntil);

        openAi.Respond = openAi.Good;
        server.Clock.Advance(TimeSpan.FromMinutes(minutes));
        Assert.True(await WriteAsync(server));
        Assert.Equal("m", (await PageAsync(admin, id)).DescriptionBy);
        // Written once.
        Assert.Equal([false, true, true], openAi.Requests.Select(r => r.IsCheck));
    }

    [Fact]
    public async Task A_refused_key_pauses_the_writer_until_the_settings_change()
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost, _ => Json("{}", HttpStatusCode.Unauthorized));
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "m");

        Assert.True(await WriteAsync(server));
        var info = await InfoAsync(admin);
        Assert.Contains("lehnt den Schlüssel ab", info.Problem);
        Assert.Equal(server.Clock.GetUtcNow() + TimeSpan.FromHours(6), info.PausedUntil);
        Assert.False(await WriteAsync(server));

        openAi.Respond = openAi.Good;
        await UseAsync(admin, "openai", model: "m", key: "neu-0123456789");
        Assert.Null((await InfoAsync(admin)).Problem);
        Assert.True(await WriteAsync(server));
        Assert.Equal("m", (await PageAsync(admin, id)).DescriptionBy);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("something else")]
    public async Task An_error_is_repaired_and_checked_again(string weight)
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost);
        var repaired = Texts(german: "Portal ist ein Rätsel mit dir und der Kanone.");
        var checks = 0;
        openAi.Respond = r => openAi.Reply(!r.IsCheck ? Answer()
            : ++checks == 1 ? Review(repaired, "wording", weight) : Review(repaired));
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "m");

        Assert.True(await WriteAsync(server));
        Assert.Equal([false, true, true], openAi.Requests.Select(r => r.IsCheck));
        Assert.Contains("mit dir und der Kanone", openAi.Requests[2].User);
        Assert.Contains("mit dir und der Kanone", (await PageAsync(admin, id)).Descriptions.De.Text);
    }

    [Fact]
    public async Task Wording_alone_is_repaired_without_another_check()
    {
        var web = RichWeb();
        var openAi = new Provider(web, OpenAiHost);
        var repaired = Texts(german: "Portal ist ein Rätsel mit dir und der Kanone.");
        // What the repair may leave: only the introduction.
        repaired = repaired with { German = repaired.German! with { Sections = [] } };
        openAi.Respond = r => openAi.Reply(r.IsCheck ? Review(repaired, "wording", "wording") : Answer());
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "m");

        Assert.True(await WriteAsync(server));
        Assert.Equal(2, openAi.Requests.Count);
        var german = (await PageAsync(admin, id)).Descriptions.De.Text!;
        Assert.Contains("mit dir und der Kanone", german);
        Assert.DoesNotContain("##", german);
    }

    [Fact]
    public async Task A_text_that_never_gets_clean_is_not_stored()
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost);
        openAi.Respond = r => openAi.Reply(r.IsCheck ? Review(null, "error") : Answer());
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        var before = (await PageAsync(admin, id)).Descriptions;
        await UseAsync(admin, "openai", model: "m");

        Assert.True(await WriteAsync(server));
        Assert.Equal((1, 5), (openAi.Requests.Count(r => !r.IsCheck), openAi.Requests.Count(r => r.IsCheck)));
        var page = await PageAsync(admin, id);
        Assert.Equal((before, null), (page.Descriptions, page.DescriptionBy));
        Assert.Null((await InfoAsync(admin)).PausedUntil);
    }

    [Theory]
    [InlineData("Portal ist mit dir und die 7 ist das.", false)]
    [InlineData("Portal ist mit dir und die 150 ist das.", false)]
    [InlineData("Portal ist mit dir und die 1.000 ist das.", true)]
    [InlineData("Portal ist mit dir und die 1500 ist das.", true)]
    [InlineData("Portal ist mit dir und die 2,5 ist das.", true)]
    public async Task Numbers_must_come_from_the_sources(string intro, bool accepted)
    {
        var web = Web();
        web["store.steampowered.com/api/appdetails?l=german"] = Steam("Rätsel mit 1,000 Portalen, 1500 Räumen und 2.5 Kanonen.", "");
        var openAi = new Provider(web, OpenAiHost);
        openAi.Respond = r => openAi.Reply(r.IsCheck ? Review(Texts(german: intro)) : Answer(Texts(german: intro)));
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "m");

        Assert.True(await WriteAsync(server));
        Assert.Equal(accepted ? "m" : null, (await PageAsync(admin, id)).DescriptionBy);
        Assert.Equal(accepted ? 2 : 1, openAi.Requests.Count);
    }

    public static TheoryData<string, string> Nonsense => new()
    {
        { "claude", "kein JSON" },
        { "openai", "kein JSON" },
        { "openai", """{"german":null,"english":null}""" },
        { "openai", Answer(Texts() with { German = Texts().German! with { Sections = [] } }) },
        { "openai", Answer(Texts() with { German = Texts().English }) },
        { "openai", Answer(Texts() with { English = Texts().German }) },
        { "openai", Answer(Texts(german: "Das ist mit dir " + new string('x', 3000))) },
        { "claude", "refusal" },
        { "claude", "max_tokens" },
    };

    [Theory]
    [MemberData(nameof(Nonsense))]
    public async Task Unusable_answers_keep_the_cleaned_text_and_are_tried_three_times(string name, string answer)
    {
        var web = RichWeb();
        var service = new Provider(web, name == "claude" ? ClaudeHost : OpenAiHost);
        service.Respond = answer is "refusal" or "max_tokens"
            ? _ => Provider.Claude(Answer(), answer)
            : _ => service.Reply(answer);
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        var before = (await PageAsync(admin, id)).Descriptions;
        await UseAsync(admin, name, model: "m");

        for (var i = 0; i < 6; i++)
            await Fetcher(server).WriteNextAsync(Ct);
        Assert.Equal(3, service.Requests.Count);
        var page = await PageAsync(admin, id);
        Assert.Equal((before, null), (page.Descriptions, page.DescriptionBy));
        Assert.Null((await InfoAsync(admin)).PausedUntil);

        // Asked for again.
        service.Respond = service.Good;
        (await admin.PostAsync($"/api/games/{id}/description/rewrite", null, Ct)).EnsureSuccessStatusCode();
        Assert.True(await WriteAsync(server));
        Assert.Equal("m", (await PageAsync(admin, id)).DescriptionBy);
    }

    [Fact]
    public async Task Writing_again_keeps_own_texts_and_the_old_one_until_the_new_one_is_there()
    {
        var web = Web();
        var openAi = new Provider(web, OpenAiHost);
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, "openai", model: "first");
        Assert.True(await WriteAsync(server));
        (await admin.PutAsJsonAsync($"/api/games/{id}/description", new DescriptionChange("Mein Text", "de"), Ct))
            .EnsureSuccessStatusCode();
        var old = (await PageAsync(admin, id)).Descriptions.En.Text;

        await UseAsync(admin, "openai", model: "second", key: null);
        openAi.Respond = _ => Json("{}", HttpStatusCode.ServiceUnavailable);
        var response = await admin.PostAsync($"/api/games/{id}/description/rewrite", null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, (await InfoAsync(admin)).Waiting);
        Assert.True(await WriteAsync(server));
        var page = await PageAsync(admin, id);
        Assert.Equal((old, "first"), (page.Descriptions.En.Text, page.DescriptionBy));

        server.Clock.Advance(TimeSpan.FromMinutes(10));
        var better = Texts(english: "Portal is new and it is the best of the puzzles.");
        openAi.Respond = r => openAi.Reply(r.IsCheck ? Review(better) : Answer(better));
        Assert.True(await WriteAsync(server));
        page = await PageAsync(admin, id);
        Assert.Equal(("second", new DescriptionText("Mein Text", true)), (page.DescriptionBy, page.Descriptions.De));
        Assert.Contains("Portal** is new", page.Descriptions.En.Text);
        Assert.False(await WriteAsync(server));
        Assert.Equal(0, (await InfoAsync(admin)).Waiting);
    }

    [Fact]
    public async Task Other_games_get_their_details_while_the_writer_is_busy()
    {
        var web = Web();
        var asked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        web.Services[OpenAiHost] = async (_, body, ct) =>
        {
            asked.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Provider.OpenAi(body.Contains("You check", StringComparison.Ordinal) ? Review(null) : Answer());
        };
        var (server, admin, _) = await StartAsync(web);
        await using var disposed = server;
        await UseAsync(admin, "openai", model: "m");

        var writing = Fetcher(server).WriteNextAsync(Ct);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Directory.CreateDirectory(Path.Join(server.Games, "Quake"));
        await ScanAsync(admin);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        var quake = (await TestServer.AllGamesAsync(admin)).Games.Single(g => g.Title == "Quake");
        await LoadAsync(admin, quake.Id).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.False(writing.IsCompleted);

        release.SetResult();
        Assert.True(await writing);
    }

    [Fact]
    public async Task A_source_that_keeps_failing_does_not_stop_the_writer_for_good()
    {
        var web = Web();
        web.Failures["api.gog.com"] = HttpStatusCode.ServiceUnavailable;
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server);
        await LoadAsync(admin, id);

        for (var i = 0; i < 4 && writer.Calls.Count == 0; i++)
        {
            server.Clock.Advance(SourcePauses.Length);
            await WriteAsync(server);
        }
        Assert.Single(writer.Calls);
        Assert.Equal("Testmodell", (await PageAsync(admin, id)).DescriptionBy);
        Assert.Equal("Testmodell", (string?)XDocument.Load(Path.Join(server.Games, "Portal", "game.nfo")).Root!.Element("descriptionby"));
    }

    [Theory]
    [InlineData("Portal", "2007-10-10", true)]
    [InlineData("Portal", "2008-01-01", true)]
    [InlineData("Portal", "2022-12-08", false)]
    [InlineData("Portal Reloaded", "2007-10-10", false)]
    public async Task Another_game_at_GOG_is_not_material(string name, string released, bool used)
    {
        var web = Web();
        web["catalog.gog.com/v1/catalog"] = $$"""{"products":[{"id":"9","title":"{{name}}","releaseDate":"{{released}}"}]}""";
        foreach (var (locale, text) in new[] { ("de-DE", "Der Text von GOG."), ("en-US", "The text of GOG.") })
            web[$"api.gog.com/products/9?locale={locale}"] =
                $$$"""{"title":"{{{name}}}","release_date":"{{{released}}}","slug":"portal","description":{"full":"<p>{{{text}}}</p>"}}""";
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server, "Portal (2007)");
        await LoadAsync(admin, id);

        // Asked for by its number the second time.
        for (var round = 0; round < 2; round++)
        {
            Assert.True(await WriteAsync(server));
            Assert.Equal(used, writer.Calls[^1].Sources.Any(s => s.Source == "gog:9"));
            (await admin.PostAsync($"/api/games/{id}/description/rewrite", null, Ct)).EnsureSuccessStatusCode();
        }
    }

    [Theory]
    // What the old code made of Steam's and GOG's answers.
    [InlineData("Rätsel mit Portalen.", false)]
    [InlineData("  Rätsel mit \n Portalen. ", false)]
    [InlineData("Kurz", false)]
    [InlineData("Rätsel mit Portalen. Mein Zusatz.", true)]
    public async Task An_old_text_that_was_edited_by_hand_becomes_an_own_one(string stored, bool isOwn)
    {
        var web = Web();
        web["store.steampowered.com/api/appdetails?l=german"] = Steam("Rätsel mit Portalen.", "<p>Neuer langer Text.</p>");
        web.Failures["de.wikipedia.org"] = HttpStatusCode.ServiceUnavailable;
        await using var server = new TestServer(web: web);
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Portal")).FullName;
        await File.WriteAllTextAsync(Path.Join(folder, "game.nfo"),
            $"<game><source>steam:400</source><description>{stored}</description></game>", Ct);
        var (admin, id) = await AddGameAsync(server);

        // With a source missing nothing is decided yet.
        var page = await LoadAsync(admin, id);
        Assert.Equal(new DescriptionText(stored.Trim(), false), page.Descriptions.De);

        web.Failures.Clear();
        server.Clock.Advance(SourcePauses.Length);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        page = await PageAsync(admin, id);
        const string cleaned = "Rätsel mit Portalen.\n\nNeuer langer Text.";
        Assert.Equal(new DescriptionText(isOwn ? stored : cleaned, isOwn), page.Descriptions.De);
        if (isOwn)
        {
            (await admin.PutAsJsonAsync($"/api/games/{id}/description", new DescriptionChange(null, "de"), Ct)).EnsureSuccessStatusCode();
            Assert.Equal(cleaned, (await PageAsync(admin, id)).Description);
        }
    }

    // Writes one text, without a game around it.
    private static async Task<GameTexts?> WriteDirectlyAsync(string title, string intro, string key = Key)
    {
        var web = new FakeWeb();
        var openAi = new Provider(web, OpenAiHost);
        openAi.Respond = r => openAi.Reply(r.IsCheck ? Review(Texts(german: intro)) : Answer(Texts(german: intro)));
        await using var server = new TestServer(web: web);
        await UseAsync(await server.CreateAdminAsync(), "openai", model: "m", key: key);
        return await server.Services.GetRequiredService<IDescriptionWriter>().WriteAsync(
            title, null, [new SourceText("steam:400", "de", "Ein Rätsel.", null)], Ct);
    }

    [Theory]
    [InlineData("Portal", "Portal ist mit dir, z.B. in S.T.A.L.K.E.R. und das ist das Ende.Der Rest.", true)]
    [InlineData("Portal.io", "Portal.io ist mit dir und das ist gut.", true)]
    [InlineData("Portal.io", "Portal.io ist mit dir und das ist auf www.portal.io gut.", false)]
    [InlineData("Portal", "Portal ist mit dir und die Seite https://beispiel ist das.", false)]
    [InlineData("Portal", "Portal ist mit dir und www.beispiel ist das.", false)]
    [InlineData("Portal", "Portal ist mit dir und Beispiel.de ist das.", false)]
    [InlineData("Portal", "Portal ist mit dir und beispiel.com ist das.", false)]
    [InlineData("Portal", "Portal ist mit dir und seite.example/pfad ist das.", false)]
    [InlineData("Portal", "Portal ist mit dir und post@beispiel.example ist das.", false)]
    public async Task A_text_with_an_address_is_not_taken(string title, string intro, bool accepted)
    {
        if (accepted)
            Assert.NotNull(await WriteDirectlyAsync(title, intro));
        else
            Assert.Equal(WriterFailure.Content, (await Assert.ThrowsAsync<WriterException>(() => WriteDirectlyAsync(title, intro))).Failure);
    }

    [Fact]
    public async Task The_key_is_found_in_a_text_also_if_JSON_would_escape_it()
    {
        const string key = "sk-\"quoted\\-0123456789";
        var failure = await Assert.ThrowsAsync<WriterException>(
            () => WriteDirectlyAsync("Portal", $"Portal ist mit dir und die {key} ist das.", key));
        Assert.Equal(WriterFailure.Content, failure.Failure);
        Assert.DoesNotContain(key, failure.Message);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("openai")]
    public async Task An_answer_that_is_too_large_is_not_read(string name)
    {
        var web = Web();
        var service = new Provider(web, name == "claude" ? ClaudeHost : OpenAiHost);
        service.Respond = _ => service.Reply(Answer() + new string(' ', AiClient.MaxResponseBytes));
        var (server, admin, id) = await StartAsync(web);
        await using var _ = server;
        await UseAsync(admin, name, model: "m");

        Assert.True(await WriteAsync(server));
        Assert.Null((await PageAsync(admin, id)).DescriptionBy);
        Assert.Equal(server.Clock.GetUtcNow() + TimeSpan.FromMinutes(10), (await InfoAsync(admin)).PausedUntil);
    }

    [Fact]
    public void Descriptions_have_one_layout()
    {
        var text = new GameText("Kopf <i>", "Portal ist da.\n\nPortal bleibt.",
        [
            new("", "Nur ein Satz.", []),
            new("Leer", " ", [new(" ", "")]),
            new("Punkte", "", [new("Eins:", "Text [x](y)"), new("Zwei :", ""), new("", "Ohne Wort")]),
        ], "");
        Assert.Equal(
            "**Kopf \\<i>**\n\n**Portal** ist da.\n\nPortal bleibt.\n\nNur ein Satz.\n\n## Punkte\n\n"
            + "- **Eins:** Text \\[x\\](y)\n- **Zwei**\n- Ohne Wort",
            DescriptionMarkdown.Render(text, "Portal"));
        Assert.Equal("Portals sind toll.", DescriptionMarkdown.Render(new("", "Portals sind toll.", [], ""), "Portal"));
        Assert.Null(DescriptionMarkdown.Render(new(" ", "", [], ""), "Portal"));
    }

    [Fact]
    public async Task The_writer_gets_the_whole_article_without_what_says_nothing_about_the_game()
    {
        var web = Web();
        web["de.wikipedia.org/w/api.php?titles=Portal (Computerspiel)"] = JsonSerializer.Serialize(new
        {
            query = new
            {
                pages = new[]
                {
                    new
                    {
                        extract = "Die Einleitung.\n\n== Handlung ==\nChell <wacht> auf.\n== Entwicklung ==\nBüro.\n=== Team ===\nLeute."
                            + "\n== Spielprinzip ==\nZwei Portale.\n== Rezeption ==\nNote.\n== Weblinks ==\nSeite.\n",
                    },
                },
            },
        });
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server);
        await LoadAsync(admin, id);
        Assert.True(await WriteAsync(server));

        var article = Assert.Single(writer.Calls).Sources.Single(s => s.Language == "de" && s.Source.StartsWith("wikipedia", StringComparison.Ordinal));
        Assert.Equal("Die Einleitung.\nHandlung\nChell <wacht> auf.\nSpielprinzip\nZwei Portale.", StoreText.Plain(article));
        Assert.Equal("Die Einleitung.", StoreText.Fallback([article], "de"));

        var huge = string.Concat(Enumerable.Repeat("<p>" + new string('a', 999) + "</p>", 20));
        Assert.Equal(12 * 1000 - 1, StoreText.Plain(new SourceText("steam:1", "de", null, huge)).Length);
    }
}
