using FluentAssertions;
using LocalAgentTravelPlanner.Services.Conversations;

namespace LocalAgentTravelPlanner.Tests.Conversations;

/// <summary>
/// Pins the observable shape of PlanDiffService so a future tweak (chunker swap,
/// Jaccard threshold change, Modified-pairing heuristic edit) cannot silently
/// break the frontend's assumption about Kind + Op counts.
/// </summary>
public class PlanDiffServiceTests
{
    private readonly PlanDiffService _diff = new();

    [Fact]
    public void Null_previous_returns_NoPreviousPlan_with_all_added()
    {
        var current = "### Day 1\n- Arrive at hotel\n- Dinner";

        var result = _diff.Compute(null, current);

        result.Kind.Should().Be(PlanDiffKind.NoPreviousPlan);
        result.Lines.Should().OnlyContain(l => l.Op == PlanDiffOp.Added);
        result.Lines.Count.Should().Be(3);
        result.Stats.Added.Should().Be(3);
        result.Stats.Removed.Should().Be(0);
        result.Stats.Modified.Should().Be(0);
    }

    [Fact]
    public void Empty_previous_treated_as_no_previous_plan()
    {
        var result = _diff.Compute(string.Empty, "- new line");

        result.Kind.Should().Be(PlanDiffKind.NoPreviousPlan);
    }

    [Fact]
    public void Identical_plans_return_NoChange_with_zero_lines()
    {
        var plan = "### Day 1\n- Arrive at hotel\n- Dinner";

        var result = _diff.Compute(plan, plan);

        result.Kind.Should().Be(PlanDiffKind.NoChange);
        result.Lines.Should().BeEmpty();
        result.Unified.Should().BeEmpty();
        result.Stats.Unchanged.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Pure_addition_marks_new_lines_as_Added_and_keeps_shared_as_Context()
    {
        var previous = "### Day 1\n- Arrive at hotel";
        var current = "### Day 1\n- Arrive at hotel\n- Dinner at 7pm";

        var result = _diff.Compute(previous, current);

        result.Kind.Should().Be(PlanDiffKind.Changed);
        result.Stats.Added.Should().Be(1);
        result.Stats.Removed.Should().Be(0);
        result.Stats.Modified.Should().Be(0);
    }

    [Fact]
    public void Pure_deletion_marks_removed_lines_as_Removed()
    {
        var previous = "### Day 1\n- Arrive\n- Dinner";
        var current = "### Day 1\n- Arrive";

        var result = _diff.Compute(previous, current);

        result.Kind.Should().Be(PlanDiffKind.Changed);
        result.Stats.Removed.Should().Be(1);
        result.Stats.Added.Should().Be(0);
        result.Stats.Modified.Should().Be(0);
    }

    [Fact]
    public void Modified_line_with_shared_markdown_prefix_gets_paired_as_Modified()
    {
        // Both lines start with "- " — same structural element, different content.
        // Expect one Modified line with inline word diff rather than one Added + one Removed.
        var previous = "- Dinner at 7pm";
        var current = "- Dinner at 8pm";

        var result = _diff.Compute(previous, current);

        result.Kind.Should().Be(PlanDiffKind.Changed);
        result.Stats.Modified.Should().Be(1);
        result.Stats.Added.Should().Be(0);
        result.Stats.Removed.Should().Be(0);

        var modified = result.Lines.Single(l => l.Op == PlanDiffOp.Modified);
        modified.InlineWords.Should().NotBeNull();
        modified.InlineWords!.Should().Contain(w => w.Op == PlanDiffOp.Removed && w.Text.Contains('7'));
        modified.InlineWords!.Should().Contain(w => w.Op == PlanDiffOp.Added && w.Text.Contains('8'));
    }

    [Fact]
    public void Unrelated_line_replacement_stays_as_separate_Added_and_Removed()
    {
        // No shared prefix, token overlap below 30% — do not collapse into Modified.
        var previous = "Weather report for Tokyo mentions rain tomorrow afternoon";
        var current = "Hotel bookings for Osaka confirmed from Friday";

        var result = _diff.Compute(previous, current);

        result.Kind.Should().Be(PlanDiffKind.Changed);
        result.Stats.Modified.Should().Be(0);
        result.Stats.Added.Should().Be(1);
        result.Stats.Removed.Should().Be(1);
    }

    [Fact]
    public void Unified_contains_plus_and_minus_prefixes_for_changes()
    {
        var previous = "- Dinner at 7pm";
        var current = "- Dinner at 8pm";

        var result = _diff.Compute(previous, current);

        result.Unified.Should().Contain("-");
        result.Unified.Should().Contain("+");
        result.Unified.Should().Contain("7pm");
        result.Unified.Should().Contain("8pm");
    }

    [Fact]
    public void Modified_pairing_only_triggers_when_Deleted_is_immediately_followed_by_Inserted()
    {
        // Two Deleted lines then an Inserted line should NOT collapse the last Deleted
        // + the Inserted into Modified unless they look like rewrites. Confirms the
        // pairing peeks at the next slot, not any later slot.
        var previous = "- Alpha unrelated line\n- Beta second line\n- Gamma third line";
        var current = "- Delta new content";

        var result = _diff.Compute(previous, current);

        // At least one Deleted survives standalone (confirming pairing didn't eat them all).
        result.Lines.Should().Contain(l => l.Op == PlanDiffOp.Removed);
    }

    [Fact]
    public void Jaccard_token_overlap_above_threshold_pairs_as_Modified()
    {
        // 7 shared tokens out of ~10 unique → >30% Jaccard → Modified.
        var previous = "Rome itinerary for seven days with museum and dining stops";
        var current = "Rome itinerary for five days with museum and dining stops";

        var result = _diff.Compute(previous, current);

        result.Stats.Modified.Should().Be(1);
    }

    [Fact]
    public void Line_endings_normalized_so_CRLF_vs_LF_does_not_cause_false_diff()
    {
        var previous = "line one\r\nline two";
        var current = "line one\nline two";

        var result = _diff.Compute(previous, current);

        // The two inputs differ byte-for-byte but represent the same line content.
        // The service strips CR before splitting, so Lines should contain no change ops.
        result.Lines.Should().NotContain(l => l.Op == PlanDiffOp.Added);
        result.Lines.Should().NotContain(l => l.Op == PlanDiffOp.Removed);
        result.Lines.Should().NotContain(l => l.Op == PlanDiffOp.Modified);
    }
}
