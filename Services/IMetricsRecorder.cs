namespace LocalAgentTravelPlanner.Services;

/// <summary>
/// Thin abstraction over the metrics backend so <see cref="TravelPlannerService"/>
/// stays decoupled from a specific Prometheus / OpenTelemetry metrics stack.
///
/// The Api project binds this to <c>PrometheusMetricsRecorder</c>; the console app
/// and the test project rely on <see cref="NoOpMetricsRecorder"/>, which keeps the
/// hot path free of allocations when the operator has not opted into scraping.
///
/// Labels are deliberately low-cardinality (route is a 6-value enum, outcome has
/// three values, provider is drawn from a fixed enum of five) — safe for Prometheus
/// to persist without exploding the series count.
/// </summary>
public interface IMetricsRecorder
{
    /// <summary>
    /// Fired exactly once per completed turn from <c>LogTurnCompleted</c>.
    /// <paramref name="outcome"/> is one of <c>success</c> / <c>error</c> / <c>cancelled</c>.
    /// </summary>
    void TurnCompleted(
        string route,
        string provider,
        string outcome,
        double durationSeconds,
        long? inputTokens,
        long? outputTokens);
}

/// <summary>
/// Default. The core project ships this impl so turn completion does nothing when
/// the operator has not wired a real recorder in the Api DI graph.
/// </summary>
public sealed class NoOpMetricsRecorder : IMetricsRecorder
{
    public static readonly NoOpMetricsRecorder Instance = new();

    public void TurnCompleted(
        string route, string provider, string outcome,
        double durationSeconds, long? inputTokens, long? outputTokens)
    {
        // intentionally empty
    }
}
