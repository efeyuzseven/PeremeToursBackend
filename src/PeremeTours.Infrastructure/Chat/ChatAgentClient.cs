using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PeremeTours.Application.Chat;

namespace PeremeTours.Infrastructure.Chat;

public sealed class ChatAgentOptions
{
    public const string SectionName = "ChatAgent";

    public string BaseUrl { get; init; } = "https://ai.d1-tech.com";

    // The Pereme agent on the D1 AI platform.
    public string AgentId { get; init; } = string.Empty;

    // Secret: comes from Secrets Manager in production and is never sent to the browser.
    public string AgentKey { get; init; } = string.Empty;
}

public sealed partial class ChatAgentClient(
    HttpClient httpClient,
    IOptions<ChatAgentOptions> options,
    ILogger<ChatAgentClient> logger) : IChatAgentClient
{
    private const int DefaultRetryAfterSeconds = 2;
    private static readonly Action<ILogger, int, Exception?> LogRejected =
        LoggerMessage.Define<int>(LogLevel.Warning, new EventId(5201, nameof(LogRejected)),
            "The chat agent rejected a request. Status={Status}");
    private static readonly Action<ILogger, Exception?> LogUnavailable =
        LoggerMessage.Define(LogLevel.Warning, new EventId(5202, nameof(LogUnavailable)),
            "The chat agent request failed.");

    private readonly ChatAgentOptions _options = options.Value;

    public bool IsConfigured =>
        AgentIdPattern().IsMatch(_options.AgentId.Trim())
        && !string.IsNullOrWhiteSpace(_options.AgentKey)
        && Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    public async Task<ChatExecutionStart> StartAsync(string query, string? sessionId, CancellationToken cancellationToken)
    {
        // Same switches as the Dentur site: the agent answers from its own tools and keeps the conversation
        // of a session in memory, so follow-up questions work.
        var payload = new StartRequest(query, string.IsNullOrEmpty(sessionId) ? null : sessionId, 5, false, true, true);
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var (record, retryAfter) = await SendAsync(HttpMethod.Post, "async", content, cancellationToken);
        var executionId = Text(record, "execution_id", 128);
        var status = Text(record, "status", 32);
        var returnedSessionId = Text(record, "session_id", 128);
        if (executionId is null || !OpaqueIdPattern().IsMatch(executionId) || returnedSessionId is null
            || status is not (ChatExecutionStatus.Queued or ChatExecutionStatus.Running))
            throw new ChatAgentUnavailableException(502);
        return new ChatExecutionStart(executionId, status, returnedSessionId, retryAfter);
    }

    public async Task<ChatExecution> GetExecutionAsync(string executionId, CancellationToken cancellationToken)
    {
        if (!OpaqueIdPattern().IsMatch(executionId)) throw new ChatAgentUnavailableException(502);
        var (record, retryAfter) = await SendAsync(
            HttpMethod.Get, $"executions/{Uri.EscapeDataString(executionId)}", null, cancellationToken);
        var sessionId = Text(record, "session_id", 128);
        switch (Text(record, "status", 32))
        {
            case ChatExecutionStatus.Queued:
                return new ChatExecution(ChatExecutionStatus.Queued, retryAfter);
            case ChatExecutionStatus.Running:
                return new ChatExecution(ChatExecutionStatus.Running, retryAfter);
            case ChatExecutionStatus.Completed:
                // Only the answer is passed on; the agent's sources and tool calls stay on the platform.
                var answer = Text(record, "answer", 20_000);
                if (answer is null || sessionId is null) throw new ChatAgentUnavailableException(502);
                return new ChatExecution(ChatExecutionStatus.Completed, 0, answer, sessionId);
            case ChatExecutionStatus.Failed:
                return new ChatExecution(ChatExecutionStatus.Failed, 0, null, sessionId,
                    Text(record, "error_code", 80) ?? "INTERNAL_ERROR");
            default:
                throw new ChatAgentUnavailableException(502);
        }
    }

    private async Task<(JsonElement Record, int RetryAfter)> SendAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        if (!IsConfigured) throw new ChatAgentNotConfiguredException();
        using var request = new HttpRequestMessage(method,
            $"{_options.BaseUrl.TrimEnd('/')}/api/agent-run/query/{Uri.EscapeDataString(_options.AgentId.Trim())}/{path}")
        { Content = content };
        request.Headers.Add("Accept", "application/json");
        request.Headers.Add("X-Agent-Key", _options.AgentKey.Trim());
        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            var retryAfter = RetryAfter(response);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                LogRejected(logger, status, null);
                // A rejected key (401/403) is our configuration problem, not something to show the visitor.
                throw new ChatAgentUnavailableException(status == 429 ? 429 : status == 504 ? 504 : 502,
                    status == 429 ? retryAfter ?? 10 : null);
            }
            var record = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (record.ValueKind != JsonValueKind.Object) throw new ChatAgentUnavailableException(502);
            return (record, retryAfter ?? DefaultRetryAfterSeconds);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            LogUnavailable(logger, exception);
            throw new ChatAgentUnavailableException(exception is TaskCanceledException ? 504 : 502);
        }
    }

    // The agent says how long to wait before asking again; anything outside 1-10 seconds is ignored.
    private static int? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } delta && delta >= TimeSpan.FromSeconds(1) && delta <= TimeSpan.FromSeconds(10)
            ? (int)Math.Ceiling(delta.TotalSeconds)
            : null;

    private static string? Text(JsonElement record, string name, int maximumLength)
    {
        if (!record.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString()!.Trim();
        return text.Length == 0 ? null : text.Length <= maximumLength ? text : text[..maximumLength];
    }

    [GeneratedRegex("^[0-9a-fA-F-]{36}$")]
    private static partial Regex AgentIdPattern();

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex OpaqueIdPattern();

    private sealed record StartRequest(
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("session_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId,
        [property: JsonPropertyName("top_k")] int TopK,
        [property: JsonPropertyName("kb_search_enabled")] bool KbSearchEnabled,
        [property: JsonPropertyName("memory_enabled")] bool MemoryEnabled,
        [property: JsonPropertyName("reasoning_enabled")] bool ReasoningEnabled
    );
}
