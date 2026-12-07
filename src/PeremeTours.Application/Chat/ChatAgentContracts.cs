namespace PeremeTours.Application.Chat;

// The site's chat window talks to the D1 AI agent ("Koçi") through this API, so the agent key never
// reaches the browser. A question starts a run on the agent; the answer is collected by asking for
// the run's state until it is finished, which keeps every HTTP request short.
public static class ChatExecutionStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

public sealed record ChatExecutionStart(
    string ExecutionId,
    string Status,
    string SessionId,
    int RetryAfterSeconds
);

// Answer and SessionId are set once the run is completed; ErrorCode when it failed.
public sealed record ChatExecution(
    string Status,
    int RetryAfterSeconds,
    string? Answer = null,
    string? SessionId = null,
    string? ErrorCode = null
);

public interface IChatAgentClient
{
    // False until the agent ID and key are set; the site hides the chat window meanwhile.
    bool IsConfigured { get; }

    Task<ChatExecutionStart> StartAsync(string query, string? sessionId, CancellationToken cancellationToken);

    Task<ChatExecution> GetExecutionAsync(string executionId, CancellationToken cancellationToken);
}

public sealed class ChatAgentNotConfiguredException : Exception;

// Status is the HTTP status to report for the failed agent call: 429 busy, 504 too slow, 502 otherwise.
public sealed class ChatAgentUnavailableException(int status, int? retryAfterSeconds = null) : Exception
{
    public int Status { get; } = status;

    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}
