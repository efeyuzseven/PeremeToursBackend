using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using PeremeTours.Application.Chat;

namespace PeremeTours.Api.Controllers;

// The site's chat window ("Koçi"). A question starts a run on the AI agent and returns at once; the
// window then asks for the run's state every few seconds until the answer is ready.
[ApiController]
[AllowAnonymous]
[Route("api/v1/chat")]
public sealed partial class ChatController(IChatAgentClient agent, IConfiguration configuration) : ControllerBase
{
    private const int MaximumQueryLength = 2000;

    // The site shows the chat window only while this says it is enabled.
    [HttpGet("status")]
    public ActionResult<ChatStatusResponse> Status()
    {
        Response.Headers.CacheControl = "public,max-age=300";
        return Ok(new ChatStatusResponse(agent.IsConfigured));
    }

    [HttpPost("query")]
    [EnableRateLimiting("chat-message")]
    [RequestSizeLimit(8 * 1024)]
    public async Task<ActionResult<ChatStartResponse>> Start(ChatQueryRequest request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsFromTheSite()) return Problem(statusCode: 403, title: "CHAT_ORIGIN_NOT_ALLOWED");
        var query = request.Query?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > MaximumQueryLength || query.Contains('\0')
            || (request.SessionId is not null && !OpaqueIdPattern().IsMatch(request.SessionId)))
            return Problem(statusCode: 400, title: "CHAT_REQUEST_INVALID");
        try
        {
            var started = await agent.StartAsync(query, request.SessionId, cancellationToken);
            return Accepted(new ChatStartResponse(
                started.ExecutionId, started.Status, started.SessionId, started.RetryAfterSeconds));
        }
        catch (ChatAgentNotConfiguredException) { return Problem(statusCode: 503, title: "CHAT_NOT_CONFIGURED"); }
        catch (ChatAgentUnavailableException exception) { return Unavailable(exception); }
    }

    [HttpGet("query/{executionId}")]
    [EnableRateLimiting("chat-poll")]
    public async Task<ActionResult<ChatExecutionResponse>> Get(string executionId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsFromTheSite()) return Problem(statusCode: 403, title: "CHAT_ORIGIN_NOT_ALLOWED");
        if (!OpaqueIdPattern().IsMatch(executionId)) return Problem(statusCode: 400, title: "CHAT_REQUEST_INVALID");
        try
        {
            var execution = await agent.GetExecutionAsync(executionId, cancellationToken);
            return Ok(new ChatExecutionResponse(execution.Status, execution.RetryAfterSeconds,
                execution.Answer, execution.SessionId, execution.ErrorCode));
        }
        catch (ChatAgentNotConfiguredException) { return Problem(statusCode: 503, title: "CHAT_NOT_CONFIGURED"); }
        catch (ChatAgentUnavailableException exception) { return Unavailable(exception); }
    }

    private ObjectResult Unavailable(ChatAgentUnavailableException exception)
    {
        if (exception.Status == 429) Response.Headers.RetryAfter = (exception.RetryAfterSeconds ?? 10).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Problem(statusCode: exception.Status, title: exception.Status switch
        {
            429 => "CHAT_BUSY",
            504 => "CHAT_TIMEOUT",
            _ => "CHAT_UNAVAILABLE",
        });
    }

    // Browsers always send Origin on these cross-site calls, so a page on another site cannot use the
    // visitor's browser to spend the agent's quota. Calls without Origin (not from a browser) are still
    // held by the rate limits.
    private bool IsFromTheSite()
    {
        var origin = Request.Headers.Origin.ToString();
        return origin.Length == 0 || (configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
            .Contains(origin, StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex OpaqueIdPattern();
}

public sealed record ChatStatusResponse(bool Enabled);

public sealed record ChatQueryRequest(string? Query, string? SessionId);

public sealed record ChatStartResponse(string ExecutionId, string Status, string SessionId, int RetryAfterSeconds);

public sealed record ChatExecutionResponse(
    string Status,
    int RetryAfterSeconds,
    string? Answer,
    string? SessionId,
    string? ErrorCode
);
