using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PeremeTours.Application.Chat;

namespace PeremeTours.IntegrationTests;

public sealed class ChatEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly FakeAgent _agent = new();
    private readonly HttpClient _client;

    public ChatEndpointTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:PeremeToursDatabase", "Host=localhost;Database=tests;Username=postgres;Password=postgres");
            builder.UseSetting("Jwt:Key", "pereme-chat-endpoint-test-signing-key-secure");
            builder.ConfigureTestServices(services => services.AddSingleton<IChatAgentClient>(_agent));
        }).CreateClient();
    }

    [Fact]
    public async Task AQuestionStartsARunAndTheAnswerIsCollectedByAskingForItsState()
    {
        using var started = await _client.PostAsJsonAsync("/api/v1/chat/query",
            new { query = "  Yarın Türk Gecesi var mı?  ", sessionId = "visitor-1" });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Equal("no-store", started.Headers.CacheControl!.ToString());
        var start = await started.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("run-1", start!["executionId"]!.GetValue<string>());
        Assert.Equal("queued", start["status"]!.GetValue<string>());
        Assert.Equal("visitor-1", start["sessionId"]!.GetValue<string>());
        Assert.Equal(3, start["retryAfterSeconds"]!.GetValue<int>());
        Assert.Equal("Yarın Türk Gecesi var mı?", _agent.LastQuestion?.Query);
        Assert.Equal("visitor-1", _agent.LastQuestion?.SessionId);

        _agent.Execution = new ChatExecution("running", 2);
        var running = await _client.GetFromJsonAsync<JsonObject>("/api/v1/chat/query/run-1");
        Assert.Equal("running", running!["status"]!.GetValue<string>());
        Assert.Null(running["answer"]);

        _agent.Execution = new ChatExecution("completed", 0, "Evet, 20:30'da.", "visitor-1");
        var completed = await _client.GetFromJsonAsync<JsonObject>("/api/v1/chat/query/run-1");
        Assert.Equal("completed", completed!["status"]!.GetValue<string>());
        Assert.Equal("Evet, 20:30'da.", completed["answer"]!.GetValue<string>());
        Assert.Equal("run-1", _agent.LastExecutionId);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("Merhaba", "has spaces")]
    [InlineData("Merhaba", "../x")]
    public async Task EmptyQuestionsAndOddSessionsAreRefusedBeforeTheAgentIsCalled(string query, string? sessionId)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/chat/query", new { query, sessionId });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(_agent.LastQuestion);
    }

    [Fact]
    public async Task AQuestionLongerThanTheLimitIsRefused()
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/chat/query", new { query = new string('a', 2001) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var longest = await _client.PostAsJsonAsync("/api/v1/chat/query", new { query = new string('a', 2000) });
        Assert.Equal(HttpStatusCode.Accepted, longest.StatusCode);
    }

    [Fact]
    public async Task OnlyTheSitesOwnPagesMayUseTheChatFromABrowser()
    {
        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/v1/chat/query") { Content = JsonContent.Create(new { query = "Merhaba" }) };
        foreign.Headers.Add("Origin", "https://another-site.example");
        using var refused = await _client.SendAsync(foreign);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Null(_agent.LastQuestion);

        using var own = new HttpRequestMessage(HttpMethod.Post, "/api/v1/chat/query") { Content = JsonContent.Create(new { query = "Merhaba" }) };
        own.Headers.Add("Origin", "https://pereme.com.tr");
        using var accepted = await _client.SendAsync(own);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        using var poll = new HttpRequestMessage(HttpMethod.Get, "/api/v1/chat/query/run-1");
        poll.Headers.Add("Origin", "https://another-site.example");
        using var pollRefused = await _client.SendAsync(poll);
        Assert.Equal(HttpStatusCode.Forbidden, pollRefused.StatusCode);
    }

    [Theory]
    [InlineData(429, HttpStatusCode.TooManyRequests, "CHAT_BUSY")]
    [InlineData(504, HttpStatusCode.GatewayTimeout, "CHAT_TIMEOUT")]
    [InlineData(502, HttpStatusCode.BadGateway, "CHAT_UNAVAILABLE")]
    public async Task AgentTroubleIsReportedWithACodeTheChatWindowUnderstands(int agentStatus, HttpStatusCode expected, string code)
    {
        _agent.Failure = new ChatAgentUnavailableException(agentStatus, agentStatus == 429 ? 7 : null);
        using var response = await _client.PostAsJsonAsync("/api/v1/chat/query", new { query = "Merhaba" });
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonObject>())!["title"]!.GetValue<string>());
        if (agentStatus == 429) Assert.Equal(TimeSpan.FromSeconds(7), response.Headers.RetryAfter!.Delta);

        using var poll = await _client.GetAsync("/api/v1/chat/query/run-1");
        Assert.Equal(expected, poll.StatusCode);
    }

    [Fact]
    public async Task WithoutAnAgentKeyTheChatIsReportedAsOffAndQuestionsAreNotAccepted()
    {
        var enabled = await _client.GetFromJsonAsync<JsonObject>("/api/v1/chat/status");
        Assert.True(enabled!["enabled"]!.GetValue<bool>());

        _agent.IsConfigured = false;
        _agent.Failure = new ChatAgentNotConfiguredException();
        var disabled = await _client.GetFromJsonAsync<JsonObject>("/api/v1/chat/status");
        Assert.False(disabled!["enabled"]!.GetValue<bool>());
        using var response = await _client.PostAsJsonAsync("/api/v1/chat/query", new { query = "Merhaba" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task TheEleventhQuestionInAMinuteFromOneVisitorIsHeldBack()
    {
        for (var index = 0; index < 10; index++)
        {
            using var response = await _client.PostAsJsonAsync("/api/v1/chat/query", new { query = "Merhaba" });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        using var limited = await _client.PostAsJsonAsync("/api/v1/chat/query", new { query = "Merhaba" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        // Asking whether an answer is ready has its own, much larger allowance.
        using var poll = await _client.GetAsync("/api/v1/chat/query/run-1");
        Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
    }

    private sealed class FakeAgent : IChatAgentClient
    {
        public bool IsConfigured { get; set; } = true;
        public Exception? Failure { get; set; }
        public ChatExecution Execution { get; set; } = new("queued", 2);
        public (string Query, string? SessionId)? LastQuestion { get; private set; }
        public string? LastExecutionId { get; private set; }

        public Task<ChatExecutionStart> StartAsync(string query, string? sessionId, CancellationToken cancellationToken)
        {
            if (Failure is not null) throw Failure;
            LastQuestion = (query, sessionId);
            return Task.FromResult(new ChatExecutionStart("run-1", "queued", sessionId ?? "new-session", 3));
        }

        public Task<ChatExecution> GetExecutionAsync(string executionId, CancellationToken cancellationToken)
        {
            if (Failure is not null) throw Failure;
            LastExecutionId = executionId;
            return Task.FromResult(Execution);
        }
    }
}
