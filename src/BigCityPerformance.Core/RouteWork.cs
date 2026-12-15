// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
using System.Collections.Generic;

namespace BigCityPerformance.Core
{
    /// <summary>Route-finding work per part of the game between two readings of the game's running totals.</summary>
    public static class RouteWork
    {
        /// <summary>
        /// Each part's requests, failed requests and share of the work since <paramref name="before"/>, the most work first.
        /// The game's totals only grow until a save loads, when they start again: a total below its earlier reading counts from 0.
        /// </summary>
        public static List<(string Name, long Requests, long Failed, double Share)> Since(
            IReadOnlyDictionary<string, (long Requests, long Successes, double Work)> before,
            IReadOnlyDictionary<string, (long Requests, long Successes, double Work)> now)
        {
            var rows = new List<(string Name, long Requests, long Failed, double Work)>();
            double total = 0;
            foreach (var pair in now)
            {
                var then = before.TryGetValue(pair.Key, out var earlier) && earlier.Requests <= pair.Value.Requests ? earlier : default;
                long requests = pair.Value.Requests - then.Requests;
                if (requests <= 0) continue;
                double work = System.Math.Max(0, pair.Value.Work - then.Work);
                rows.Add((pair.Key, requests, System.Math.Max(0, requests - (pair.Value.Successes - then.Successes)), work));
                total += work;
            }
            rows.Sort((a, b) => b.Work.CompareTo(a.Work));
            var result = new List<(string Name, long Requests, long Failed, double Share)>(rows.Count);
            foreach (var row in rows) result.Add((row.Name, row.Requests, row.Failed, total > 0 ? row.Work / total : 0));
            return result;
        }
    }
}
