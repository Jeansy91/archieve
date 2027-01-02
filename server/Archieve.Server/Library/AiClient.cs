using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Anthropic.Models.Models;

namespace Archieve.Server.Library;

/// <summary>
/// Talks to the providers: Claude through its official package, all others through the API of OpenAI,
/// which they understand too.
/// </summary>
public class AiClient(IHttpClientFactory clients, IHttpMessageHandlerFactory handlers, ILogger<AiClient> logger)
{
    public const string HttpName = "ai";

    /// <summary>With more patience, local models are slow.</summary>
    public const string LocalHttpName = "ai-local";

    /// <summary>No answer of a provider is larger.</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    // Thinking counts too.
    private const int MaxTokens = 32000;
    // Long enough for an answer of that size in one piece.
    private static readonly TimeSpan ClaudeTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Sends one request to the configured AI.</summary>
    /// <param name="careful">Worth more thought, if the model can be told so.</param>
    /// <returns>The answer, which should be JSON that fits the schema.</returns>
    /// <exception cref="WriterException"/>
    public Task<string> CompleteAsync(
        AiConfig config, string system, string user, JsonObject schema, bool careful, CancellationToken ct) =>
        SafelyAsync(config, () => config.Provider == AiSettings.Claude
            ? AskClaudeAsync(config, system, user, schema, careful ? Effort.High : Effort.Medium, ct)
            : AskOpenAiAsync(config, system, user, schema, ct), ct);

    /// <summary>The models the configured provider offers.</summary>
    /// <exception cref="WriterException"/>
    public Task<List<string>> ModelsAsync(AiConfig config, CancellationToken ct) =>
        SafelyAsync(config, () => config.Provider == AiSettings.Claude ? ClaudeModelsAsync(config, ct) : OpenAiModelsAsync(config, ct), ct);

    // Whatever happens, only our own message leaves this class: exceptions of others may quote the key.
    private async Task<T> SafelyAsync<T>(AiConfig config, Func<Task<T>> ask, CancellationToken ct)
    {
        try
        {
            return await ask();
        }
        catch (Exception e) when (e is not WriterException && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning("{Provider} did not answer: {Reason}.", config.Provider, e.GetType().Name);
            throw e is JsonException or AnthropicInvalidDataException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException
                ? new WriterException(WriterFailure.Content, "Der Anbieter hat unverständlich geantwortet.")
                : new WriterException(WriterFailure.Unavailable,
                    "Der Anbieter ist nicht erreichbar oder antwortet nicht. Prüfe die Adresse und ob der Dienst läuft.");
        }
    }

    private async Task<string> AskClaudeAsync(
        AiConfig config, string system, string user, JsonObject schema, Effort? effort, CancellationToken ct)
    {
        var (client, status) = Claude(config);
        var format = new JsonOutputFormat { Schema = schema.Deserialize<Dictionary<string, JsonElement>>()! };
        try
        {
            var response = await client.Messages.Create(new MessageCreateParams
            {
                Model = config.Model,
                MaxTokens = MaxTokens,
                System = system,
                Messages = [new UserMessageParam { Content = user }],
                OutputConfig = effort is { } level
                    ? new OutputConfig { Format = format, Effort = level }
                    : new OutputConfig { Format = format },
            }, ct);
            if (response.StopReason != "end_turn")
                throw Unfinished();
            // The last one: an earlier one can hold unfinished JSON.
            for (var i = response.Content.Count - 1; i >= 0; i--)
                if (response.Content[i].TryPickText(out var text))
                    return text.Text;
            throw Unfinished();
        }
        catch (AnthropicApiException e) when (effort is not null && e.StatusCode == HttpStatusCode.BadRequest
            && e.Message.Contains("effort", StringComparison.OrdinalIgnoreCase))
        {
            // Not every model knows it.
            return await AskClaudeAsync(config, system, user, schema, null, ct);
        }
        catch (AnthropicApiException e)
        {
            throw Failure(config, e.StatusCode, status.RetryAfter, e.Message);
        }
    }

    private async Task<List<string>> ClaudeModelsAsync(AiConfig config, CancellationToken ct)
    {
        var (client, status) = Claude(config);
        try
        {
            var page = await client.Models.List(new ModelListParams { Limit = 100 }, ct);
            var models = new List<string>();
            await foreach (var model in page.Paginate(ct))
                models.Add(model.ID);
            return models;
        }
        catch (AnthropicApiException e)
        {
            throw Failure(config, e.StatusCode, status.RetryAfter, e.Message);
        }
    }

    private (AnthropicClient, RetryAfterHandler) Claude(AiConfig config)
    {
        var status = new RetryAfterHandler(handlers.CreateHandler(HttpName));
        // Everything is set, so that nothing comes from the environment.
        return (new AnthropicClient
        {
            ApiKey = config.Key,
            AuthToken = null,
            BaseUrl = "https://api.anthropic.com",
            HttpClient = new HttpClient(status, disposeHandler: false) { Timeout = ClaudeTimeout },
            Timeout = ClaudeTimeout,
            // Pauses are the business of the WriterSchedule.
            MaxRetries = 0,
        }, status);
    }

    // The package does not tell how long to wait.
    private sealed class RetryAfterHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public TimeSpan? RetryAfter { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            RetryAfter = RetryAfterOf(response);
            // Here, because the package reads the answer itself, without the limit of the HttpClient.
            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, ct);
            return response;
        }
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response) =>
        response.Headers.RetryAfter is { } after ? after.Delta ?? after.Date - DateTimeOffset.UtcNow : null;

    private static string BaseOf(AiConfig config) => config.Provider switch
    {
        AiSettings.OpenAi => "https://api.openai.com/v1/",
        AiSettings.Gemini => "https://generativelanguage.googleapis.com/v1beta/openai/",
        _ => config.Address!,
    };

    private async Task<string> AskOpenAiAsync(AiConfig config, string system, string user, JsonObject schema, CancellationToken ct)
    {
        var format = new JsonObject
        {
            ["type"] = "json_schema",
            ["json_schema"] = new JsonObject { ["name"] = "game_texts", ["strict"] = true, ["schema"] = schema.DeepClone() },
        };
        var (status, retryAfter, body) = await SendAsync(config, "chat/completions", Chat(system, format), ct);
        // Not every local server knows the schema. Then the prompt has to do.
        if (config.Provider == AiSettings.Other && status == HttpStatusCode.BadRequest)
            (status, retryAfter, body) = await SendAsync(config, "chat/completions", Chat(
                $"{system}\n\nAnswer with one JSON object only, without anything around it, matching this JSON schema:\n{schema.ToJsonString()}",
                null), ct);
        if (!IsSuccess(status))
            throw Failure(config, status, retryAfter, body);

        using var document = JsonDocument.Parse(body);
        var choice = document.RootElement.GetProperty("choices")[0];
        var finish = choice.TryGetProperty("finish_reason", out var reason) ? reason.GetString() : null;
        var message = choice.GetProperty("message");
        if (finish is not (null or "stop") || message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String)
            throw Unfinished();
        return message.GetProperty("content").GetString() ?? throw Unfinished();

        JsonObject Chat(string instructions, JsonObject? responseFormat)
        {
            var chat = new JsonObject
            {
                ["model"] = config.Model,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = instructions },
                    new JsonObject { ["role"] = "user", ["content"] = user }),
            };
            if (responseFormat is not null)
                chat["response_format"] = responseFormat;
            return chat;
        }
    }

    private async Task<List<string>> OpenAiModelsAsync(AiConfig config, CancellationToken ct)
    {
        var (status, retryAfter, body) = await SendAsync(config, "models", null, ct);
        if (!IsSuccess(status))
            throw Failure(config, status, retryAfter, body);
        using var document = JsonDocument.Parse(body);
        // Gemini names them "models/…".
        return [.. document.RootElement.GetProperty("data").EnumerateArray()
            .Select(m => m.GetProperty("id").GetString()!)
            .Select(id => config.Provider == AiSettings.Gemini && id.StartsWith("models/", StringComparison.Ordinal) ? id[7..] : id)];
    }

    private async Task<(HttpStatusCode, TimeSpan?, string)> SendAsync(
        AiConfig config, string path, JsonObject? content, CancellationToken ct)
    {
        var http = clients.CreateClient(config.Provider == AiSettings.Other ? LocalHttpName : HttpName);
        using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, BaseOf(config) + path);
        if (config.Key is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Key);
        if (content is not null)
            request.Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        return (response.StatusCode, RetryAfterOf(response), await response.Content.ReadAsStringAsync(ct));
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and < 300;

    private static WriterException Unfinished() =>
        new(WriterFailure.Content, "Die KI hat keinen vollständigen Text geliefert.");

    // The body only helps to tell the cases apart. It is neither logged nor passed on.
    private WriterException Failure(AiConfig config, HttpStatusCode status, TimeSpan? retryAfter, string body)
    {
        var code = (int)status;
        logger.LogWarning("{Provider} answered {Status}.", config.Provider, code);
        var (failure, message) = code switch
        {
            429 => (WriterFailure.RateLimited, "Das Limit beim Anbieter ist erreicht. Archieve macht später von selbst weiter."),
            401 or 403 => (WriterFailure.Refused, WrongKey),
            // Gemini does not use 401 for this.
            400 when body.Contains("API key", StringComparison.OrdinalIgnoreCase)
                || body.Contains("API_KEY", StringComparison.Ordinal) => (WriterFailure.Refused, WrongKey),
            402 => (WriterFailure.Refused, "Beim Anbieter ist kein Guthaben mehr. Lade es auf oder wähle einen anderen Anbieter."),
            404 => (WriterFailure.Refused,
                "Der Anbieter kennt das Modell oder die Adresse nicht. Wähle ein anderes Modell oder prüfe die Adresse."),
            >= 300 and < 400 => (WriterFailure.Refused, "Die Adresse leitet weiter. Gib die Adresse an, die selbst antwortet."),
            408 or >= 500 => (WriterFailure.Unavailable, "Der Anbieter hat gerade Probleme. Archieve versucht es später wieder."),
            _ => (WriterFailure.Rejected, $"Der Anbieter lehnt die Anfrage ab (Fehler {code}). Prüfe Schlüssel und Modell."),
        };
        return new WriterException(failure, message, retryAfter);
    }

    private const string WrongKey = "Der Anbieter lehnt den Schlüssel ab. Prüfe, ob er stimmt und für das Modell gilt.";
}
