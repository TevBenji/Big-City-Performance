// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
using System.Collections.Generic;
using System.Linq;

namespace BigCityPerformance.Core
{
    /// <summary>
    /// The slices of a performance report's chart: the game first, then the costliest mods, then the rest of the mods as one,
    /// so the chart never needs more colours than it has.
    /// </summary>
    public static class ReportSlices
    {
        /// <summary>
        /// <paramref name="byOwner"/> is milliseconds per step for each owner, the game under <paramref name="game"/>. The game
        /// keeps its slice even at zero; mods past the <paramref name="mods"/> costliest are summed as <paramref name="otherMods"/>.
        /// </summary>
        public static List<KeyValuePair<string, double>> Of(IDictionary<string, double> byOwner, string game, int mods, string otherMods)
        {
            byOwner.TryGetValue(game, out double gameMs);
            var slices = new List<KeyValuePair<string, double>> { new KeyValuePair<string, double>(game, gameMs) };
            var rest = byOwner.Where(pair => pair.Key != game).OrderByDescending(pair => pair.Value).ToList();
            slices.AddRange(rest.Take(mods));
            if (rest.Count > mods) slices.Add(new KeyValuePair<string, double>(otherMods, rest.Skip(mods).Sum(pair => pair.Value)));
            return slices;
        }
    }
}
