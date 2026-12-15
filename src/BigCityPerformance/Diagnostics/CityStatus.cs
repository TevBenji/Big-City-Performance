// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
using System.Collections.Generic;
using System.Linq;
using BigCityPerformance.Core;
using Game.Pathfind;
using Game.Simulation;
using Unity.Entities;

namespace BigCityPerformance.Diagnostics
{
    /// <summary>
    /// A second status line every five minutes: what the city wants, how its people find work and which parts of the game the
    /// route finder works for, so a log from a city bigger than any tested here shows what changes at that size (a player with
    /// a 3-million-person city, 14 December 2026: demand and the route finder act differently past 750,000). It only reads the
    /// game's own figures, each part on its own, so one that fails is logged and leaves the others.
    /// </summary>
    internal static class CityStatus
    {
        private static Dictionary<string, (long Requests, long Successes, double Work)> routesBefore =
            new Dictionary<string, (long Requests, long Successes, double Work)>();

        /// <summary>A save loaded: the game starts its route totals again, and so does the line.</summary>
        internal static void Reset() => routesBefore.Clear();

        internal static string Line(World world)
        {
            var parts = new List<string>();
            Part(parts, "demand", () => Demand(world));
            Part(parts, "homes", () => Homes(world));
            Part(parts, "jobs", () => Jobs(world));
            Part(parts, "route finding", () => Routes(world));
            return string.Join("; ", parts);
        }

        private static void Part(List<string> parts, string name, System.Func<string> read)
        {
            try
            {
                string text = read();
                if (!string.IsNullOrEmpty(text)) parts.Add(text);
            }
            catch (System.Exception exception)
            {
                Mod.Logger.Error(exception, $"Big City Performance: the status line's {name} failed");
            }
        }

        /// <summary>Where the game's demand bars head (its CityInfoUISystem: each bar moves toward these, out of 100).</summary>
        private static string Demand(World world)
        {
            var residential = world.GetExistingSystemManaged<ResidentialDemandSystem>();
            var commercial = world.GetExistingSystemManaged<CommercialDemandSystem>();
            var industrial = world.GetExistingSystemManaged<IndustrialDemandSystem>();
            if (residential == null || commercial == null || industrial == null) return "";
            var homes = residential.buildingDemand;
            return $"demand (where the game's bars head, of 100): residential low {homes.x}, medium {homes.y}, high {homes.z}, "
                + $"commercial {commercial.buildingDemand}, industrial {System.Math.Max(industrial.industrialBuildingDemand, industrial.storageBuildingDemand)}, "
                + $"office {industrial.officeBuildingDemand}; the game's household demand {residential.householdDemand}";
        }

        /// <summary>
        /// Homes free for rent out of all homes, by density, as the game counts them for its demand (CountResidentialPropertySystem:
        /// a building on the market counts each home nobody rents, so a half-empty building counts its empty homes).
        /// </summary>
        private static string Homes(World world)
        {
            var count = world.GetExistingSystemManaged<CountResidentialPropertySystem>();
            if (count == null) return "";
            var free = count.FreeProperties;
            var total = count.TotalProperties;
            return $"free homes low {free.x} of {total.x}, medium {free.y} of {total.y}, high {free.z} of {total.z}";
        }

        private static string Jobs(World world)
        {
            var parts = new List<string>();
            var counts = world.GetExistingSystemManaged<CountHouseholdDataSystem>();
            if (counts != null) parts.Add($"unemployment {counts.UnemploymentRate:F1}%, homeless households {counts.HomelessHouseholdCount}");
            var workplaces = world.GetExistingSystemManaged<CountWorkplacesSystem>();
            if (workplaces != null)
            {
                var free = workplaces.GetFreeWorkplaces();
                parts.Add($"open jobs {free.TotalCount} of {workplaces.GetTotalWorkplaces().TotalCount} (by education, least first: {free[0]}/{free[1]}/{free[2]}/{free[3]}/{free[4]})");
            }
            var dormancy = People.DormancySystem.Instance;
            if (dormancy != null) parts.Add($"kept awake for work {dormancy.KeptForWork}, woken for work since the game started {People.DormancySystem.WokenForWork}");
            return string.Join(", ", parts);
        }

        /// <summary>
        /// The route finder's work since the last line by the part of the game that asked, from the game's own running totals
        /// (PathfindResultSystem.queryStats: requests, those that found a route, and each search's share of the road graph).
        /// </summary>
        private static string Routes(World world)
        {
            var stats = world.GetExistingSystemManaged<PathfindResultSystem>()?.queryStats;
            if (stats == null) return "";
            var now = new Dictionary<string, (long Requests, long Successes, double Work)>();
            foreach (var pair in stats)
            {
                string name = pair.Key.m_System?.ToString() ?? "unknown";
                name = name.Substring(name.LastIndexOf('.') + 1);
                now.TryGetValue(name, out var sum);
                now[name] = (sum.Requests + pair.Value.m_QueryCount, sum.Successes + pair.Value.m_SuccessCount, sum.Work + pair.Value.m_GraphTraversal);
            }
            var rows = RouteWork.Since(routesBefore, now);
            // The first line after a load counts from the load, when the game starts its totals again.
            string since = routesBefore.Count == 0 ? "since the city loaded" : "since the last line";
            routesBefore = now;
            if (rows.Count == 0) return $"route finding {since}: none";
            return $"route finding {since}: {rows.Sum(row => row.Requests)} requests, {rows.Sum(row => row.Failed)} failed; most of the work: "
                + string.Join(", ", rows.Take(3).Select(row => $"{row.Name} {row.Share * 100:F0}% ({row.Requests} requests, {row.Failed} failed)"));
        }
    }
}
