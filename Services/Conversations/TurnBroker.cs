using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalAgentTravelPlanner.Services.Conversations;

/// <summary>
/// One SSE frame as it travels through the broker. <see cref="Id"/> is monotonic
/// within a single <see cref="TurnBuffer"/> starting at 1 and advancing on every
/// append — never reused, never reordered.
///
/// <see cref="Payload"/> is the already-serialized JSON data line that goes after
/// <c>data:</c>; the SSE writer only has to prepend the id and event framing.
/// </summary>
public sealed record SseEnvelope(long Id, string Event, string Payload);

/// <summary>
/// Terminal states a turn can land in. Replayers past the end of the stream need
/// this to render the right final-pane state (committed plan vs rolled-back error).
/// </summary>
public enum TurnOutcome
{
    Running,
    Completed,
    Cancelled,
    Failed
}

/// <summary>
/// Per-turn bounded ring buffer plus a fan-out to live subscribers.
///
/// Thread-safe via a single <see cref="SemaphoreSlim"/>. The broker holds one of
/// these per in-flight-or-recently-finished <c>(ConversationId, TurnId)</c>; the
/// buffer stays reachable for <see cref="RetentionAfterComplete"/> past the
/// terminal event so a late reconnect still replays the final frames.
///
/// The ring is sized by event count — chosen over a byte-budget cap because
/// subscribers only need the last N events (typically ~40 per turn: ~5 agents ×
/// a handful of start/content/complete per agent). A hard byte cap would risk
/// evicting the final <c>plan-final</c> payload mid-stream on a chatty tool
/// turn and leave the UI stuck on "Processing…" forever.
/// </summary>
public sealed class TurnBuffer
{
    public static readonly TimeSpan RetentionAfterComplete = TimeSpan.FromSeconds(90);

    public string ConversationId { get; }
    public string TurnId { get; }
    public DateTime StartedAt { get; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; private set; }
    public TurnOutcome Outcome { get; private set; } = TurnOutcome.Running;

    /// <summary>
    /// Server-managed cancellation that stops the pipeline. The broker links this
    /// to the application lifetime, NOT to any single HTTP request — a subscriber
    /// disconnect must not cancel the pipeline mid-turn.
    /// </summary>
    public CancellationTokenSource Cancellation { get; } = new();

    private readonly int _maxEvents;
    private readonly SemaphoreSlim _mu = new(1, 1);
    private readonly LinkedList<SseEnvelope> _buffer = new();
    private readonly List<Channel<SseEnvelope>> _subscribers = new();
    private long _lastId;

    public TurnBuffer(string conversationId, string turnId, int maxEvents = 500)
    {
        if (maxEvents < 1) throw new ArgumentOutOfRangeException(nameof(maxEvents));
        ConversationId = conversationId;
        TurnId = turnId;
        _maxEvents = maxEvents;
    }

    public long LastEventId
    {
        get
        {
            _mu.Wait();
            try { return _lastId; } finally { _mu.Release(); }
        }
    }

    public bool IsCompleted => CompletedAt.HasValue;

    /// <summary>
    /// Appends an event. The id is assigned under the lock so subscribers always
    /// see a monotonic sequence. Fan-out to subscribers happens inside the lock
    /// too — writes are unbounded channel writes and never block.
    /// </summary>
    public async Task<long> AppendAsync(string @event, string payload, CancellationToken ct = default)
    {
        await _mu.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsCompleted)
                throw new InvalidOperationException("Cannot append to a completed turn buffer.");

            _lastId++;
            var env = new SseEnvelope(_lastId, @event, payload);
            _buffer.AddLast(env);
            while (_buffer.Count > _maxEvents) _buffer.RemoveFirst();

            foreach (var sub in _subscribers)
            {
                // Unbounded channel — TryWrite always succeeds unless the channel
                // was completed from the subscriber side (unsubscribe during fan-out).
                sub.Writer.TryWrite(env);
            }
            return _lastId;
        }
        finally { _mu.Release(); }
    }

    /// <summary>
    /// Marks the turn terminal. Future <see cref="SubscribeAsync"/> calls still
    /// serve the buffer, but no live events will arrive, and the returned
    /// enumerator closes once the buffer is drained.
    /// </summary>
    public async Task CompleteAsync(TurnOutcome outcome)
    {
        if (outcome == TurnOutcome.Running)
            throw new ArgumentException("Completion outcome cannot be Running.", nameof(outcome));

        await _mu.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsCompleted) return;
            CompletedAt = DateTime.UtcNow;
            Outcome = outcome;
            foreach (var sub in _subscribers) sub.Writer.TryComplete();
            _subscribers.Clear();
        }
        finally { _mu.Release(); }
    }

    /// <summary>
    /// Replays every buffered event with <c>Id &gt; afterEventId</c>, then yields
    /// live events as they arrive. Completes when the turn completes AND the
    /// subscriber channel drains, or when <paramref name="ct"/> fires.
    ///
    /// Semantics: a subscriber connecting after the turn is already complete
    /// still gets a full replay (bounded by ring capacity). A subscriber whose
    /// <paramref name="afterEventId"/> is older than the oldest buffered event
    /// silently gets whatever is still in the ring — the client's job to notice
    /// a gap by comparing the first delivered id to its last-known id + 1.
    /// </summary>
    public async IAsyncEnumerable<SseEnvelope> SubscribeAsync(
        long afterEventId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Channel<SseEnvelope>? live = null;
        List<SseEnvelope> replay;

        await _mu.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            replay = _buffer.Where(e => e.Id > afterEventId).ToList();
            if (!IsCompleted)
            {
                live = Channel.CreateUnbounded<SseEnvelope>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                });
                _subscribers.Add(live);
            }
        }
        finally { _mu.Release(); }

        foreach (var env in replay) yield return env;

        if (live == null) yield break;

        try
        {
            await foreach (var env in live.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return env;
            }
        }
        finally
        {
            await _mu.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { _subscribers.Remove(live); } finally { _mu.Release(); }
            live.Writer.TryComplete();
        }
    }
}

/// <summary>
/// Owns the per-conversation turn lifecycle so an HTTP stream becomes a
/// SUBSCRIBER to a turn's events, not the thing running the pipeline. Lets a
/// client reconnect mid-turn and pick up where it left off via <c>Last-Event-Id</c>,
/// and lets a client that walks away still land in a committed conversation
/// state once the background pipeline persists.
///
/// Single-instance only — the buffer dictionary is local to the process. For a
/// multi-instance deploy, swap for a Redis stream per <c>(convId, turnId)</c>
/// and a distributed cancellation signal; interface stays the same.
/// </summary>
public interface ITurnBroker
{
    /// <summary>
    /// Starts a new turn. If a turn is already active for <paramref name="conversationId"/>,
    /// throws <see cref="InvalidOperationException"/>.
    ///
    /// <paramref name="runner"/> is invoked exactly once on a background Task.
    /// Its <see cref="TurnBuffer"/> argument is where it appends events; its
    /// <see cref="TurnBuffer.Cancellation"/> is the cancellation signal that
    /// should flow into the pipeline (NOT the HTTP request's token — a subscriber
    /// disconnect must not kill the pipeline mid-turn).
    ///
    /// <paramref name="lockHandle"/> is the per-conversation lock the caller
    /// already acquired. Ownership transfers to the broker, which disposes it
    /// in the runner's finally block — so a subscriber disconnect releases the
    /// response but the lock stays held until the pipeline truly ends. Pass
    /// <c>null</c> only in tests that bypass the HTTP lock layer.
    /// </summary>
    TurnBuffer Start(
        string conversationId,
        string turnId,
        IAsyncDisposable? lockHandle,
        Func<TurnBuffer, Task> runner);

    /// <summary>
    /// Returns the active or recently-completed buffer for <paramref name="conversationId"/>,
    /// or <c>null</c> if the retention window elapsed and the buffer was evicted.
    /// </summary>
    TurnBuffer? GetActive(string conversationId);

    /// <summary>
    /// Looks up by both ids. Rejects a stale <paramref name="turnId"/> whose buffer
    /// no longer matches the active turn — used on reconnect to detect that the
    /// turn the client knew about has been superseded by a newer one.
    /// </summary>
    TurnBuffer? Find(string conversationId, string turnId);

    /// <summary>
    /// Explicit cancel — signals the running pipeline's cancellation token.
    /// Idempotent; no-op if no active turn or if the turn already completed.
    /// </summary>
    bool Cancel(string conversationId);
}

public sealed class TurnBroker : ITurnBroker, IDisposable
{
    // Keyed by conversationId. One active turn per conversation enforced here
    // AND by IConversationLock at the HTTP layer — belt and braces: the lock
    // keeps POST /messages requests honest; this check keeps internal callers
    // (e.g. test harnesses, hypothetical background initiators) honest too.
    private readonly ConcurrentDictionary<string, TurnBuffer> _active = new();

    // Finished buffers are moved here on completion so late subscribers can
    // still replay. A single sweep timer evicts anything past retention.
    private readonly ConcurrentDictionary<string, TurnBuffer> _retention = new();

    private readonly Timer _sweep;
    private readonly ILogger<TurnBroker> _logger;
    private bool _disposed;

    public TurnBroker(ILogger<TurnBroker>? logger = null)
    {
        _logger = logger ?? NullLogger<TurnBroker>.Instance;
        // Sweep every 30s — retention is 90s so a sweep catches a buffer within
        // 30s of its eviction deadline. Fine for a human-timescale TTL.
        _sweep = new Timer(_ => EvictExpired(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public TurnBuffer Start(
        string conversationId,
        string turnId,
        IAsyncDisposable? lockHandle,
        Func<TurnBuffer, Task> runner)
    {
        var buffer = new TurnBuffer(conversationId, turnId);

        if (!_active.TryAdd(conversationId, buffer))
            throw new InvalidOperationException(
                $"Conversation '{conversationId}' already has an active turn.");

        // Fire-and-forget the pipeline runner. On completion/error/cancel we
        // mark the buffer terminal AND move it from active to retention so a
        // subsequent POST /messages (which checks GetActive) doesn't see it.
        // The handed-over lock disposes last so no new turn can start on this
        // conversation until the pipeline is fully done and persisted.
        _ = Task.Run(async () =>
        {
            var outcome = TurnOutcome.Completed;
            try
            {
                await runner(buffer).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                outcome = TurnOutcome.Cancelled;
                _logger.LogInformation("Turn {TurnId} on {ConversationId} cancelled", turnId, conversationId);
            }
            catch (Exception ex)
            {
                outcome = TurnOutcome.Failed;
                _logger.LogError(ex, "Turn {TurnId} on {ConversationId} failed", turnId, conversationId);
            }
            finally
            {
                await buffer.CompleteAsync(outcome).ConfigureAwait(false);
                _active.TryRemove(new KeyValuePair<string, TurnBuffer>(conversationId, buffer));
                _retention[$"{conversationId}:{turnId}"] = buffer;
                if (lockHandle != null)
                {
                    try { await lockHandle.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to release conversation lock for {ConversationId}", conversationId); }
                }
            }
        });

        return buffer;
    }

    public TurnBuffer? GetActive(string conversationId) =>
        _active.TryGetValue(conversationId, out var buf) ? buf : null;

    public TurnBuffer? Find(string conversationId, string turnId)
    {
        if (_active.TryGetValue(conversationId, out var active) && active.TurnId == turnId)
            return active;
        return _retention.TryGetValue($"{conversationId}:{turnId}", out var retained) ? retained : null;
    }

    public bool Cancel(string conversationId)
    {
        if (!_active.TryGetValue(conversationId, out var buf)) return false;
        try { buf.Cancellation.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    private void EvictExpired()
    {
        if (_disposed) return;
        var cutoff = DateTime.UtcNow - TurnBuffer.RetentionAfterComplete;
        foreach (var kv in _retention)
        {
            if (kv.Value.CompletedAt is DateTime completed && completed < cutoff)
            {
                _retention.TryRemove(kv.Key, out _);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sweep.Dispose();
        // Cancel any still-active turns on shutdown so pipelines don't dangle
        // past the host's graceful-shutdown window.
        foreach (var buf in _active.Values)
        {
            try { buf.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
