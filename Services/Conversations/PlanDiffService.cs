using DiffPlex;
using DiffPlex.Chunkers;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace LocalAgentTravelPlanner.Services.Conversations;

/// <summary>
/// Computes a human-readable diff between two plan snapshots (markdown).
///
/// Called from the plan-final SSE emission and from the GET turns/{n}/diff endpoint.
/// Line-level by default — markdown headings/bullets map one-to-one with lines, so a
/// line diff is both correct and legible. Word-level is layered inside each
/// Modified line via a second DiffPlex pass so prose rewrites don't flash whole
/// paragraphs as changed.
///
/// Pure and stateless; safe to register as singleton. No persistence — callers that
/// want to cache a computed diff must do so themselves.
/// </summary>
public interface IPlanDiffService
{
    PlanDiff Compute(string? previousPlan, string? currentPlan);
}

/// <summary>
/// Immutable diff result.
/// <see cref="Kind"/> steers the client:
///   NoPreviousPlan — first plan-changing turn in the conversation; render current as pure addition.
///   NoChange — a Reaudit that approved without touching the plan; nothing to show.
///   Changed — at least one line differs; render <see cref="Lines"/>.
/// <see cref="Unified"/> is a GNU-ish unified diff for CLI/export use.
/// </summary>
public sealed record PlanDiff(
    PlanDiffKind Kind,
    IReadOnlyList<PlanDiffLine> Lines,
    string Unified,
    PlanDiffStats Stats);

public enum PlanDiffKind
{
    NoPreviousPlan,
    NoChange,
    Changed
}

public sealed record PlanDiffStats(int Added, int Removed, int Modified, int Unchanged);

/// <summary>
/// One rendered line in the diff view.
/// <see cref="Op"/> is Context / Added / Removed / Modified. Modified means the line
/// existed in both snapshots but changed; <see cref="InlineWords"/> carries the
/// word-level sub-diff for syntax-highlighting the specific tokens that moved.
/// InlineWords is non-null only when Op == Modified.
/// </summary>
public sealed record PlanDiffLine(
    PlanDiffOp Op,
    string Text,
    IReadOnlyList<PlanDiffWord>? InlineWords = null);

public enum PlanDiffOp
{
    Context,
    Added,
    Removed,
    Modified
}

public sealed record PlanDiffWord(PlanDiffOp Op, string Text);

public sealed class PlanDiffService : IPlanDiffService
{
    // DiffPlex builders are thread-safe once constructed. Share one instance.
    private static readonly InlineDiffBuilder LineBuilder =
        new(new Differ());

    // Word-level inside Modified lines. WordChunker splits on whitespace + punctuation,
    // which keeps prose diffs readable but preserves punctuation as its own token.
    private static readonly InlineDiffBuilder WordBuilder =
        new(new Differ());

    private static readonly WordChunker WordChunker = new();

    public PlanDiff Compute(string? previousPlan, string? currentPlan)
    {
        var curr = currentPlan ?? string.Empty;

        // No prior plan — client renders the current plan as a pure "addition" view.
        // Spelling this out as a dedicated Kind means the client never needs to guess
        // the intent from an all-Added diff (which would also match a plan that
        // happened to replace every line).
        if (string.IsNullOrEmpty(previousPlan))
        {
            var addedLines = SplitLines(curr)
                .Select(l => new PlanDiffLine(PlanDiffOp.Added, l))
                .ToList();
            return new PlanDiff(
                PlanDiffKind.NoPreviousPlan,
                addedLines,
                BuildUnified(string.Empty, curr),
                new PlanDiffStats(addedLines.Count, 0, 0, 0));
        }

        if (string.Equals(previousPlan, curr, StringComparison.Ordinal))
        {
            return new PlanDiff(
                PlanDiffKind.NoChange,
                Array.Empty<PlanDiffLine>(),
                string.Empty,
                new PlanDiffStats(0, 0, 0, SplitLines(curr).Length));
        }

        var lineModel = LineBuilder.BuildDiffModel(previousPlan, curr);

        // DiffPlex's InlineDiffBuilder only emits Inserted / Deleted / Unchanged — no
        // "Modified". We synthesize a Modified pair when a Deleted line is immediately
        // followed by an Inserted line and they share enough signal to look like a
        // rewrite rather than two independent edits. The threshold (shared prefix OR
        // > 30% shared tokens) keeps obvious rewrites paired without over-collapsing
        // genuinely independent changes.
        var synthesized = PairModifications(lineModel.Lines);
        var stats = Count(synthesized);

        return new PlanDiff(
            PlanDiffKind.Changed,
            synthesized,
            BuildUnified(previousPlan, curr),
            stats);
    }

    private static List<PlanDiffLine> PairModifications(IReadOnlyList<DiffPiece> raw)
    {
        var result = new List<PlanDiffLine>(raw.Count);
        for (var i = 0; i < raw.Count; i++)
        {
            var piece = raw[i];
            // Pair a Deleted immediately followed by an Inserted — treat as a Modified
            // line iff they look like a rewrite. Otherwise leave both as independent ops.
            if (piece.Type == ChangeType.Deleted
                && i + 1 < raw.Count
                && raw[i + 1].Type == ChangeType.Inserted
                && LooksLikeRewrite(piece.Text ?? string.Empty, raw[i + 1].Text ?? string.Empty))
            {
                var inlineWords = ComputeInlineWordDiff(piece.Text ?? string.Empty, raw[i + 1].Text ?? string.Empty);
                result.Add(new PlanDiffLine(
                    PlanDiffOp.Modified,
                    raw[i + 1].Text ?? string.Empty,
                    inlineWords));
                i++; // consume the paired Inserted
                continue;
            }

            result.Add(piece.Type switch
            {
                ChangeType.Inserted => new PlanDiffLine(PlanDiffOp.Added, piece.Text ?? string.Empty),
                ChangeType.Deleted => new PlanDiffLine(PlanDiffOp.Removed, piece.Text ?? string.Empty),
                _ => new PlanDiffLine(PlanDiffOp.Context, piece.Text ?? string.Empty)
            });
        }
        return result;
    }

    private static bool LooksLikeRewrite(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;

        // Cheap heuristic 1: shared markdown prefix (e.g. "- " or "### ") means both
        // sides are the same structural element with different content — a rewrite.
        if (a.Length >= 2 && b.Length >= 2 && a[..2] == b[..2]) return true;

        // Heuristic 2: Jaccard-ish token overlap. Expensive-ish but bounded by line length.
        var tokensA = Tokenize(a);
        var tokensB = Tokenize(b);
        if (tokensA.Count == 0 || tokensB.Count == 0) return false;

        var intersect = 0;
        foreach (var t in tokensA)
            if (tokensB.Contains(t)) intersect++;

        var union = tokensA.Count + tokensB.Count - intersect;
        return union > 0 && (double)intersect / union > 0.3;
    }

    private static HashSet<string> Tokenize(string s) =>
        s.Split(new[] { ' ', '\t', ',', '.', ';', ':', '-', '(', ')', '[', ']' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
         .Select(t => t.ToLowerInvariant())
         .ToHashSet();

    private static IReadOnlyList<PlanDiffWord> ComputeInlineWordDiff(string before, string after)
    {
        var model = WordBuilder.BuildDiffModel(before, after, ignoreWhitespace: false, ignoreCase: false, WordChunker);
        return model.Lines
            .Where(l => !string.IsNullOrEmpty(l.Text))
            .Select(l => l.Type switch
            {
                ChangeType.Inserted => new PlanDiffWord(PlanDiffOp.Added, l.Text!),
                ChangeType.Deleted => new PlanDiffWord(PlanDiffOp.Removed, l.Text!),
                _ => new PlanDiffWord(PlanDiffOp.Context, l.Text!)
            })
            .ToList();
    }

    private static PlanDiffStats Count(IEnumerable<PlanDiffLine> lines)
    {
        int added = 0, removed = 0, modified = 0, unchanged = 0;
        foreach (var l in lines)
        {
            switch (l.Op)
            {
                case PlanDiffOp.Added: added++; break;
                case PlanDiffOp.Removed: removed++; break;
                case PlanDiffOp.Modified: modified++; break;
                case PlanDiffOp.Context: unchanged++; break;
            }
        }
        return new PlanDiffStats(added, removed, modified, unchanged);
    }

    private static string[] SplitLines(string s) =>
        s.Replace("\r\n", "\n").Split('\n');

    private static string BuildUnified(string before, string after)
    {
        // Keep it human-readable, not strictly GNU — no @@ hunk headers (callers can
        // regenerate if they ever need one). The textual form here is for export +
        // debug; the rendered UI uses PlanDiff.Lines.
        var sb = new System.Text.StringBuilder();
        var model = LineBuilder.BuildDiffModel(before, after);
        foreach (var line in model.Lines)
        {
            var prefix = line.Type switch
            {
                ChangeType.Inserted => "+",
                ChangeType.Deleted => "-",
                _ => " "
            };
            sb.Append(prefix).Append(line.Text ?? string.Empty).Append('\n');
        }
        return sb.ToString();
    }
}
