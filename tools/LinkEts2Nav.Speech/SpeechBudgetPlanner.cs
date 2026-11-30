using LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.Speech;

// Parts are ordered and can repeat in a recording. Each distinct input is synthesized at most once.
internal sealed record BudgetPhrase(GenerationCandidate Usage, string[] Parts)
{
    internal string Text => Usage.Text;

    internal static BudgetPhrase From(GenerationCandidate candidate)
    {
        string text = candidate.Text;
        var parts = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (!Boundary(i)) continue;
            int end = i + 1;
            while (end < text.Length && (Boundary(end) || "”’）)]」』".Contains(text[end]))) end++;
            string piece = text[start..end].Trim();
            if (piece.Any(char.IsLetterOrDigit)) { parts.Add(piece); start = end; }
            i = end - 1;
        }
        if (start < text.Length && text[start..].Trim() is { Length: > 0 } tail)
        {
            if (!tail.Any(char.IsLetterOrDigit)) return new(candidate, []);
            parts.Add(tail);
        }
        return new(candidate, parts.Count > 1 ? parts.ToArray() : []);

        bool Boundary(int index)
        {
            char c = text[index];
            if ("；。！？;!?".Contains(c)) return true;
            // A period can belong to a road name ("St. Louis"), a decimal or an abbreviation.
            return c is ',' or '，' && !(index > 0 && index + 1 < text.Length && char.IsDigit(text[index - 1]) && char.IsDigit(text[index + 1]));
        }
    }
}

// Empty inputs retain an already verified complete file from the selected pack.
internal sealed record BudgetRecording(string Text, bool Composed, string[] Inputs);

internal static class SpeechBudgetPlanner
{
    internal static BudgetRecording[] Select(BudgetPhrase[] phrases, IReadOnlyDictionary<string, bool> retained,
        IReadOnlyDictionary<string, long> costs, long budget, CancellationToken token)
    {
        var ordered = phrases.OrderByDescending(p => p.Usage.PlayedCount).ThenByDescending(p => p.Usage.PreparationMilliseconds)
            .ThenBy(p => p.Text, StringComparer.Ordinal).ToArray();
        var shared = ordered.Where(row => !retained.ContainsKey(row.Text))
            .SelectMany(row => row.Parts.Distinct(StringComparer.Ordinal))
            .GroupBy(part => part, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

        // Compare whole-first and shared-clause plans. Both follow the same ranking
        // and end as soon as the next cue cannot be covered.
        var whole = Evaluate(preferShared: false);
        var composed = Evaluate(preferShared: true);
        return composed.Score > whole.Score ? composed.Recordings : whole.Recordings;

        (BudgetRecording[] Recordings, decimal Score) Evaluate(bool preferShared)
        {
            var acquired = new HashSet<string>(StringComparer.Ordinal);
            var recordings = new List<BudgetRecording>();
            long remaining = budget;
            decimal score = 0;
            foreach (var row in ordered)
            {
                token.ThrowIfCancellationRequested();
                if (retained.TryGetValue(row.Text, out bool recordedAsParts))
                {
                    recordings.Add(new(row.Text, recordedAsParts, []));
                    continue;
                }

                long wholeCost = acquired.Contains(row.Text) ? 0 : costs[row.Text];
                var uniqueParts = row.Parts.Distinct(StringComparer.Ordinal).ToArray();
                long? partCost = uniqueParts.Length == 0 ? null : uniqueParts.Where(part => !acquired.Contains(part)).Sum(part => costs[part]);
                bool useParts = partCost <= remaining && (wholeCost > remaining ||
                    (preferShared && wholeCost > 0 && partCost <= wholeCost && uniqueParts.Any(shared.Contains)));
                if (!useParts && wholeCost > remaining) break;

                string[] inputs = useParts ? row.Parts : [row.Text];
                remaining -= useParts ? partCost!.Value : wholeCost;
                acquired.UnionWith(inputs);
                recordings.Add(new(row.Text, useParts, inputs));
                score += row.Usage.PlayedCount * (useParts ? 1m : 2m);
            }
            return (recordings.ToArray(), score);
        }
    }
}
