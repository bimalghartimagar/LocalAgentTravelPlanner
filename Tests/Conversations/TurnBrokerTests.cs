using FluentAssertions;
using LocalAgentTravelPlanner.Services.Conversations;

namespace LocalAgentTravelPlanner.Tests.Conversations;

/// <summary>
/// Pins the resumability primitives used by the SSE reconnect path. Subscribers
/// coming in with a <c>Last-Event-Id</c> rely on monotonic ids, exact replay of
/// buffered frames past that id, and clean completion once the turn ends — any
/// drift in these guarantees would reach the UI as missing or duplicated frames.
/// </summary>
public class TurnBrokerTests
{
    [Fact]
    public async Task Append_assigns_monotonic_ids_starting_at_1()
    {
        var buf = new TurnBuffer("c1", "t1");

        var a = await buf.AppendAsync("init", "{}");
        var b = await buf.AppendAsync("content", "{}");
        var c = await buf.AppendAsync("complete", "{}");

        a.Should().Be(1);
        b.Should().Be(2);
        c.Should().Be(3);
        buf.LastEventId.Should().Be(3);
    }

    [Fact]
    public async Task Append_after_complete_throws()
    {
        var buf = new TurnBuffer("c1", "t1");
        await buf.CompleteAsync(TurnOutcome.Completed);

        var act = async () => await buf.AppendAsync("content", "{}");
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Subscribe_with_afterEventId_0_replays_everything_buffered()
    {
        var buf = new TurnBuffer("c1", "t1");
        await buf.AppendAsync("init", "{\"x\":1}");
        await buf.AppendAsync("content", "{\"x\":2}");
        await buf.CompleteAsync(TurnOutcome.Completed);

        var received = new List<SseEnvelope>();
        await foreach (var env in buf.SubscribeAsync(0, CancellationToken.None))
            received.Add(env);

        received.Should().HaveCount(2);
        received.Select(e => e.Id).Should().Equal(1, 2);
        received.Select(e => e.Event).Should().Equal("init", "content");
    }

    [Fact]
    public async Task Subscribe_with_afterEventId_skips_already_seen_frames()
    {
        var buf = new TurnBuffer("c1", "t1");
        for (int i = 0; i < 5; i++) await buf.AppendAsync("content", $"{{\"n\":{i}}}");
        await buf.CompleteAsync(TurnOutcome.Completed);

        var received = new List<SseEnvelope>();
        await foreach (var env in buf.SubscribeAsync(3, CancellationToken.None))
            received.Add(env);

        received.Select(e => e.Id).Should().Equal(4, 5);
    }

    [Fact]
    public async Task Subscribe_before_completion_delivers_live_events()
    {
        var buf = new TurnBuffer("c1", "t1");
        var received = new List<SseEnvelope>();

        // Start subscriber on a background task
        var cts = new CancellationTokenSource();
        var consumer = Task.Run(async () =>
        {
            await foreach (var env in buf.SubscribeAsync(0, cts.Token))
                received.Add(env);
        });

        // Give the subscriber a tick to register before producing.
        await Task.Delay(50);
        await buf.AppendAsync("init", "{}");
        await buf.AppendAsync("content", "{}");
        await buf.CompleteAsync(TurnOutcome.Completed);

        await consumer;

        received.Should().HaveCount(2);
        received.Last().Event.Should().Be("content");
    }

    [Fact]
    public async Task Multiple_subscribers_each_see_every_live_frame()
    {
        var buf = new TurnBuffer("c1", "t1");
        var a = new List<SseEnvelope>();
        var b = new List<SseEnvelope>();

        var subA = Task.Run(async () =>
        {
            await foreach (var env in buf.SubscribeAsync(0, CancellationToken.None)) a.Add(env);
        });
        var subB = Task.Run(async () =>
        {
            await foreach (var env in buf.SubscribeAsync(0, CancellationToken.None)) b.Add(env);
        });

        await Task.Delay(50);
        await buf.AppendAsync("agent-start", "{}");
        await buf.AppendAsync("content", "{}");
        await buf.CompleteAsync(TurnOutcome.Completed);
        await Task.WhenAll(subA, subB);

        a.Select(e => e.Id).Should().Equal(1, 2);
        b.Select(e => e.Id).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Buffer_evicts_oldest_when_capacity_exceeded()
    {
        var buf = new TurnBuffer("c1", "t1", maxEvents: 3);
        for (int i = 1; i <= 5; i++) await buf.AppendAsync("content", $"{{\"n\":{i}}}");
        await buf.CompleteAsync(TurnOutcome.Completed);

        var received = new List<SseEnvelope>();
        await foreach (var env in buf.SubscribeAsync(0, CancellationToken.None))
            received.Add(env);

        // Only the last 3 survive; ids 1 and 2 are gone. The client's gap-detection
        // (expected == last_seen + 1) will fire — which is the correct signal to
        // tell the user "stream too stale, start a new turn."
        received.Select(e => e.Id).Should().Equal(3, 4, 5);
    }

    [Fact]
    public async Task Subscriber_cancellation_does_not_affect_other_subscribers()
    {
        var buf = new TurnBuffer("c1", "t1");
        var a = new List<SseEnvelope>();
        var b = new List<SseEnvelope>();
        var ctsA = new CancellationTokenSource();

        var subA = Task.Run(async () =>
        {
            try
            {
                await foreach (var env in buf.SubscribeAsync(0, ctsA.Token)) a.Add(env);
            }
            catch (OperationCanceledException) { }
        });
        var subB = Task.Run(async () =>
        {
            await foreach (var env in buf.SubscribeAsync(0, CancellationToken.None)) b.Add(env);
        });

        await Task.Delay(50);
        await buf.AppendAsync("init", "{}");
        await Task.Delay(50);
        ctsA.Cancel();
        await Task.Delay(50);
        await buf.AppendAsync("content", "{}");
        await buf.CompleteAsync(TurnOutcome.Completed);
        await subB;
        // subA may still be unwinding but should have finished cleanly.
        await subA;

        b.Select(e => e.Event).Should().Equal("init", "content");
        a.Should().Contain(e => e.Event == "init"); // A at least got the first frame
    }

    [Fact]
    public async Task Complete_is_idempotent_and_sets_outcome_from_first_call()
    {
        var buf = new TurnBuffer("c1", "t1");
        await buf.CompleteAsync(TurnOutcome.Completed);
        await buf.CompleteAsync(TurnOutcome.Failed);

        buf.Outcome.Should().Be(TurnOutcome.Completed);
        buf.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Broker_Start_rejects_second_turn_for_same_conversation()
    {
        using var broker = new TurnBroker();
        var started = broker.Start("c1", "t1", lockHandle: null, async _ =>
        {
            await Task.Delay(5000, _.Cancellation.Token);
        });

        var act = () => broker.Start("c1", "t2", lockHandle: null, _ => Task.CompletedTask);
        act.Should().Throw<InvalidOperationException>();

        broker.Cancel("c1");
        await Task.Delay(50);
        started.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Broker_GetActive_returns_null_after_runner_completes()
    {
        using var broker = new TurnBroker();
        broker.Start("c1", "t1", lockHandle: null, _ => Task.CompletedTask);
        // Give the fire-and-forget runner a moment to finish and move to retention.
        for (int i = 0; i < 20 && broker.GetActive("c1") != null; i++) await Task.Delay(25);

        broker.GetActive("c1").Should().BeNull();
        broker.Find("c1", "t1").Should().NotBeNull();
    }

    [Fact]
    public async Task Broker_Cancel_signals_runner_cancellation_token()
    {
        using var broker = new TurnBroker();
        var cancelledHit = false;
        broker.Start("c1", "t1", lockHandle: null, async buf =>
        {
            try { await Task.Delay(5000, buf.Cancellation.Token); }
            catch (OperationCanceledException) { cancelledHit = true; throw; }
        });

        await Task.Delay(50);
        broker.Cancel("c1").Should().BeTrue();
        // Wait for the runner to catch the cancellation, let the broker's finally
        // block move the buffer from _active into retention, then confirm a second
        // Cancel is a no-op. 25ms × 40 = 1s is well past the <5ms the sync path takes.
        for (int i = 0; i < 40 && broker.GetActive("c1") != null; i++) await Task.Delay(25);

        cancelledHit.Should().BeTrue();
        // Second cancel on a now-finished turn is a no-op.
        broker.Cancel("c1").Should().BeFalse();
    }

    [Fact]
    public async Task Broker_disposes_handed_over_lock_when_runner_completes()
    {
        using var broker = new TurnBroker();
        var fakeLock = new FakeAsyncLock();

        broker.Start("c1", "t1", fakeLock, _ => Task.CompletedTask);

        // Wait for runner's finally block to call DisposeAsync on the lock.
        for (int i = 0; i < 40 && !fakeLock.Disposed; i++) await Task.Delay(25);

        fakeLock.Disposed.Should().BeTrue();
    }

    private sealed class FakeAsyncLock : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task Broker_Find_returns_retained_buffer_after_completion()
    {
        using var broker = new TurnBroker();
        var buf = broker.Start("c1", "t1", lockHandle: null, async b =>
        {
            await b.AppendAsync("init", "{}");
            await b.AppendAsync("complete", "{}");
        });

        // Wait for the runner to finish and the buffer to move into retention.
        for (int i = 0; i < 20 && !buf.IsCompleted; i++) await Task.Delay(25);

        var found = broker.Find("c1", "t1");
        found.Should().NotBeNull();
        found!.Outcome.Should().Be(TurnOutcome.Completed);
    }
}
