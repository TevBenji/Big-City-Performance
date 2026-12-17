// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
using BigCityPerformance.Core;
using Game;
using Game.Pathfind;
using Game.Simulation;
using HarmonyLib;
using Unity.Entities;
using UnityEngine.Scripting;

namespace BigCityPerformance.Routes
{
    /// <summary>
    /// Once per rendered frame: watches how close the simulation clock is to the earliest open route deadline, and from that
    /// sets how much longer new route requests may take (<see cref="DeadlinePolicy"/>) and how often job hunting may start
    /// (<see cref="ThrottlePolicy"/>). The patches below read both.
    /// </summary>
    public sealed partial class RouteDeadlineSystem : GameSystemBase
    {
        /// <summary>Read by the GetQueue patch on the main thread; 1 means the game's own deadlines.</summary>
        internal static int Stretch = 1;

        internal static readonly ThrottlePolicy Throttle = new ThrottlePolicy();
        internal static uint FrameIndex;

#if BCP_DEV
        // The test runner turns each part off on its own, to measure what each one does.
        internal static bool DevNoStretch, DevNoThrottle;
#endif

        private readonly DeadlinePolicy policy = new DeadlinePolicy();
        private SimulationSystem simulation;
        private PathfindResultSystem results;
        private PathfindSetupSystem setup;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            results = World.GetOrCreateSystemManaged<PathfindResultSystem>();
            setup = World.GetOrCreateSystemManaged<PathfindSetupSystem>();
        }

        // A status line in the log every five minutes of play, so a session can be looked back on.
        private const float StatusSeconds = 300f;
        private float statusStart = -1f;
        private uint statusFrame;
        private int statusFrames;

        private void Status()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            statusFrames++;
            if (statusStart < 0f || simulation.frameIndex < statusFrame) { statusStart = now; statusFrame = simulation.frameIndex; statusFrames = 0; return; }
            float seconds = now - statusStart;
            if (seconds < StatusSeconds) return;
            var dormancy = People.DormancySystem.Instance;
            Mod.Logger.Info($"Status: game speed {(simulation.frameIndex - statusFrame) / 60f / seconds:F2}x of normal (speed button {simulation.selectedSpeed}), {statusFrames / seconds:F0} fps; "
                + $"route requests waiting {results.pendingRequestCount + setup.pendingRequestCount}, deadline stretch {Stretch}, search throttle {Throttle.Level}; "
                + (dormancy == null ? "" : $"asleep {dormancy.SleepingHouseholds} households ({dormancy.SleepingCitizens} people), {dormancy.SleepingAtStops} at stops; "
                    + $"woken to leave since the game started: no adults {Woken(LeaveReason.NoAdults)}, unhappy {Woken(LeaveReason.Unhappy)}, "
                    + $"no money {Woken(LeaveReason.Broke)}, rent above income {Woken(LeaveReason.RentOverIncome)}; woken at the end of a life {Woken(LeaveReason.OldAge)} (kept awake for these now {dormancy.KeptToLeave}); ")
                + $"sleepers' shopping last game hour {People.ShopTwin.LastSales} sales ({People.ShopTwin.LastSpent} money of the {People.ShopTwin.LastBudget} they had to spend)"
                + MovedAway() + ".");
            Mod.Logger.Info("Status (city): " + Diagnostics.CityStatus.Line(World) + ".");
            statusStart = now;
            statusFrame = simulation.frameIndex;
            statusFrames = 0;
        }

        private static int Woken(LeaveReason reason) => People.DormancySystem.WokenToLeave[(int)reason];

        /// <summary>The moved-away part of the status line; a failure there is logged and never stops this system's update.</summary>
        private string MovedAway()
        {
            var stats = World.GetExistingSystemManaged<CityStatisticsSystem>();
            if (stats == null) return "";
            try { return "; " + Diagnostics.MovedAwayLog.LastMonth(stats); }
            catch (System.Exception exception)
            {
                Mod.Logger.Error(exception, "Big City Performance: the moved-away count failed");
                return "";
            }
        }

        [Preserve]
        protected override void OnUpdate()
        {
            FrameIndex = simulation.frameIndex;
            Status();
            if (Mod.Settings == null || !Mod.Settings.KeepClockRunning)
            {
                Reset();
                return;
            }
            // Paused: nothing is waiting on the clock, so leave both as they are.
            if (simulation.selectedSpeed <= 0f) return;
            long? margin = null;
            if (results.pendingRequestCount > 0 || setup.pendingRequestCount > 0)
            {
                uint deadline = results.pendingSimulationFrame < setup.pendingSimulationFrame ? results.pendingSimulationFrame : setup.pendingSimulationFrame;
                margin = (long)deadline - simulation.frameIndex;
            }
            policy.Update(margin);
            Throttle.Update(margin);
            Stretch = policy.Stretch;
#if BCP_DEV
            if (DevNoStretch) Stretch = 1;
            if (DevNoThrottle) Throttle.Reset();
#endif
        }

        private void Reset()
        {
            policy.Reset();
            Throttle.Reset();
            Stretch = 1;
        }

        [Preserve]
        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            Reset();
            statusStart = -1f;
            Diagnostics.CityStatus.Reset();
            SearchThrottle.PatchOtherMods(World);
        }
    }

    /// <summary>
    /// Gives each new queue of route requests <see cref="RouteDeadlineSystem.Stretch"/> times the frames the game asked for. One
    /// patch point for every system that asks for routes (all of them go through GetQueue).
    /// </summary>
    [HarmonyPatch(typeof(PathfindSetupSystem), nameof(PathfindSetupSystem.GetQueue))]
    internal static class GetQueuePatch
    {
        /// <summary>People's own trips, which come in waves (commutes at each hour); everyone else keeps a shorter limit.</summary>
        private static readonly System.Collections.Generic.HashSet<System.Type> PeopleTrips = new System.Collections.Generic.HashSet<System.Type>
        {
            typeof(TripNeededSystem), typeof(ResidentAISystem), typeof(PersonalCarAISystem), typeof(LeisureSystem), typeof(TouristFindTargetSystem),
            typeof(FindJobSystem), typeof(FindSchoolSystem), typeof(HouseholdFindPropertySystem), typeof(ResourceBuyerSystem),
        };

        /// <summary>
        /// Public transport: the dispatch that sends a bus, train, ship or plane out of its depot to a line, and those vehicles
        /// finding their way. Stretched like any other search, a 1.7-million city's lines showed "not enough vehicles" with the
        /// option on and not off (a player's report, 19 November 2026): the game flags a line once its request for a vehicle has
        /// failed twice. They keep the game's own deadlines.
        /// </summary>
        private static readonly System.Collections.Generic.HashSet<System.Type> Transit = new System.Collections.Generic.HashSet<System.Type>
        {
            typeof(TransportVehicleDispatchSystem), typeof(TransportCarAISystem), typeof(TransportTrainAISystem), typeof(TransportWatercraftAISystem),
            typeof(TransportAircraftAISystem),
        };

        /// <summary>Dev only: transit searches are stretched like the rest, as before 0.3.14 (for comparing).</summary>
        internal static bool DevStretchTransit = false;

        // GetQueue only runs on the main thread, and a type's answer never changes, so names are compared once per type.
        private static readonly System.Collections.Generic.Dictionary<System.Type, bool> Answers = new System.Collections.Generic.Dictionary<System.Type, bool>();

        private static bool IsPeopleTrip(object system)
        {
            if (system == null) return false;
            var type = system.GetType();
            if (Answers.TryGetValue(type, out bool answer)) return answer;
            answer = PeopleTrips.Contains(type);
            if (!answer && OtherModSystems.AsksForPeoplesTrips(type.Name))
            {
                answer = true;
                Mod.Logger.Info($"Route requests from {type.FullName} count as people's trips.");
            }
            return Answers[type] = answer;
        }

        private static void Prefix(object system, ref int maxDelayFrames)
        {
            if (!DevStretchTransit && system != null && Transit.Contains(system.GetType())) return;
            int stretch = RouteDeadlineSystem.Stretch;
            if (stretch > DeadlinePolicy.OthersMost && !IsPeopleTrip(system)) stretch = DeadlinePolicy.OthersMost;
            if (stretch > 1) maxDelayFrames *= stretch;
        }
    }

    /// <summary>
    /// Lets the systems that start optional searches run only the updates the throttle allows:
    /// - CitizenFindJobSystem turns citizens into job seekers, each a wide route search (two thirds of the route-finder's work
    ///   in a million-person city);
    /// - TaxiDispatchSystem sends empty taxis looking for passengers across the map (about a fifth once job hunting is throttled).
    /// Single updates run, spread out (<see cref="ThrottlePolicy.Stride"/>), each serving one slice of citizens, and every slice
    /// gets its turn: nobody is skipped more than anyone else, everyone just looks less often while the route-finder is behind.
    /// Job hunting is never slowed past <see cref="ThrottlePolicy.JobStrideMost"/>, so open jobs keep getting filled.
    /// </summary>
    internal static class SearchThrottle
    {
        internal static readonly System.Type[] Systems = { typeof(CitizenFindJobSystem), typeof(TaxiDispatchSystem) };

        private static readonly System.Collections.Generic.Dictionary<System.Type, uint> Intervals = new System.Collections.Generic.Dictionary<System.Type, uint>();

        internal static void Patch(Harmony harmony)
        {
            var prefix = new HarmonyMethod(typeof(SearchThrottle), nameof(Prefix));
            foreach (var type in Systems) harmony.Patch(AccessTools.DeclaredMethod(type, "OnUpdate"), prefix: prefix);
        }

        private static bool otherModsPatched;

        /// <summary>Once, when a city loads and every mod's systems exist: mods that run their own copy of the job search get the same limit.</summary>
        internal static void PatchOtherMods(World world)
        {
            if (otherModsPatched) return;
            otherModsPatched = true;
            var harmony = new Harmony(Mod.HarmonyId);
            foreach (var system in world.Systems)
            {
                var type = system.GetType();
                if (!OtherModSystems.StartsJobSearches(type.Name)) continue;
                harmony.Patch(AccessTools.DeclaredMethod(type, "OnUpdate"), prefix: new HarmonyMethod(typeof(SearchThrottle), nameof(Prefix)));
                Mod.Logger.Info($"{type.FullName} searches a few at a time, like the game's own job search.");
            }
        }

        private static bool Prefix(GameSystemBase __instance)
        {
            var throttle = RouteDeadlineSystem.Throttle;
            if (throttle.Level == 0) return true;
            var type = __instance.GetType();
            if (!Intervals.TryGetValue(type, out uint frames))
                Intervals[type] = frames = (uint)System.Math.Max(1, __instance.GetUpdateInterval(SystemUpdatePhase.GameSimulation));
            long update = RouteDeadlineSystem.FrameIndex / frames;
            return __instance is TaxiDispatchSystem ? throttle.Runs(update) : throttle.Runs(update, ThrottlePolicy.JobStrideMost);
        }
    }
}
