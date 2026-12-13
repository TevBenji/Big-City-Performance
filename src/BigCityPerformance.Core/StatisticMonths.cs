// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.

namespace BigCityPerformance.Core
{
    /// <summary>
    /// Whole game months out of a city statistic's history, as the game keeps it (CityStatisticsSystem): one entry 32 times a
    /// game day, each with a total. For a statistic kept "Daily" the total is the sum of the 32 entries before it, so one game
    /// day (a month on the calendar); for one kept "Cumulative" it's everything so far, and a month is the difference of two
    /// totals 32 entries apart.
    /// </summary>
    public static class StatisticMonths
    {
        /// <summary>Entries the game adds a game day.</summary>
        public const int PerMonth = 32;

        /// <summary>
        /// Up to <paramref name="months"/> whole months, oldest first, the last ending at the newest entry. Fewer when the
        /// history is shorter: a month needs <see cref="PerMonth"/> entries before its end.
        /// </summary>
        public static int[] Monthly(int[] totals, bool cumulative, int months)
        {
            if (totals == null || months <= 0) return new int[0];
            int last = totals.Length - 1, have = 0;
            while (have < months && last - have * PerMonth >= PerMonth) have++;
            var result = new int[have];
            for (int back = 0; back < have; back++)
            {
                int end = last - back * PerMonth;
                result[have - 1 - back] = cumulative ? totals[end] - totals[end - PerMonth] : totals[end];
            }
            return result;
        }
    }
}
