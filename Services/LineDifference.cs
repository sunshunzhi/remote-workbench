namespace RemoteWorkbench.Services;

public sealed record LineDifference(int CurrentStart, int CurrentCount, int DraftStart, int DraftCount)
{
    public static List<LineDifference> Compare(string current, string draft)
    {
        var left = current.ReplaceLineEndings("\n").Split('\n');
        var right = draft.ReplaceLineEndings("\n").Split('\n');
        var changes = new List<LineDifference>();
        int l = 0, r = 0;
        while (l < left.Length || r < right.Length)
        {
            if (l < left.Length && r < right.Length && left[l] == right[r]) { l++; r++; continue; }
            int startL = l, startR = r;
            while (l < left.Length && r < right.Length && left[l] != right[r])
            {
                // Re-align nearby insertions/deletions without a quadratic whole-document diff.
                var added = Array.IndexOf(right, left[l], r + 1, Math.Min(32, right.Length - r - 1));
                var removed = Array.IndexOf(left, right[r], l + 1, Math.Min(32, left.Length - l - 1));
                if (added >= 0 && (removed < 0 || added - r <= removed - l)) r = added;
                else if (removed >= 0) l = removed;
                else { l++; r++; }
            }
            if (l == left.Length || r == right.Length) { l = left.Length; r = right.Length; }
            changes.Add(new(startL, l - startL, startR, r - startR));
        }
        return changes;
    }
}
