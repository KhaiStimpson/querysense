using System;
using System.Collections.Generic;

namespace SqlLense.Text
{
    /// <summary>Finds "did you mean" candidates using case-insensitive optimal string alignment distance.</summary>
    public static class NameSuggester
    {
        public static IReadOnlyList<string> Suggest(string name, IEnumerable<string> candidates, int maxResults = 3)
        {
            if (string.IsNullOrEmpty(name))
            {
                return Array.Empty<string>();
            }

            // Allow roughly one edit per three characters, at least one and at most three.
            int threshold = Math.Min(3, Math.Max(1, name.Length / 3));
            List<(string Name, int Distance)> best = new List<(string Name, int Distance)>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string candidate in candidates)
            {
                if (candidate.Length == 0 || Math.Abs(candidate.Length - name.Length) > threshold || !seen.Add(candidate))
                {
                    continue;
                }

                int distance = Distance(name, candidate, threshold);
                if (distance <= threshold && !string.Equals(candidate, name, StringComparison.Ordinal))
                {
                    best.Add((candidate, distance));
                }
            }

            if (best.Count == 0)
            {
                return Array.Empty<string>();
            }

            best.Sort((a, b) => a.Distance != b.Distance
                ? a.Distance.CompareTo(b.Distance)
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            int count = Math.Min(maxResults, best.Count);
            string[] result = new string[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = best[i].Name;
            }

            return result;
        }

        /// <summary>Optimal string alignment distance, bailing out early once it exceeds <paramref name="max"/>.</summary>
        internal static int Distance(string a, string b, int max)
        {
            int n = a.Length;
            int m = b.Length;
            int[] prev2 = new int[m + 1];
            int[] prev = new int[m + 1];
            int[] curr = new int[m + 1];
            for (int j = 0; j <= m; j++)
            {
                prev[j] = j;
            }

            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                int rowMin = curr[0];
                char ca = char.ToUpperInvariant(a[i - 1]);
                for (int j = 1; j <= m; j++)
                {
                    char cb = char.ToUpperInvariant(b[j - 1]);
                    int cost = ca == cb ? 0 : 1;
                    int value = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
                    if (i > 1 && j > 1 && ca == char.ToUpperInvariant(b[j - 2]) && char.ToUpperInvariant(a[i - 2]) == cb)
                    {
                        value = Math.Min(value, prev2[j - 2] + 1);
                    }

                    curr[j] = value;
                    if (value < rowMin)
                    {
                        rowMin = value;
                    }
                }

                if (rowMin > max)
                {
                    return max + 1;
                }

                int[] tmp = prev2;
                prev2 = prev;
                prev = curr;
                curr = tmp;
            }

            return prev[m];
        }
    }
}
