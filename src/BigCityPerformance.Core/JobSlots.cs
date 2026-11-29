// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
namespace BigCityPerformance.Core
{
    /// <summary>Open jobs by education level (0 to 4), handed out one person at a time.</summary>
    public static class JobSlots
    {
        /// <summary>
        /// Takes one of <paramref name="open"/> for someone with this education level, the way the game's own job search
        /// looks: from their own level down to the first level with a job open. People take jobs below their education, never
        /// above it. False when none is open at or below it.
        /// </summary>
        public static bool Take(int[] open, int level)
        {
            for (int at = System.Math.Min(level, open.Length - 1); at >= 0; at--)
            {
                if (open[at] <= 0) continue;
                open[at]--;
                return true;
            }
            return false;
        }
    }
}
