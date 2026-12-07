using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PeremeTours.Application.Chat;
using PeremeTours.Infrastructure.Chat;

namespace PeremeTours.UnitTests;

public sealed class ChatAgentClientTests
{
    private const string AgentId = "11111111-2222-3333-4444-555555555555";

    [Fact]
    public async Task StartingAQuestionCallsTheAgentsAsyncEndpointWithTheKeyAndTheSession()
    {
        var handler = new StubHandler(HttpStatusCode.Accepted,
            """{"execution_id":"run-1","status":"queued","session_id":"visitor-1"}""", retryAfter: 3);
        var started = await Create(handler).StartAsync("Yarın Türk Gecesi var mı?", "visitor-1", CancellationToken.None);

        Assert.Equal(new ChatExecutionStart("run-1", "queued", "visitor-1", 3), started);
        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        Assert.Equal($"https://ai.example.test/api/agent-run/query/{AgentId}/async", handler.LastUrl);
        Assert.Equal("secret-key", handler.LastAgentKey);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("Yarın Türk Gecesi var mı?", body.RootElement.GetProperty("query").GetString());
        Assert.Equal("visitor-1", body.RootElement.GetProperty("session_id").GetString());
        Assert.False(body.RootElement.GetProperty("kb_search_enabled").GetBoolean());
        Assert.True(body.RootElement.GetProperty("memory_enabled").GetBoolean());
        Assert.True(body.RootElement.GetProperty("reasoning_enabled").GetBoolean());
    }

    [Fact]
    public async Task AFirstQuestionIsSentWithoutASession()
    {
        var handler = new StubHandler(HttpStatusCode.Accepted,
            """{"execution_id":"run-1","status":"running","session_id":"made-by-agent"}""");
        var started = await Create(handler).StartAsync("Merhaba", null, CancellationToken.None);

        Assert.Equal("made-by-agent", started.SessionId);
        Assert.Equal(2, started.RetryAfterSeconds);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.False(body.RootElement.TryGetProperty("session_id", out _));
    }

    [Fact]
    public async Task AFinishedRunReturnsOnlyTheAnswerAndTheSession()
    {
        var handler = new StubHandler(HttpStatusCode.OK,
            """{"status":"completed","answer":"  Evet, 20:30'da.  ","session_id":"visitor-1","sources":[{"file":"internal.pdf"}],"actions":[]}""");
        var execution = await Create(handler).GetExecutionAsync("run-1", CancellationToken.None);

        Assert.Equal(new ChatExecution("completed", 0, "Evet, 20:30'da.", "visitor-1"), execution);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
        Assert.Equal($"https://ai.example.test/api/agent-run/query/{AgentId}/executions/run-1", handler.LastUrl);
    }

    [Fact]
    public async Task AnUnfinishedRunSaysWhenToAskAgainAndAFailedOneCarriesItsCode()
    {
        var running = await Create(new StubHandler(HttpStatusCode.OK, """{"status":"running"}""", retryAfter: 4))
            .GetExecutionAsync("run-1", CancellationToken.None);
        Assert.Equal(new ChatExecution("running", 4), running);

        var failed = await Create(new StubHandler(HttpStatusCode.OK, """{"status":"failed","error_code":"TOOL_ERROR","session_id":"visitor-1"}"""))
            .GetExecutionAsync("run-1", CancellationToken.None);
        Assert.Equal(new ChatExecution("failed", 0, null, "visitor-1", "TOOL_ERROR"), failed);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 429)]
    [InlineData(HttpStatusCode.Unauthorized, 502)]
    [InlineData(HttpStatusCode.InternalServerError, 502)]
    [InlineData(HttpStatusCode.GatewayTimeout, 504)]
    public async Task AgentErrorsAreReportedWithoutLeakingTheAgentsOwnStatus(HttpStatusCode agentStatus, int expected)
    {
        var client = Create(new StubHandler(agentStatus, """{"detail":"no"}"""));
        var exception = await Assert.ThrowsAsync<ChatAgentUnavailableException>(
            () => client.StartAsync("Merhaba", null, CancellationToken.None));
        Assert.Equal(expected, exception.Status);
    }

    [Theory]
    [InlineData("""{"status":"completed","session_id":"visitor-1"}""")]
    [InlineData("""{"status":"paused"}""")]
    [InlineData("""[1,2]""")]
    [InlineData("not json")]
    public async Task UnexpectedAgentRepliesAreTreatedAsUnavailable(string reply)
    {
        var client = Create(new StubHandler(HttpStatusCode.OK, reply));
        var exception = await Assert.ThrowsAsync<ChatAgentUnavailableException>(
            () => client.GetExecutionAsync("run-1", CancellationToken.None));
        Assert.Equal(502, exception.Status);
    }

    [Theory]
    [InlineData("", "secret-key")]
    [InlineData("not-an-agent-id", "secret-key")]
    [InlineData(AgentId, "")]
    public async Task WithoutAnAgentIdAndKeyNothingIsSent(string agentId, string agentKey)
    {
        var handler = new StubHandler(HttpStatusCode.Accepted, "{}");
        var client = Create(handler, agentId, agentKey);

        Assert.False(client.IsConfigured);
        await Assert.ThrowsAsync<ChatAgentNotConfiguredException>(() => client.StartAsync("Merhaba", null, CancellationToken.None));
        await Assert.ThrowsAsync<ChatAgentNotConfiguredException>(() => client.GetExecutionAsync("run-1", CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ARunIdThatIsNotAPlainIdIsNeverPutInTheAgentAddress()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """{"status":"running"}""");
        await Assert.ThrowsAsync<ChatAgentUnavailableException>(
            () => Create(handler).GetExecutionAsync("../other-agent", CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    private static ChatAgentClient Create(StubHandler handler, string agentId = AgentId, string agentKey = "secret-key") =>
        new(new HttpClient(handler),
            Options.Create(new ChatAgentOptions { BaseUrl = "https://ai.example.test/", AgentId = agentId, AgentKey = agentKey }),
            NullLogger<ChatAgentClient>.Instance);

    private sealed class StubHandler(HttpStatusCode status, string json, int? retryAfter = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public HttpMethod? LastMethod { get; private set; }
        public string? LastUrl { get; private set; }
        public string? LastAgentKey { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastMethod = request.Method;
            LastUrl = request.RequestUri!.AbsoluteUri;
            LastAgentKey = request.Headers.GetValues("X-Agent-Key").Single();
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (retryAfter is { } seconds) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return response;
        }
    }
}
