using System.ComponentModel.DataAnnotations;
using LocalAgentTravelPlanner.Services.Conversations;

namespace LocalAgentTravelPlanner.Api.Models;

/// <summary>POST body for <c>/api/conversations/{id}/messages</c>.</summary>
public class ConversationMessageRequest
{
    [Required]
    [MinLength(10, ErrorMessage = "Message must be at least 10 characters")]
    [MaxLength(2000, ErrorMessage = "Message must not exceed 2000 characters")]
    public required string Message { get; init; }

    public string? Provider { get; init; }
}

public class CreateConversationResponse
{
    public required string Id { get; init; }
    public required DateTime CreatedAt { get; init; }
}

public class ConversationSummaryResponse
{
    public required string Id { get; init; }
    public string? Title { get; init; }
    public required DateTime LastActivity { get; init; }
}

public class ConversationDetailResponse
{
    public required string Id { get; init; }
    public string? Title { get; init; }
    public required IReadOnlyList<ConversationMessageDto> History { get; init; }
    public required IReadOnlyList<ConversationTurnDto> Turns { get; init; }
    public string? LatestPlan { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime LastActivity { get; init; }
    public required bool RequireApproval { get; init; }
    public PendingDecisionDto? PendingDecision { get; init; }
}

public class ConversationMessageDto
{
    public required string Role { get; init; } // "user" | "assistant"
    public required string Content { get; init; }
}

/// <summary>Per-turn metadata for frontend UI reconstruction on page refresh.</summary>
public class ConversationTurnDto
{
    public required int TurnIndex { get; init; }
    public required string Route { get; init; } // lowercase enum name
    public required IReadOnlyList<string> AgentsRun { get; init; }
    public required DateTime CreatedAt { get; init; }
    /// <summary>Per-agent output text (agent-name-lowercase -> markdown). Null if not captured.</summary>
    public IReadOnlyDictionary<string, string>? AgentOutputs { get; init; }
    public long? DurationMs { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }
    /// <summary>Aggregator's per-turn "what changed" bullet list. Only present on subset routes.</summary>
    public string? ChangeSummary { get; init; }
    /// <summary>Sum of input tokens across every LLM call this turn (null if provider did not report usage).</summary>
    public long? InputTokens { get; init; }
    /// <summary>Sum of output tokens across every LLM call this turn.</summary>
    public long? OutputTokens { get; init; }
}

public class ConversationTurnApiResponse
{
    public required bool Success { get; init; }
    public required string Route { get; init; }
    public required IReadOnlyList<string> AgentsRun { get; init; }
    public string? Plan { get; init; }
    public string? AssistantReply { get; init; }
    public string? Error { get; init; }
    public double ProcessingTimeSeconds { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    /// <summary>Set when the turn paused for user approval. Client must call the decision endpoint next.</summary>
    public PendingDecisionDto? PendingDecision { get; init; }
}

/// <summary>Serializable projection of <see cref="Services.Conversations.PendingDecision"/>.</summary>
public class PendingDecisionDto
{
    public required int TurnIndex { get; init; }
    public required string Route { get; init; }
    public required string UserMessage { get; init; }
    public required IReadOnlyList<string> AgentsRun { get; init; }
    public required IReadOnlyDictionary<string, string> AgentOutputs { get; init; }
    public string? AuditorVerdict { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required long UpstreamDurationMs { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }

    public static PendingDecisionDto From(PendingDecision src) => new()
    {
        TurnIndex = src.TurnIndex,
        Route = src.Route.ToString().ToLowerInvariant(),
        UserMessage = src.UserMessage,
        AgentsRun = src.AgentsRun,
        AgentOutputs = src.AgentOutputs,
        AuditorVerdict = src.AuditorVerdict,
        CreatedAt = src.CreatedAt,
        UpstreamDurationMs = src.UpstreamDurationMs,
        Provider = src.Provider,
        Model = src.Model
    };
}

/// <summary>Body for <c>POST /api/conversations/{id}/decision</c>.</summary>
public class ConversationDecisionRequest
{
    /// <summary><c>true</c> = approve and run Aggregator. <c>false</c> = reject.</summary>
    public required bool Approve { get; init; }

    /// <summary>Optional rejection feedback. Ignored on approve.</summary>
    [MaxLength(2000, ErrorMessage = "Feedback must not exceed 2000 characters")]
    public string? Feedback { get; init; }

    /// <summary>
    /// On reject, when <c>true</c> and <see cref="Feedback"/> is non-empty, immediately chain
    /// a synthetic Replan turn using the feedback as the new user message. Ignored on approve.
    /// </summary>
    public bool Replan { get; init; }
}

/// <summary>Body for <c>PATCH /api/conversations/{id}/settings</c>.</summary>
public class ConversationSettingsRequest
{
    public bool? RequireApproval { get; init; }
}

/// <summary>Payload for the <c>route</c> SSE event.</summary>
public class RouteEventData
{
    public required string Route { get; init; }
    public required IReadOnlyList<string> AgentsToRun { get; init; }
}

/// <summary>Payload for the <c>plan-final</c> SSE event.</summary>
public class PlanFinalEventData
{
    public required string Plan { get; init; }
    /// <summary>Optional "what changed" bullet list for subset-route follow-up turns.</summary>
    public string? ChangeSummary { get; init; }
    /// <summary>
    /// Line-level diff vs the plan at turn start. Non-null for every PlanFinal event;
    /// its <c>Kind</c> tells the client whether the current plan is a fresh addition
    /// (first plan-changing turn), a Reaudit that approved without edits, or a true
    /// change. Lets the client switch into Diff view without a follow-up round trip.
    /// </summary>
    public PlanDiffDto? Diff { get; init; }
}

/// <summary>
/// Wire-format of <see cref="LocalAgentTravelPlanner.Services.Conversations.PlanDiff"/>.
/// Flattened for straightforward JSON ergonomics on the frontend.
/// </summary>
public class PlanDiffDto
{
    /// <summary>"no_previous_plan" | "no_change" | "changed".</summary>
    public required string Kind { get; init; }
    public required IReadOnlyList<PlanDiffLineDto> Lines { get; init; }
    public required string Unified { get; init; }
    public required PlanDiffStatsDto Stats { get; init; }

    public static PlanDiffDto From(LocalAgentTravelPlanner.Services.Conversations.PlanDiff diff)
    {
        return new PlanDiffDto
        {
            Kind = diff.Kind switch
            {
                LocalAgentTravelPlanner.Services.Conversations.PlanDiffKind.NoPreviousPlan => "no_previous_plan",
                LocalAgentTravelPlanner.Services.Conversations.PlanDiffKind.NoChange => "no_change",
                _ => "changed"
            },
            Lines = diff.Lines.Select(l => new PlanDiffLineDto
            {
                Op = OpToString(l.Op),
                Text = l.Text,
                Inline = l.InlineWords?.Select(w => new PlanDiffWordDto
                {
                    Op = OpToString(w.Op),
                    Text = w.Text
                }).ToList()
            }).ToList(),
            Unified = diff.Unified,
            Stats = new PlanDiffStatsDto
            {
                Added = diff.Stats.Added,
                Removed = diff.Stats.Removed,
                Modified = diff.Stats.Modified,
                Unchanged = diff.Stats.Unchanged
            }
        };
    }

    private static string OpToString(LocalAgentTravelPlanner.Services.Conversations.PlanDiffOp op) =>
        op switch
        {
            LocalAgentTravelPlanner.Services.Conversations.PlanDiffOp.Added => "added",
            LocalAgentTravelPlanner.Services.Conversations.PlanDiffOp.Removed => "removed",
            LocalAgentTravelPlanner.Services.Conversations.PlanDiffOp.Modified => "modified",
            _ => "context"
        };
}

public class PlanDiffLineDto
{
    public required string Op { get; init; }
    public required string Text { get; init; }
    /// <summary>Non-null when <see cref="Op"/> == "modified"; carries the word-level sub-diff.</summary>
    public IReadOnlyList<PlanDiffWordDto>? Inline { get; init; }
}

public class PlanDiffWordDto
{
    public required string Op { get; init; }
    public required string Text { get; init; }
}

public class PlanDiffStatsDto
{
    public required int Added { get; init; }
    public required int Removed { get; init; }
    public required int Modified { get; init; }
    public required int Unchanged { get; init; }
}

/// <summary>Payload for the <c>init</c> SSE event on the conversation endpoint.</summary>
public class ConversationInitEventData
{
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required string ConversationId { get; init; }
    /// <summary>
    /// Server-assigned id for the turn. The client stashes it alongside the last
    /// delivered event id so a page reload can resume the stream by passing
    /// <c>?turnId={id}&amp;lastEventId={n}</c> back to the same endpoint.
    /// </summary>
    public required string TurnId { get; init; }
}
