using System.Diagnostics;
using System.Text.Json;
using LocalAgentTravelPlanner.Api.Models;
using LocalAgentTravelPlanner.Services;
using LocalAgentTravelPlanner.Services.Conversations;
using LocalAgentTravelPlanner.Tools;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.AI;

namespace LocalAgentTravelPlanner.Api.Controllers;

/// <summary>
/// Multi-turn conversation surface. Sits alongside <see cref="TravelController"/>; the
/// one-shot endpoints there are unchanged. The chat history + latest plan live in
/// <see cref="IConversationStore"/>; the LLM provider is still picked per request because
/// <c>IChatClient</c> is provider-scoped.
/// </summary>
[ApiController]
[Route("api/conversations")]
public class ConversationsController : ControllerBase
{
    private static readonly JsonSerializerOptions SseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // 15s is well under the nginx default proxy_read_timeout (60s) and the browser's
    // implicit EventSource watchdogs. Keeps intermediaries from tearing down the socket
    // while Auditor thinks for 30-45s on a slower model.
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    // Serializes writes on a single Response between the main event stream and the
    // keep-alive pumper. HttpResponse.Body is not thread-safe; concurrent writes garble
    // the SSE frame boundaries.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly ILogger<ConversationsController> _logger;
    private readonly ILogger<TravelPlannerService> _serviceLogger;
    private readonly IConversationStore _store;
    private readonly IConversationLock _locks;
    private readonly ResearchTools _researchTools;
    private readonly TravelTools _travelTools;
    private readonly IPlanDiffService _planDiff;
    private readonly ITurnBroker _broker;
    private readonly IMetricsRecorder _metrics;

    public ConversationsController(
        ILogger<ConversationsController> logger,
        ILogger<TravelPlannerService> serviceLogger,
        IConversationStore store,
        IConversationLock locks,
        ResearchTools researchTools,
        TravelTools travelTools,
        IPlanDiffService planDiff,
        ITurnBroker broker,
        IMetricsRecorder metrics)
    {
        _logger = logger;
        _serviceLogger = serviceLogger;
        _store = store;
        _locks = locks;
        _researchTools = researchTools;
        _travelTools = travelTools;
        _planDiff = planDiff;
        _broker = broker;
        _metrics = metrics;
    }

    [HttpPost]
    public async Task<ActionResult<CreateConversationResponse>> Create(CancellationToken cancellationToken)
    {
        var conv = await _store.CreateAsync(cancellationToken);
        return Ok(new CreateConversationResponse { Id = conv.Id, CreatedAt = conv.CreatedAt });
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ConversationSummaryResponse>>> List(CancellationToken cancellationToken)
    {
        var summaries = await _store.ListAsync(cancellationToken);
        return Ok(summaries
            .Select(s => new ConversationSummaryResponse { Id = s.Id, Title = s.Title, LastActivity = s.LastActivity })
            .ToList());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<ConversationDetailResponse>> Get(string id, CancellationToken cancellationToken)
    {
        var conv = await _store.GetAsync(id, cancellationToken);
        if (conv == null) return NotFound();

        return Ok(new ConversationDetailResponse
        {
            Id = conv.Id,
            Title = conv.Title,
            History = conv.History.Select(m => new ConversationMessageDto
            {
                Role = m.Role == ChatRole.Assistant ? "assistant" : "user",
                Content = m.Text ?? string.Empty
            }).ToList(),
            Turns = conv.Turns.Select(t => new ConversationTurnDto
            {
                TurnIndex = t.TurnIndex,
                Route = t.Route.ToString().ToLowerInvariant(),
                AgentsRun = t.AgentsRun,
                CreatedAt = t.CreatedAt,
                AgentOutputs = t.AgentOutputs,
                DurationMs = t.DurationMs,
                Provider = t.Provider,
                Model = t.Model,
                ChangeSummary = t.ChangeSummary,
                InputTokens = t.InputTokens,
                OutputTokens = t.OutputTokens
            }).ToList(),
            LatestPlan = conv.LatestPlan,
            CreatedAt = conv.CreatedAt,
            LastActivity = conv.LastActivity,
            RequireApproval = conv.RequireApproval,
            PendingDecision = conv.PendingDecision != null ? PendingDecisionDto.From(conv.PendingDecision) : null
        });
    }

    /// <summary>
    /// Updates conversation-scoped settings. Currently the only setting is
    /// <see cref="ConversationSettingsRequest.RequireApproval"/> — the human-in-the-loop gate.
    /// Toggling while a decision is pending is allowed (the pending state persists).
    /// </summary>
    [HttpPatch("{id}/settings")]
    public async Task<IActionResult> UpdateSettings(
        string id,
        [FromBody] ConversationSettingsRequest request,
        CancellationToken cancellationToken)
    {
        var conv = await _store.GetAsync(id, cancellationToken);
        if (conv == null) return NotFound();

        if (request.RequireApproval is bool value)
            conv.RequireApproval = value;

        await _store.UpdateAsync(conv, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Clears a pending decision without approving or rejecting. Used when the user wants to
    /// walk away from the paused turn — the previously committed plan (if any) is unchanged
    /// and future turns become unblocked.
    /// </summary>
    [HttpDelete("{id}/pending")]
    public async Task<IActionResult> CancelPending(string id, CancellationToken cancellationToken)
    {
        // Acquire the lock so we don't fight an in-flight decision request.
        IAsyncDisposable lockHandle;
        try
        {
            lockHandle = await _locks.AcquireAsync(id, cancellationToken);
        }
        catch (ConversationBusyException)
        {
            return Conflict(ApiError.From(ErrorCodes.ConversationBusy, "Conversation is currently processing."));
        }

        await using (lockHandle)
        {
            var conv = await _store.GetAsync(id, cancellationToken);
            if (conv == null) return NotFound();
            if (conv.PendingDecision == null) return NoContent();

            conv.PendingDecision = null;
            await _store.UpdateAsync(conv, cancellationToken);
            return NoContent();
        }
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
        => await _store.DeleteAsync(id, cancellationToken) ? NoContent() : NotFound();

    /// <summary>
    /// Returns the plan diff for turn <paramref name="turnIndex"/>: current plan at that
    /// turn vs the plan state immediately before it. Used by the right-pane Full/Diff
    /// toggle to render deltas for historical turns without replaying the stream.
    ///
    /// Response codes:
    ///  404 — unknown conversation OR <paramref name="turnIndex"/> out of range.
    ///  200 — <see cref="PlanDiffDto"/> payload; its <c>kind</c> field distinguishes
    ///        "no_previous_plan" (first plan-changing turn), "no_change" (Clarify /
    ///        OffTopic / Reaudit that approved as-is), and "changed".
    /// </summary>
    [HttpGet("{id}/turns/{turnIndex:int}/diff")]
    public async Task<ActionResult<PlanDiffDto>> GetTurnDiff(
        string id,
        int turnIndex,
        CancellationToken cancellationToken)
    {
        if (turnIndex < 0)
            return BadRequest(ApiError.From(
                ErrorCodes.ValidationMessageTooShort,
                "turnIndex must be non-negative."));

        var conv = await _store.GetAsync(id, cancellationToken);
        if (conv == null) return NotFound();
        if (turnIndex >= conv.Turns.Count) return NotFound();

        var previous = ReconstructPlanAt(conv, turnIndex - 1);
        var current = ReconstructPlanAt(conv, turnIndex);

        var diff = _planDiff.Compute(previous, current);
        return Ok(PlanDiffDto.From(diff));
    }

    /// <summary>
    /// Rebuilds the state of <see cref="Conversation.LatestPlan"/> as of the end of
    /// turn <paramref name="turnIndex"/>. Walks forward through turns, overwriting the
    /// tracked plan whenever a plan-changing route (anything except Clarify / OffTopic)
    /// emitted a new assistant message at <c>History[2*turn+1]</c>.
    ///
    /// A negative <paramref name="turnIndex"/> means "before any turn ran" and returns
    /// <c>null</c> — this is what callers pass for the first turn's "previous" state.
    /// </summary>
    private static string? ReconstructPlanAt(Conversation conv, int turnIndex)
    {
        if (turnIndex < 0) return null;

        string? plan = null;
        for (int i = 0; i <= turnIndex && i < conv.Turns.Count; i++)
        {
            var route = conv.Turns[i].Route;
            if (route == TurnRoute.Clarify || route == TurnRoute.OffTopic)
                continue;

            var assistantMsgIndex = 2 * i + 1;
            if (assistantMsgIndex < conv.History.Count)
                plan = conv.History[assistantMsgIndex].Text;
        }
        return plan;
    }

    [HttpPost("{id}/messages")]
    [EnableRateLimiting("plan")]
    public async Task<ActionResult<ConversationTurnApiResponse>> SendMessage(
        string id,
        [FromBody] ConversationMessageRequest request,
        CancellationToken cancellationToken)
    {
        IAsyncDisposable? lockHandle;
        try
        {
            lockHandle = await _locks.AcquireAsync(id, cancellationToken);
        }
        catch (ConversationBusyException)
        {
            return Conflict(ApiError.From(
                ErrorCodes.ConversationBusy,
                "Conversation is currently processing another message. Wait for it to finish and try again."));
        }

        await using (lockHandle)
        {
            var conv = await _store.GetAsync(id, cancellationToken);
            if (conv == null) return NotFound();

            // Block new turns while a decision is outstanding — client must resolve or cancel
            // the pending state before sending another message.
            if (conv.PendingDecision != null)
                return Conflict(ApiError.From(
                    ErrorCodes.PendingDecisionOpen,
                    "This conversation has a pending decision. Approve, reject, or cancel it before sending a new message.",
                    new Dictionary<string, object?>
                    {
                        ["pendingDecision"] = PendingDecisionDto.From(conv.PendingDecision)
                    }));

            var stopwatch = Stopwatch.StartNew();

            try
            {
                var (chatClient, provider, model) = ChatClientFactory.CreateWithAutoDetect(request.Provider);
                var service = BuildService(chatClient, provider.ToString(), model);

                var result = await service.ContinueConversationAsync(conv, request.Message, cancellationToken);
                await _store.UpdateAsync(conv, cancellationToken);
                stopwatch.Stop();

                return Ok(new ConversationTurnApiResponse
                {
                    Success = result.Success,
                    Route = result.Route.ToString().ToLowerInvariant(),
                    AgentsRun = TravelPlannerService.AgentNamesFor(result.Route).Select(n => n.ToLowerInvariant()).ToList(),
                    Plan = result.Route == TurnRoute.Clarify || result.Route == TurnRoute.OffTopic
                        ? null
                        : result.TravelPlan,
                    AssistantReply = result.AssistantReply,
                    PendingDecision = result.PendingDecision != null ? PendingDecisionDto.From(result.PendingDecision) : null,
                    Error = result.Error,
                    ProcessingTimeSeconds = stopwatch.Elapsed.TotalSeconds,
                    Provider = provider.ToString(),
                    Model = model
                });
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("ANTHROPIC_API_KEY"))
            {
                _logger.LogWarning("Anthropic API key not configured: {Message}", ex.Message);
                return BadRequest(ApiError.From(
                    ErrorCodes.ProviderNotConfigured,
                    "Anthropic API key not configured. Use provider=ollama or set ANTHROPIC_API_KEY."));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Conversation turn failed");
                return StatusCode(500, ApiError.From(ErrorCodes.InternalError, ex.Message));
            }
        }
    }

    [HttpGet("{id}/messages/stream")]
    [EnableRateLimiting("plan")]
    [Produces("text/event-stream")]
    public async Task StreamMessage(
        string id,
        [FromQuery] string? message,
        [FromQuery] string? provider,
        [FromQuery] string? turnId,
        [FromQuery] long? lastEventId,
        CancellationToken cancellationToken)
    {
        Response.Headers.Append("Cache-Control", "no-cache");
        Response.Headers.Append("Connection", "keep-alive");
        Response.ContentType = "text/event-stream";

        // Resume path — client already knows a turnId from a prior init event. Skip
        // validation, lock, pending-decision gate: those were enforced when the turn
        // originally started. Just subscribe from the client's last-known event id.
        if (!string.IsNullOrEmpty(turnId))
        {
            await ResumeStreamAsync(id, turnId, lastEventId ?? 0, cancellationToken);
            return;
        }

        // Query-param validation — [FromQuery] doesn't run model validation
        if (string.IsNullOrWhiteSpace(message) || message.Length < 10)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await SendSseEvent("error", new { agent = "system", status = "error", content = "Message must be at least 10 characters." });
            return;
        }
        if (message.Length > 2000)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await SendSseEvent("error", new { agent = "system", status = "error", content = "Message must not exceed 2000 characters." });
            return;
        }

        // Acquire the per-conversation lock before opening the stream — if busy, return 409
        // with no SSE preamble so the client's fetch sees a normal HTTP error.
        IAsyncDisposable lockHandle;
        try
        {
            lockHandle = await _locks.AcquireAsync(id, cancellationToken);
        }
        catch (ConversationBusyException)
        {
            Response.StatusCode = StatusCodes.Status409Conflict;
            Response.ContentType = "application/json";
            var payload = JsonSerializer.Serialize(ApiError.From(
                ErrorCodes.ConversationBusy,
                "Conversation is currently processing another message. Wait for it to finish and try again."),
                SseJsonOptions);
            await Response.WriteAsync(payload, cancellationToken);
            return;
        }

        // From here lock ownership is in flight: if we fail before handing it to the
        // broker we must dispose it ourselves; after broker.Start takes it the broker
        // disposes on runner completion.
        var lockOwned = true;
        try
        {
            var conv = await _store.GetAsync(id, cancellationToken);
            if (conv == null)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                await SendSseEvent("error", new { agent = "system", status = "error", content = "Conversation not found." });
                return;
            }

            // Same gate as POST: block until pending decision is resolved.
            if (conv.PendingDecision != null)
            {
                Response.StatusCode = StatusCodes.Status409Conflict;
                Response.ContentType = "application/json";
                var payload = JsonSerializer.Serialize(ApiError.From(
                    ErrorCodes.PendingDecisionOpen,
                    "This conversation has a pending decision. Approve, reject, or cancel it before sending a new message.",
                    new Dictionary<string, object?>
                    {
                        ["pendingDecision"] = PendingDecisionDto.From(conv.PendingDecision)
                    }),
                    SseJsonOptions);
                await Response.WriteAsync(payload, cancellationToken);
                return;
            }

            IChatClient chatClient;
            string providerName, model;
            try
            {
                (chatClient, var pe, model) = ChatClientFactory.CreateWithAutoDetect(provider);
                providerName = pe.ToString();
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("ANTHROPIC_API_KEY"))
            {
                _logger.LogWarning("Anthropic API key not configured: {Message}", ex.Message);
                Response.StatusCode = StatusCodes.Status400BadRequest;
                await SendSseEvent("error", new { agent = "system", status = "error", content = "Anthropic API key not configured." });
                return;
            }

            var newTurnId = Guid.NewGuid().ToString("N");
            var planBefore = conv.LatestPlan;

            // Hand the lock to the broker — pipeline continues in background past
            // this request's end, lock stays held until the pipeline fully commits.
            var buffer = _broker.Start(id, newTurnId, lockHandle, async buf =>
            {
                var initPayload = JsonSerializer.Serialize(new ConversationInitEventData
                {
                    Provider = providerName,
                    Model = model,
                    ConversationId = conv.Id,
                    TurnId = newTurnId
                }, SseJsonOptions);
                await buf.AppendAsync("init", initPayload, buf.Cancellation.Token);

                var service = BuildService(chatClient, providerName, model);
                var turnStopwatch = System.Diagnostics.Stopwatch.StartNew();
                TurnRoute? lastSeenRoute = null;
                try
                {
                    await foreach (var progress in service.ContinueConversationStreamingAsync(conv, message, buf.Cancellation.Token))
                    {
                        if (progress.Status == ProgressStatus.Routed && progress.Route is { } r) lastSeenRoute = r;
                        await EmitProgressToBufferAsync(buf, progress, planBefore);
                    }
                    await _store.UpdateAsync(conv, buf.Cancellation.Token);
                    var completePayload = JsonSerializer.Serialize(new TravelPlanProgressEvent
                    {
                        Agent = "system",
                        Status = "completed",
                        ProgressPercent = 100
                    }, SseJsonOptions);
                    await buf.AppendAsync("complete", completePayload, buf.Cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("Conversation stream cancelled for {ConversationId}", conv.Id);
                    // TravelPlannerService.LogTurnCompleted never fires on iterator
                    // cancellation (OCE escapes the yield loop before the final log emit),
                    // so the IMetricsRecorder call it hosts is bypassed. Emit here from
                    // the broker runner so conversation_turns_total{outcome="cancelled"}
                    // actually gets a sample. Route is captured from the Routed SSE event
                    // as the pipeline progressed; "unknown" if cancellation arrived before
                    // the router classified. Token counts are null — we don't have access
                    // to TravelPlannerService's internal TokenCountingChatClient here, and
                    // a cancelled turn's token spend is partial anyway.
                    turnStopwatch.Stop();
                    _metrics.TurnCompleted(
                        route: lastSeenRoute?.ToString().ToLowerInvariant() ?? "unknown",
                        provider: (providerName ?? "unknown").ToLowerInvariant(),
                        outcome: "cancelled",
                        durationSeconds: turnStopwatch.Elapsed.TotalSeconds,
                        inputTokens: null,
                        outputTokens: null);
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Conversation stream error for {ConversationId}", conv.Id);
                    var errPayload = JsonSerializer.Serialize(new TravelPlanProgressEvent
                    {
                        Agent = "system",
                        Status = "error",
                        Content = ex.Message
                    }, SseJsonOptions);
                    await buf.AppendAsync("error", errPayload, CancellationToken.None);
                    throw;
                }
            });
            lockOwned = false;

            await StreamToResponseAsync(buffer, 0, cancellationToken);
        }
        finally
        {
            if (lockOwned) await lockHandle.DisposeAsync();
        }
    }

    /// <summary>
    /// SSE-based resolver for a pending decision. Approve = Aggregator runs and emits
    /// PlanFinal. Reject with feedback + replan = a synthetic Replan turn streams next.
    /// Reject without replan = a short clarify-style event, plan unchanged.
    /// </summary>
    [HttpGet("{id}/decision/stream")]
    [EnableRateLimiting("plan")]
    [Produces("text/event-stream")]
    public async Task StreamDecision(
        string id,
        [FromQuery] bool approve,
        [FromQuery] string? feedback,
        [FromQuery] bool replan,
        [FromQuery] string? provider,
        [FromQuery] string? turnId,
        [FromQuery] long? lastEventId,
        CancellationToken cancellationToken)
    {
        Response.Headers.Append("Cache-Control", "no-cache");
        Response.Headers.Append("Connection", "keep-alive");
        Response.ContentType = "text/event-stream";

        if (!string.IsNullOrEmpty(turnId))
        {
            await ResumeStreamAsync(id, turnId, lastEventId ?? 0, cancellationToken);
            return;
        }

        if (!string.IsNullOrEmpty(feedback) && feedback.Length > 2000)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await SendSseEvent("error", new { agent = "system", status = "error", content = "Feedback must not exceed 2000 characters." });
            return;
        }

        IAsyncDisposable lockHandle;
        try
        {
            lockHandle = await _locks.AcquireAsync(id, cancellationToken);
        }
        catch (ConversationBusyException)
        {
            Response.StatusCode = StatusCodes.Status409Conflict;
            Response.ContentType = "application/json";
            var payload = JsonSerializer.Serialize(ApiError.From(
                ErrorCodes.ConversationBusy,
                "Conversation is currently processing another request."),
                SseJsonOptions);
            await Response.WriteAsync(payload, cancellationToken);
            return;
        }

        var lockOwned = true;
        try
        {
            var conv = await _store.GetAsync(id, cancellationToken);
            if (conv == null)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                await SendSseEvent("error", new { agent = "system", status = "error", content = "Conversation not found." });
                return;
            }

            if (conv.PendingDecision == null)
            {
                Response.StatusCode = StatusCodes.Status400BadRequest;
                await SendSseEvent("error", new { agent = "system", status = "error", content = "No pending decision to resolve." });
                return;
            }

            IChatClient chatClient;
            string providerName, model;
            try
            {
                (chatClient, var pe, model) = ChatClientFactory.CreateWithAutoDetect(provider);
                providerName = pe.ToString();
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Decision resolution failed for {ConversationId}", conv.Id);
                Response.StatusCode = StatusCodes.Status400BadRequest;
                await SendSseEvent("error", new { agent = "system", status = "error", content = ex.Message });
                return;
            }

            var newTurnId = Guid.NewGuid().ToString("N");
            var planBefore = conv.LatestPlan;

            var buffer = _broker.Start(id, newTurnId, lockHandle, async buf =>
            {
                var initPayload = JsonSerializer.Serialize(new ConversationInitEventData
                {
                    Provider = providerName,
                    Model = model,
                    ConversationId = conv.Id,
                    TurnId = newTurnId
                }, SseJsonOptions);
                await buf.AppendAsync("init", initPayload, buf.Cancellation.Token);

                var service = BuildService(chatClient, providerName, model);
                var turnStopwatch = System.Diagnostics.Stopwatch.StartNew();
                TurnRoute? lastSeenRoute = null;
                try
                {
                    await foreach (var progress in service.ResolveDecisionStreamingAsync(
                        conv, approve, feedback, replan, buf.Cancellation.Token))
                    {
                        if (progress.Status == ProgressStatus.Routed && progress.Route is { } r) lastSeenRoute = r;
                        await EmitProgressToBufferAsync(buf, progress, planBefore);
                    }
                    await _store.UpdateAsync(conv, buf.Cancellation.Token);
                    var completePayload = JsonSerializer.Serialize(new TravelPlanProgressEvent
                    {
                        Agent = "system",
                        Status = "completed",
                        ProgressPercent = 100
                    }, SseJsonOptions);
                    await buf.AppendAsync("complete", completePayload, buf.Cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("Decision stream cancelled for {ConversationId}", conv.Id);
                    // Same bypass as the message stream: LogTurnCompleted (and its
                    // IMetricsRecorder.TurnCompleted call) never fires on iterator
                    // cancellation. Emit the cancelled-outcome sample here so dashboards
                    // reflect user-initiated cancels on the decision path too.
                    turnStopwatch.Stop();
                    _metrics.TurnCompleted(
                        route: lastSeenRoute?.ToString().ToLowerInvariant() ?? "unknown",
                        provider: (providerName ?? "unknown").ToLowerInvariant(),
                        outcome: "cancelled",
                        durationSeconds: turnStopwatch.Elapsed.TotalSeconds,
                        inputTokens: null,
                        outputTokens: null);
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Decision stream error for {ConversationId}", conv.Id);
                    var errPayload = JsonSerializer.Serialize(new TravelPlanProgressEvent
                    {
                        Agent = "system",
                        Status = "error",
                        Content = ex.Message
                    }, SseJsonOptions);
                    await buf.AppendAsync("error", errPayload, CancellationToken.None);
                    throw;
                }
            });
            lockOwned = false;

            await StreamToResponseAsync(buffer, 0, cancellationToken);
        }
        finally
        {
            if (lockOwned) await lockHandle.DisposeAsync();
        }
    }

    /// <summary>
    /// Cancels the active turn on this conversation. Idempotent — returns 204 whether
    /// a turn was cancelled or there was nothing to cancel. The pipeline sees cancellation
    /// mid-flight, rolls back any un-persisted mutation, and the broker's finally block
    /// releases the conversation lock so a new turn can start.
    /// </summary>
    [HttpDelete("{id}/active-turn")]
    public IActionResult CancelActiveTurn(string id)
    {
        _broker.Cancel(id);
        return NoContent();
    }

    /// <summary>
    /// Shared resume path for both message + decision streams. Looks up the turn via
    /// the broker (active or in the retention window) and subscribes from the client's
    /// last-known id. Returns:
    ///   410 Gone — turn id unknown / aged out of retention. Client must give up and
    ///              let the user start fresh; the committed conversation state is
    ///              authoritative at that point.
    ///   200     — SSE stream, replaying buffered events after <paramref name="afterEventId"/>
    ///              then yielding live events until the turn finishes.
    /// </summary>
    private async Task ResumeStreamAsync(string conversationId, string turnId, long afterEventId, CancellationToken ct)
    {
        var buffer = _broker.Find(conversationId, turnId);
        if (buffer == null)
        {
            Response.StatusCode = StatusCodes.Status410Gone;
            Response.ContentType = "application/json";
            var payload = JsonSerializer.Serialize(ApiError.From(
                ErrorCodes.TurnNotResumable,
                "That turn is no longer available for replay. Reload to see the committed state."),
                SseJsonOptions);
            await Response.WriteAsync(payload, ct);
            return;
        }
        await StreamToResponseAsync(buffer, afterEventId, ct);
    }

    /// <summary>
    /// Core subscriber loop. Pulls envelopes off the buffer and writes them with their
    /// authoritative <see cref="SseEnvelope.Id"/> as the SSE <c>id:</c> field — the
    /// value the client echoes back as <c>lastEventId</c> on resume.
    ///
    /// Does NOT cancel the pipeline on <paramref name="requestCt"/>: the token only
    /// affects THIS subscriber's unwind. The pipeline keeps running under the
    /// broker-owned cancellation token so another reconnect can pick up where this
    /// one dropped.
    /// </summary>
    private async Task StreamToResponseAsync(TurnBuffer buffer, long afterEventId, CancellationToken requestCt)
    {
        await RunWithKeepAliveAsync(async () =>
        {
            try
            {
                await foreach (var env in buffer.SubscribeAsync(afterEventId, requestCt))
                {
                    await WriteEnvelopeAsync(env);
                }
            }
            catch (OperationCanceledException)
            {
                // Subscriber disconnect — expected on page unload / navigation.
            }
        }, requestCt);
    }

    private async Task WriteEnvelopeAsync(SseEnvelope env)
    {
        await _writeLock.WaitAsync();
        try
        {
            await Response.WriteAsync($"id: {env.Id}\n");
            await Response.WriteAsync($"event: {env.Event}\n");
            await Response.WriteAsync($"data: {env.Payload}\n\n");
            await Response.Body.FlushAsync();
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>
    /// Fanout helper — maps a MAF-side <see cref="TravelPlanProgress"/> to a serialized
    /// SSE envelope and appends it to the turn buffer. The broker fans it out to every
    /// subscriber (plus the ring buffer for late-reconnect replay).
    /// </summary>
    private async Task EmitProgressToBufferAsync(TurnBuffer buffer, TravelPlanProgress progress, string? planBefore)
    {
        var ct = buffer.Cancellation.Token;
        switch (progress.Status)
        {
            case ProgressStatus.Routed when progress.Route is { } route:
                await AppendAsync(buffer, "route", new RouteEventData
                {
                    Route = route.ToString().ToLowerInvariant(),
                    AgentsToRun = TravelPlannerService.AgentNamesFor(route).Select(n => n.ToLowerInvariant()).ToList()
                }, ct);
                break;

            case ProgressStatus.Starting:
                await AppendAsync(buffer, "agent-start", new TravelPlanProgressEvent
                {
                    Agent = progress.CurrentAgent.ToLowerInvariant(),
                    Status = "started",
                    ProgressPercent = progress.ProgressPercent
                }, ct);
                break;

            case ProgressStatus.Processing:
                await AppendAsync(buffer, "content", new TravelPlanProgressEvent
                {
                    Agent = progress.CurrentAgent.ToLowerInvariant(),
                    Status = "processing",
                    Content = progress.PartialOutput,
                    ProgressPercent = progress.ProgressPercent
                }, ct);
                break;

            case ProgressStatus.Completed when progress.CurrentAgent != "Complete":
                await AppendAsync(buffer, "agent-complete", new TravelPlanProgressEvent
                {
                    Agent = progress.CurrentAgent.ToLowerInvariant(),
                    Status = "completed",
                    ProgressPercent = progress.ProgressPercent
                }, ct);
                break;

            case ProgressStatus.Error:
                await AppendAsync(buffer, "error", new TravelPlanProgressEvent
                {
                    Agent = progress.CurrentAgent.ToLowerInvariant(),
                    Status = "error",
                    Content = progress.PartialOutput,
                    ProgressPercent = progress.ProgressPercent
                }, ct);
                break;

            case ProgressStatus.PlanFinal:
                var currentPlan = progress.PartialOutput ?? string.Empty;
                var diff = _planDiff.Compute(planBefore, currentPlan);
                await AppendAsync(buffer, "plan-final", new PlanFinalEventData
                {
                    Plan = currentPlan,
                    ChangeSummary = progress.ChangeSummary,
                    Diff = PlanDiffDto.From(diff)
                }, ct);
                break;

            case ProgressStatus.Clarified:
                await AppendAsync(buffer, "clarified", new { reply = progress.PartialOutput ?? string.Empty }, ct);
                break;

            case ProgressStatus.ApprovalRequired when progress.PendingDecision is { } pd:
                await AppendAsync(buffer, "approval-required", PendingDecisionDto.From(pd), ct);
                break;

            case ProgressStatus.Completed:
                // Terminal event — the caller appends its own "complete" wrapper.
                break;
        }
    }

    private static Task AppendAsync<T>(TurnBuffer buffer, string eventType, T payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, SseJsonOptions);
        return buffer.AppendAsync(eventType, json, ct);
    }

    private TravelPlannerService BuildService(IChatClient chatClient, string? providerName = null, string? modelName = null)
    {
        // Opt-in cheaper router — only built if ROUTER_PROVIDER or ROUTER_MODEL is set.
        // Otherwise the main client handles route classification (existing behavior).
        var router = ChatClientFactory.CreateRouterClientIfConfigured();
        return new TravelPlannerService(
            chatClient, _researchTools, _travelTools, _serviceLogger, providerName, modelName,
            routerChatClient: router?.Client,
            metrics: _metrics);
    }

    private async Task SendSseEvent<T>(string eventType, T data)
    {
        var json = JsonSerializer.Serialize(data, SseJsonOptions);
        await _writeLock.WaitAsync();
        try
        {
            await Response.WriteAsync($"event: {eventType}\n");
            await Response.WriteAsync($"data: {json}\n\n");
            await Response.Body.FlushAsync();
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>
    /// Runs the SSE body while a background ping loop emits <c>: keep-alive</c> comment
    /// frames every <see cref="KeepAliveInterval"/>. The comment is invisible to browser
    /// EventSource consumers but keeps nginx / cloudflare / whatever reverse proxy from
    /// timing out an idle stream during long agent phases.
    /// </summary>
    private async Task RunWithKeepAliveAsync(Func<Task> body, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var keepAlive = KeepAlivePumpAsync(cts.Token);
        try
        {
            await body();
        }
        finally
        {
            cts.Cancel();
            try { await keepAlive; } catch { /* swallow cancellation from pump */ }
        }
    }

    private async Task KeepAlivePumpAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(KeepAliveInterval);
            while (await timer.WaitForNextTickAsync(ct))
            {
                await _writeLock.WaitAsync(ct);
                try
                {
                    // Comment frame per SSE spec: lines starting with `:` are ignored by clients.
                    await Response.WriteAsync(": keep-alive\n\n", ct);
                    await Response.Body.FlushAsync(ct);
                }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                finally { _writeLock.Release(); }
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
    }
}
