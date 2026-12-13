// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BigCityPerformance.Core;
using Game.Agents;
using Game.City;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;

namespace BigCityPerformance.Diagnostics
{
    /// <summary>
    /// Writes to the log, once a city has loaded, how many people moved away in each of the last game months and for which of
    /// the game's reasons. The game counts both (CitizensMovedAway, and MovedAwayReason by reason) and keeps the whole history
    /// in the save, so one load shows the months before the mod and since. People stopped leaving a player's city with most of
    /// it asleep (Discord, 13 December 2026: about 1,500 a month against 8,000 to 11,000 before), and the reasons show which of
    /// the game's checks no longer reaches them.
    /// </summary>
    internal static class MovedAwayLog
    {
        private const int Months = 12;

        private static readonly (string Name, MoveAwayReason Reason)[] Reasons =
        {
            ("unhappy", MoveAwayReason.NotHappy),
            ("no money", MoveAwayReason.NoMoney),
            ("no adults", MoveAwayReason.NoAdults),
            ("no home found", MoveAwayReason.NoSuitableProperty),
            ("left before moving in", MoveAwayReason.TripNeedNotMovedIn),
        };

        internal static void Write(World world)
        {
            var stats = world.GetOrCreateSystemManaged<CityStatisticsSystem>();
            var all = MonthsOf(stats, StatisticType.CitizensMovedAway, 0, out bool cumulative);
            if (all.Length == 0)
            {
                Mod.Logger.Info("Moved away: the city's statistics don't cover a whole game month yet.");
                return;
            }
            var byReason = Reasons.Select(reason => MonthsOf(stats, StatisticType.MovedAwayReason, (int)reason.Reason, out _)).ToArray();
            var text = new StringBuilder($"Moved away in each of the last {all.Length} game months, oldest first, with the game's reasons "
                + $"(its own statistics, kept {(cumulative ? "as a running total" : "by the month")}). {ReasonsKept(stats)}:");
            for (int month = 0; month < all.Length; month++)
            {
                int back = all.Length - 1 - month;
                text.Append($"\n  {(back == 0 ? "the month to now" : back == 1 ? "1 month before" : back + " months before")}: {all[month]:N0} people;");
                for (int at = 0; at < Reasons.Length; at++)
                {
                    // Lined up from the newest month: a reason first counted later has fewer months.
                    int index = byReason[at].Length - all.Length + month;
                    text.Append($" {Reasons[at].Name} {(index >= 0 ? byReason[at][index].ToString("N0") : "-")}");
                    text.Append(at < Reasons.Length - 1 ? "," : ".");
                }
            }
            Mod.Logger.Info(text.ToString());
        }

        /// <summary>
        /// How far back the game's count by reason goes, or which reasons it doesn't count. It keeps one only for the reasons its
        /// data lists (MoveAwayStatistic), and a city saved before a count existed only has it from when it was first loaded
        /// with it, so a reason can show "-" for every month.
        /// </summary>
        private static string ReasonsKept(CityStatisticsSystem stats)
        {
            var lookup = stats.GetLookup();
            var entities = stats.EntityManager;
            var notCounted = new List<string>();
            int longest = 0;
            foreach (var (name, reason) in Reasons)
            {
                var key = new CityStatisticsSystem.StatisticsKey(StatisticType.MovedAwayReason, (int)reason);
                if (!lookup.IsCreated || !lookup.TryGetValue(key, out var entity) || entity == Entity.Null) { notCounted.Add(name); continue; }
                if (entities.HasBuffer<CityStatistic>(entity)) longest = System.Math.Max(longest, entities.GetBuffer<CityStatistic>(entity, true).Length);
            }
            return $"The game's count by reason goes back {longest / (float)StatisticMonths.PerMonth:F1} game months"
                + (notCounted.Count == 0 ? "" : $"; not counted by the game: {string.Join(", ", notCounted)}");
        }

        private static int[] MonthsOf(CityStatisticsSystem stats, StatisticType type, int parameter, out bool cumulative)
        {
            cumulative = IsCumulative(stats, type, parameter);
            int[] totals;
            using (var data = stats.GetStatisticDataArray(type, parameter)) totals = data.ToArray();
            return StatisticMonths.Monthly(totals, cumulative, Months);
        }

        private static bool IsCumulative(CityStatisticsSystem stats, StatisticType type, int parameter)
        {
            var lookup = stats.GetLookup();
            var key = new CityStatisticsSystem.StatisticsKey(type, parameter);
            if (!lookup.IsCreated || !lookup.TryGetValue(key, out var entity) || entity == Entity.Null) return false;
            var entities = stats.EntityManager;
            if (!entities.HasComponent<PrefabRef>(entity)) return false;
            var prefab = entities.GetComponentData<PrefabRef>(entity).m_Prefab;
            return entities.HasComponent<StatisticsData>(prefab)
                && entities.GetComponentData<StatisticsData>(prefab).m_CollectionType == StatisticCollectionType.Cumulative;
        }

        /// <summary>
        /// For the status line: people moved away in about the last game month, with the game's reasons. A city saved before
        /// the game counted reasons has them only from when it was loaded with the count (a 1M test city: none at all), so the
        /// log has them as they build up, as well as after the next load.
        /// </summary>
        internal static string LastMonth(CityStatisticsSystem stats) =>
            $"moved away in the last game month {Recent(stats, StatisticType.CitizensMovedAway, 0):N0} ("
            + string.Join(", ", Reasons.Select(reason => $"{reason.Name} {Recent(stats, StatisticType.MovedAwayReason, (int)reason.Reason):N0}")) + ")";

        /// <summary>
        /// The month up to the game's last statistics tick, from its buffer as it is: for a statistic kept by the month, the newest
        /// entry's total; for a running total, that less the total a month before. New events wait in the game's queue until the
        /// next tick (every 8,192 frames), which adds them to the open entry and opens the next, so between ticks the open entry
        /// holds nothing.
        /// </summary>
        private static long Recent(CityStatisticsSystem stats, StatisticType type, int parameter)
        {
            var lookup = stats.GetLookup();
            var key = new CityStatisticsSystem.StatisticsKey(type, parameter);
            var entities = stats.EntityManager;
            if (!lookup.IsCreated || !lookup.TryGetValue(key, out var entity) || entity == Entity.Null
                || !entities.HasBuffer<CityStatistic>(entity)) return 0;
            var buffer = entities.GetBuffer<CityStatistic>(entity, true);
            if (buffer.Length == 0) return 0;
            double recent = buffer[buffer.Length - 1].m_TotalValue;
            if (IsCumulative(stats, type, parameter)) recent -= buffer[System.Math.Max(0, buffer.Length - 1 - StatisticMonths.PerMonth)].m_TotalValue;
            return (long)System.Math.Round(recent);
        }
    }
}
