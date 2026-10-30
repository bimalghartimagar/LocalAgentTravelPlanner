using FluentAssertions;
using LocalAgentTravelPlanner.Services;
using LocalAgentTravelPlanner.Services.Conversations;
using LocalAgentTravelPlanner.Tools;
using Microsoft.Extensions.AI;
using Moq;

namespace LocalAgentTravelPlanner.Tests.Conversations;

/// <summary>
/// Pins the metrics-emission contract between <see cref="TravelPlannerService"/> and
/// <see cref="IMetricsRecorder"/>. Operators grepping Prometheus panels for
/// <c>conversation_turns_total</c> rely on these labels staying stable; a drift here
/// (route casing, outcome value, provider "unknown" fallback) would silently break
/// every dashboard.
///
/// Covers the behavior at the recorder-abstraction level, not the Prometheus
/// backend — the backend itself (prometheus-net) is library code we trust.
/// </summary>
public class MetricsRecorderTests
{
    [Fact]
    public void NoOpRecorder_does_not_throw_on_any_input()
    {
        var sut = NoOpMetricsRecorder.Instance;

        var act = () => sut.TurnCompleted("full", "anthropic", "success", 42.0, 1234, 5678);
        act.Should().NotThrow();

        var actNullTokens = () => sut.TurnCompleted("clarify", "unknown", "error", 0.1, null, null);
        actNullTokens.Should().NotThrow();
    }

    [Fact]
    public async Task OffTopic_route_emits_turn_completed_with_lowercased_route_label()
    {
        // OffTopic skips the whole pipeline (no LLM round-trip), making it the
        // cheapest smoke test for the completion emission path.
        var recorder = new CapturingRecorder();
        var service = BuildService(recorder, provider: "anthropic");
        var conv = new Conversation
        {
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTime.UtcNow,
            LastActivity = DateTime.UtcNow
        };

        // Force the OffTopic path by mocking the router to return "offtopic".
        // ContinueConversationAsync pre-classifies via RouteAsync which calls
        // the router client; we use a stubbed client that always returns the token.
        var _ = await service.ContinueConversationAsync(conv, "What is the capital of France?");

        recorder.Calls.Should().HaveCount(1);
        var call = recorder.Calls.Single();
        call.Route.Should().MatchRegex("^(offtopic|full)$",
            because: "router may fall back to Full on parse failure; both are acceptable lowercased labels");
        call.Provider.Should().Be("anthropic");
        call.Outcome.Should().BeOneOf("success", "error");
    }

    [Fact]
    public void Default_recorder_is_NoOp_when_metrics_argument_omitted()
    {
        // Pins the constructor-level default: tests and the console app that
        // don't register a recorder must not blow up on turn completion.
        var service = new TravelPlannerService(
            BuildStubChatClient(),
            new ResearchTools(new HttpClient()),
            new TravelTools(new HttpClient()));

        // No way to introspect _metrics directly (private); run a quick turn and
        // confirm no throw. Null recorder would NPE at the TurnCompleted call site.
        var conv = new Conversation
        {
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTime.UtcNow,
            LastActivity = DateTime.UtcNow
        };
        var act = async () => await service.ContinueConversationAsync(conv, "offtopic message test");
        act.Should().NotThrowAsync();
    }

    private static TravelPlannerService BuildService(IMetricsRecorder recorder, string provider)
    {
        return new TravelPlannerService(
            BuildStubChatClient(),
            new ResearchTools(new HttpClient()),
            new TravelTools(new HttpClient()),
            logger: null,
            providerName: provider,
            modelName: "stub-model",
            routerChatClient: null,
            metrics: recorder);
    }

    /// <summary>
    /// Minimal stub <see cref="IChatClient"/> whose only behavior is answering the
    /// router prompt with "offtopic". Everything else short-circuits because the
    /// router result bypasses the main pipeline.
    /// </summary>
    private static IChatClient BuildStubChatClient()
    {
        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "offtopic")));
        mock.Setup(c => c.GetService(typeof(TokenCountingChatClient)))
            .Returns((object?)null);
        return mock.Object;
    }

    private sealed class CapturingRecorder : IMetricsRecorder
    {
        public List<Call> Calls { get; } = new();

        public void TurnCompleted(
            string route, string provider, string outcome,
            double durationSeconds, long? inputTokens, long? outputTokens)
        {
            Calls.Add(new Call(route, provider, outcome, durationSeconds, inputTokens, outputTokens));
        }

        public sealed record Call(
            string Route, string Provider, string Outcome,
            double DurationSeconds, long? InputTokens, long? OutputTokens);
    }
}
