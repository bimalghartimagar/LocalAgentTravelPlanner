using LocalAgentTravelPlanner.Services;
using Prometheus;

namespace LocalAgentTravelPlanner.Api.Services;

/// <summary>
/// Prometheus-backed <see cref="IMetricsRecorder"/> bound into the Api DI graph.
///
/// Three series carry the ops-dashboard story:
///   * <c>conversation_turns_total{route,provider,outcome}</c> — rate panels,
///     error-rate alert.
///   * <c>conversation_turn_duration_seconds{route,provider}</c> — latency
///     p50/p95/p99 panels, slow-turn alert.
///   * <c>conversation_tokens_total{provider,kind}</c> — cost-per-turn and
///     burn-rate panels. <c>kind</c> is <c>input</c> or <c>output</c>; splitting
///     them lets the dashboard apply per-direction price multipliers.
///
/// Histogram buckets are tuned for the observed turn-duration distribution
/// (Clarify ~2-5s, Replan ~15-25s, Full ~30-60s, slow providers up to 120s).
/// Prometheus defaults bottom out at 10s which coarse-grains most of our data,
/// so we override.
///
/// Collectors are static readonly — prometheus-net registers them with the
/// default registry on first access and is safe to share across threads.
/// </summary>
public sealed class PrometheusMetricsRecorder : IMetricsRecorder
{
    private static readonly Counter TurnsTotal = Metrics.CreateCounter(
        "conversation_turns_total",
        "Total completed conversation turns, split by route, provider, and outcome.",
        new CounterConfiguration
        {
            LabelNames = new[] { "route", "provider", "outcome" }
        });

    private static readonly Histogram TurnDuration = Metrics.CreateHistogram(
        "conversation_turn_duration_seconds",
        "End-to-end wall-clock duration of a completed turn.",
        new HistogramConfiguration
        {
            LabelNames = new[] { "route", "provider" },
            Buckets = new[] { 1.0, 2.5, 5, 10, 20, 30, 45, 60, 90, 120, 180 }
        });

    private static readonly Counter TokensTotal = Metrics.CreateCounter(
        "conversation_tokens_total",
        "Tokens consumed across all LLM round-trips in a turn (router + agents + tool sub-turns).",
        new CounterConfiguration
        {
            LabelNames = new[] { "provider", "kind" }
        });

    public void TurnCompleted(
        string route,
        string provider,
        string outcome,
        double durationSeconds,
        long? inputTokens,
        long? outputTokens)
    {
        TurnsTotal.WithLabels(route, provider, outcome).Inc();
        TurnDuration.WithLabels(route, provider).Observe(durationSeconds);
        if (inputTokens is long inp && inp > 0) TokensTotal.WithLabels(provider, "input").Inc(inp);
        if (outputTokens is long outp && outp > 0) TokensTotal.WithLabels(provider, "output").Inc(outp);
    }
}
