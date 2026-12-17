// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
using System.Collections.Generic;
using BigCityPerformance.Core;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Creatures;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using UnityEngine.Scripting;

namespace BigCityPerformance.People
{
    /// <summary>
    /// Simulates only a share of the city's households in detail; the rest sleep. A sleeping household (and its members) carries
    /// the entity system's Disabled tag, which every system skips, the game's own included: no trips, no searches, no updates.
    /// Its home and its jobs stay taken (buildings and companies still list it), so nobody moves in and the job market isn't
    /// flooded, and it all wakes in an instant. In a million-person city with 90% asleep, the clock ran at about normal speed,
    /// some 20 times faster than without (test runs, 7 November 2026).
    ///
    /// Households go to sleep once nobody is out: anyone on foot, riding or waiting for transport (a taxi hailed at the kerb
    /// included) keeps the household awake, so no car, vehicle or stop waits for someone who isn't there. Saves stay ordinary and load without the mod: sleepers are written as ordinary households (<see cref="SaveQueryPatch"/>).
    ///
    /// The game's own counts, wages and residential tax still cover sleepers (<see cref="SleeperBookkeeping"/>).
    ///
    /// Sleepers take turns: the ones asleep longest wake a few at a time, and the next top-up puts as many others to sleep, so
    /// every household gets its time awake (growing older, changing jobs, moving) about once every <see cref="RotationDays"/>
    /// game days, while the number awake stays at the limit.
    /// </summary>
    public sealed partial class DormancySystem : GameSystemBase
    {
        /// <summary>Rendered frames between top-ups: each is one batch of tag changes (a sync point), so not every frame.</summary>
        private const int TopUpFrames = 120;

        /// <summary>Game days for every sleeper to have had a turn awake.</summary>
        internal static float RotationDays = 2f;

        /// <summary>
        /// The most households woken in one top-up when the limit goes up or is switched off; the rest wake in the next top-ups.
        /// Woken all at once, tens of thousands asked for routes in the same moments and the clock stalled for minutes, with a
        /// wave of households moving out after (a player's tests with the automatic limit jumping as he changed speed, 25 November
        /// 2026). Several times what the turns awake wake in a top-up, so a step up still lands within minutes.
        /// </summary>
        internal const int MostWokenPerTopUp = 500;

        /// <summary>Dev only: a higher limit wakes the whole difference at once, as before 0.3.17 (for comparing).</summary>
        internal static bool DevWakeAtOnce = false;

        // A game day is 262,144 simulation frames.
        private const float FramesPerDay = 262144f;

        private readonly List<Entity> sleepingHouseholds = new List<Entity>();
        private readonly HashSet<Entity> sleepingSet = new HashSet<Entity>();
        private int sleepingCitizens, frames;
        private bool afterSave, wokeForSave;
        private EntityQuery households, homeless, waiting, asleep, removedAsleep, movingAsleep, joblessAwake, joblessAsleep, visitorParameters, birthParameters;
        private Game.Prefabs.PrefabSystem prefabs;
        private CountWorkplacesSystem workplaces;

        // Households with someone out of work who could take one of the open jobs: awake ones stay awake, sleeping ones wake
        // first (see FindJobHunters).
        private readonly HashSet<Entity> keptForWork = new HashSet<Entity>(), wakeForWork = new HashSet<Entity>();

        /// <summary>
        /// Top-ups from one look for job hunters to the next. A look goes through everyone out of work, sleepers included, and
        /// open jobs change slowly; the first top-up after a city loads looks.
        /// </summary>
        private const int TopUpsPerJobLook = 4;
        private int topUpsToJobLook;

        /// <summary>Dev only: people out of work sleep and wake like everyone else, as before 0.3.19 (for comparing).</summary>
        internal static bool DevNoJobHunt = false;

        /// <summary>For the test runner: households kept awake for work at the last top-up, and woken for it since the game started.</summary>
        internal int KeptForWork => keptForWork.Count;
        internal static int WokenForWork;

        // Only in a fully loaded city in play: sleeping people while a city loads lost track of them when loading finished
        // (test run, 7 November 2026).
        private bool ready;
        private readonly StopCrowds crowds = new StopCrowds();
        private SaveGameSystem saveGame;
        private CitySystem citySystem;
        private EndFrameBarrier endFrame;
        private SimulationSystem simulation;
        private uint lastRotation;
        private double rotationDue;

        /// <summary>Set by the save patch until the save is written: nobody goes to sleep or wakes while it is.</summary>
        internal static bool SaveInProgress;

        // The last entity woken; once it's awake, the whole batch is (one command buffer).
        private Entity wakeProbe;

        /// <summary>
        /// Set while the clock waits after a city loads: everyone loads awake, and in the first moments they asked for 15,000
        /// routes at once (test run, 8 November 2026). The clock starts once the first sleepers are asleep, or after
        /// <see cref="MostHoldFrames"/> frames whatever happens.
        /// </summary>
        internal static bool HoldClock;
        private const int MostHoldFrames = 90;
        private int heldFrames;
        private Entity sleepProbe;

        /// <summary>True once everyone woken has had the tag taken off.</summary>
        internal bool Awake => wakeProbe == Entity.Null || !EntityManager.Exists(wakeProbe) || !EntityManager.HasComponent<Disabled>(wakeProbe);
        internal static DormancySystem Instance;

        internal int SleepingHouseholds => sleepingHouseholds.Count;
        internal int SleepingCitizens => sleepingCitizens;

        /// <summary>
        /// The population's share in awake households. Counting sleepers' members against the game's population can go below
        /// zero: the game's count leaves some members out (test run, 8 November 2026); household counts are exact on both sides.
        /// </summary>
        internal int PeopleInDetail(int population)
        {
            int awake = households.CalculateEntityCount();
            int total = awake + sleepingHouseholds.Count;
            return total == 0 ? population : (int)((long)population * awake / total);
        }
        internal int SleepingAtStops => crowds.Asleep;
        /// <summary>Every household with a home, asleep or awake.</summary>
        internal int Households => households.CalculateEntityCount() + sleepingHouseholds.Count;
        internal bool Ready => ready;
        internal IReadOnlyList<Entity> SleepingHouseholdList => sleepingHouseholds;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            Instance = this;
            saveGame = World.GetOrCreateSystemManaged<SaveGameSystem>();
            endFrame = World.GetOrCreateSystemManaged<EndFrameBarrier>();
            citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            workplaces = World.GetOrCreateSystemManaged<CountWorkplacesSystem>();
            prefabs = World.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
            visitorParameters = GetEntityQuery(ComponentType.ReadWrite<Game.Prefabs.VisitorNotificationParameterData>());
            birthParameters = GetEntityQuery(ComponentType.ReadWrite<Game.Prefabs.CitizenParametersData>());
            households = GetEntityQuery(ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<HouseholdCitizen>(),
                ComponentType.Exclude<TouristHousehold>(), ComponentType.Exclude<CommuterHousehold>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            homeless = GetEntityQuery(ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<HouseholdCitizen>(), ComponentType.Exclude<PropertyRenter>(),
                ComponentType.Exclude<TouristHousehold>(), ComponentType.Exclude<CommuterHousehold>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            // Not someone who has hailed a taxi: the taxi they called waits for them in particular (see AllIndoors).
            waiting = GetEntityQuery(ComponentType.ReadOnly<Human>(), ComponentType.ReadOnly<Resident>(), ComponentType.ReadOnly<HumanCurrentLane>(),
                ComponentType.Exclude<CurrentVehicle>(), ComponentType.Exclude<RideNeeder>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            asleep = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Disabled>() },
                Any = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<Human>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            removedAsleep = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Disabled>(), ComponentType.ReadOnly<Deleted>() },
                Any = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<Human>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            movingAsleep = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Disabled>(), ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<MovingAway>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            // People the game's job search would send looking for work: no job, not at school, not ill. Asleep, also not already
            // looking: a search under way finishes while they sleep.
            joblessAwake = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<HouseholdMember>() },
                None = new[] { ComponentType.ReadOnly<Worker>(), ComponentType.ReadOnly<Game.Citizens.Student>(), ComponentType.ReadOnly<HealthProblem>(),
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            joblessAsleep = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<HouseholdMember>(), ComponentType.ReadOnly<Disabled>() },
                None = new[] { ComponentType.ReadOnly<Worker>(), ComponentType.ReadOnly<Game.Citizens.Student>(), ComponentType.ReadOnly<HealthProblem>(),
                    ComponentType.ReadOnly<HasJobSeeker>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            CreateLeaving();
            SleeperBookkeeping.Apply(World);
        }

        /// <summary>The most people simulated in detail; 0 = everyone (the game as it is).</summary>
        private static int Limit => Mod.Settings == null || !Mod.Settings.LimitPeople ? 0
            : Mod.Settings.AutoLimit ? ClockWatch.Auto.Limit : Mod.Settings.PeopleInDetail * 1000;

        /// <summary>The city's population as the game counts it, sleepers included (see <see cref="SleeperBookkeeping"/>).</summary>
        internal int Population()
        {
            var city = citySystem.City;
            return city != Entity.Null && EntityManager.HasComponent<Game.City.Population>(city) ? EntityManager.GetComponentData<Game.City.Population>(city).m_Population : 0;
        }

        [Preserve]
        protected override void OnUpdate()
        {
            if (SaveInProgress)
            {
                // Nothing changes until the game has written the save. If everyone was woken for it, they sleep again at once:
                // they're still at home.
                if (saveGame.Enabled) return;
                SaveInProgress = false;
                if (wokeForSave)
                {
                    wokeForSave = false;
                    frames = TopUpFrames;
                    afterSave = true;
                }
            }
            if (HoldClock) ReleaseClockOnceAsleep();
            if (!ready || ++frames < TopUpFrames) return;
            frames = 0;
            if (!DevKeepRemoved) WakeRemoved();
            WakeMovingAway();
            WakeSplitOffs();
            bool justSaved = afterSave;
            afterSave = false;
            int limit = Limit;
            int people = Population();
            int total = households.CalculateEntityCount() + sleepingHouseholds.Count;
            if (limit == 0 || people <= limit)
            {
                // No limit, or a city under it: nobody sleeps, at stops included (code review, 8 November 2026: they can be
                // the only sleepers). Households a batch at a time, then whoever is left with the tag.
                if (sleepingHouseholds.Count > 0 && !DevWakeAtOnce)
                {
                    WakeLongestAsleep(MostWokenPerTopUp);
                    // People asleep at stops keep waking in turn as the ones in front board: left alone until the last batch,
                    // they stood frozen for minutes (code review, 26 November 2026).
                    crowds.Update(EntityManager, waiting, endFrame.CreateCommandBuffer(), simulation.frameIndex, sleepNew: false);
                }
                else if (sleepingHouseholds.Count > 0 || crowds.Asleep > 0) WakeAll();
                StretchVisitorWait(total - sleepingHouseholds.Count, total);
                StretchBirthRate(total - sleepingHouseholds.Count, total);
                return;
            }
            float awake = (float)limit / people;
            int wanted = (int)(total * (1f - awake));
            if (--topUpsToJobLook <= 0)
            {
                topUpsToJobLook = TopUpsPerJobLook;
                FindJobHunters(total - wanted);
            }
            CheckSleepers(total - wanted);
            Rotate();
            // A higher limit (the setting, or the automatic limit finding room) wakes only the difference, longest asleep first:
            // waking everyone for every change churned the whole city (test run, 7 November 2026). A little slack, so drift in the
            // counts doesn't wake and re-sleep the same few households. A batch at a time (MostWokenPerTopUp).
            int over = sleepingHouseholds.Count - wanted;
            if (over > System.Math.Max(10, wanted / 50)) WakeLongestAsleep(DevWakeAtOnce ? over : System.Math.Min(over, MostWokenPerTopUp));
            else if (wanted > sleepingHouseholds.Count) Sleep(wanted - sleepingHouseholds.Count);
            StretchVisitorWait(total - sleepingHouseholds.Count, total);
            StretchBirthRate(total - sleepingHouseholds.Count, total);
            if (justSaved) Mod.Logger.Info($"Back asleep after the save: {sleepingHouseholds.Count} households ({sleepingCitizens} people).");
            crowds.Update(EntityManager, waiting, endFrame.CreateCommandBuffer(), simulation.frameIndex);
        }

        /// <summary>
        /// The game's wait before a park or other leisure place shows "No visitors", stretched by the share of households asleep
        /// (VisitorWait), from the prefab's own value every time so the stretch never builds on itself. Runs after the top-up's
        /// own sleep and wake (from the total before, because Disabled tags land at the end of the frame), so on the first frame
        /// after a city loads the wait is already stretched before the clock starts.
        /// </summary>
        private void StretchVisitorWait(int awake, int total)
        {
            if (visitorParameters.CalculateEntityCount() != 1) return;
            var entity = visitorParameters.GetSingletonEntity();
            if (!prefabs.TryGetPrefab<Game.Prefabs.VisitorNotificationParameterPrefab>(entity, out var prefab) || prefab == null) return;
            float days = VisitorWait.Days(prefab.m_NoVisitorsDelayDays, awake, total);
            var data = EntityManager.GetComponentData<Game.Prefabs.VisitorNotificationParameterData>(entity);
            if (System.Math.Abs(data.m_NoVisitorsDelayDays - days) < 0.001f) return;
            data.m_NoVisitorsDelayDays = days;
            EntityManager.SetComponentData(entity, data);
        }

        /// <summary>Dev only: the game's own birth rates whoever sleeps, as before 0.3.28 (for comparing).</summary>
        internal static bool DevOldBirths = false;

        /// <summary>
        /// The game's birth rates raised by the share of households asleep (BirthRate), from the prefab's own values every time,
        /// like the visitor wait above and at the same moment: stretched before the clock starts after a load, the game's own
        /// again once everyone is awake. Only the game's birth system reads these two rates.
        /// </summary>
        private void StretchBirthRate(int awake, int total)
        {
            if (birthParameters.CalculateEntityCount() != 1) return;
            var entity = birthParameters.GetSingletonEntity();
            if (!prefabs.TryGetPrefab<Game.Prefabs.CitizenParametersPrefab>(entity, out var prefab) || prefab == null) return;
            float stretch = DevOldBirths ? 1f : BirthRate.Stretch(awake, total);
            float baseRate = prefab.m_BaseBirthRate * stretch, bonus = prefab.m_AdultFemaleBirthRateBonus * stretch;
            var data = EntityManager.GetComponentData<Game.Prefabs.CitizenParametersData>(entity);
            if (System.Math.Abs(data.m_BaseBirthRate - baseRate) < 1e-5f && System.Math.Abs(data.m_AdultFemaleBirthRateBonus - bonus) < 1e-5f) return;
            data.m_BaseBirthRate = baseRate;
            data.m_AdultFemaleBirthRateBonus = bonus;
            EntityManager.SetComponentData(entity, data);
        }

        private void Sleep(int count)
        {
            uint now = simulation.frameIndex;
            var batch = new List<Entity>();
            var walkers = new List<Entity>();
            using (var found = households.ToEntityArray(Allocator.Temp))
            {
                // An even stride over the awake households, so the ones still awake are spread over the whole city.
                int stride = System.Math.Max(1, found.Length / System.Math.Max(1, count));
                for (int start = 0; start < stride && count > 0; start++)
                    for (int index = start; index < found.Length && count > 0; index += stride)
                    {
                        var household = found[index];
                        if (sleepingSet.Contains(household)) continue;
                        var members = EntityManager.GetBuffer<HouseholdCitizen>(household, true);
                        walkers.Clear();
                        // Not a household moving away: it keeps its home until the game has taken it off the building, and asleep
                        // it never got that far, nor set off (see WakeMovingAway).
                        if (keptForWork.Contains(household) || EntityManager.HasComponent<MovingAway>(household) || !AllIndoors(members, walkers)
                            || HasAdultLearner(members) || KeptToLeaveAwake(household, now)) continue;
                        batch.Add(household);
                        for (int at = 0; at < members.Length; at++) batch.Add(members[at].m_Citizen);
                        batch.AddRange(walkers);
                        sleepingCitizens += members.Length;
                        sleepingHouseholds.Add(household);
                        sleepingSet.Add(household);
                        goodsUsedAt[household] = SleepStart(now);
                        count--;
                    }
            }
            if (batch.Count == 0) return;
            devBackdate = false;
            // Through the game's end-of-frame command buffer, as its own systems change entities: never in the middle of a frame,
            // while its jobs may still be reading them (doing it directly crashed the game, test run 7 November 2026).
            var commands = endFrame.CreateCommandBuffer();
            using (var array = new NativeArray<Entity>(batch.ToArray(), Allocator.Temp)) commands.AddComponent<Disabled>(array);
            sleepProbe = batch[batch.Count - 1];
        }

        /// <summary>Lets the clock go once the first sleepers after loading are asleep (their tag lands at the end of a frame).</summary>
        private void ReleaseClockOnceAsleep()
        {
            heldFrames++;
            bool asleepNow = sleepProbe != Entity.Null && EntityManager.Exists(sleepProbe) && EntityManager.HasComponent<Disabled>(sleepProbe);
            // Nobody to put to sleep (a city under the limit): no reason to wait past the first top-up.
            bool nobody = heldFrames > 1 && sleepProbe == Entity.Null;
            if (!asleepNow && !nobody && heldFrames <= MostHoldFrames) return;
            HoldClock = false;
            Mod.Logger.Info($"The clock waited {heldFrames} frames after loading, while {sleepingHouseholds.Count:N0} households went to sleep.");
        }

        /// <summary>
        /// Wakes the households asleep longest, as many as the game time since the last top-up is due. They're still disabled
        /// until the end of the frame, so this top-up's sleeping picks others.
        /// </summary>
        private void Rotate()
        {
            uint now = simulation.frameIndex;
            uint elapsed = now - lastRotation;
            lastRotation = now;
            float rotationFrames = RotationDays * FramesPerDay;
            // Paused, or a jump (a city just loaded): nothing due. The ones found for work wait for the next look.
            if (elapsed == 0 || elapsed > rotationFrames || sleepingHouseholds.Count == 0) { wakeForWork.Clear(); wakeToLeave.Clear(); return; }
            rotationDue += sleepingHouseholds.Count * (double)elapsed / rotationFrames;
            // Woken for work or to leave, they take their turn early: as many fewer of the longest asleep wake, now or, when more
            // wake early than turns are due, in the next top-ups (code review, 29 November 2026).
            int count = TurnsAwake.Wake(ref rotationDue, sleepingHouseholds.Count, wakeForWork.Count + wakeToLeave.Count);
            WokenForWork += wakeForWork.Count;
            var early = wakeForWork;
            if (wakeToLeave.Count > 0)
            {
                early = new HashSet<Entity>(wakeForWork);
                early.UnionWith(wakeToLeave.Keys);
            }
            WakeLongestAsleep(count, early);
            WokenToLeaveNow(now);
            // Kept awake until the next look, like the job hunters found awake: put back to sleep at the next top-up, some
            // would have slept again before their turn to look for work came round (code review, 29 November 2026).
            keptForWork.UnionWith(wakeForWork);
            wakeForWork.Clear();
        }

        /// <summary>
        /// Wakes <paramref name="first"/> (sleeping households from anywhere in the list), then the households asleep longest,
        /// <paramref name="count"/> in all, with their members and walkers.
        /// </summary>
        private void WakeLongestAsleep(int count, HashSet<Entity> first = null)
        {
            var batch = new List<Entity>();
            if (first != null && first.Count > 0)
            {
                // Before they leave the list, so the shopping turn stays with the household after the last buyer.
                ShopTwin.LeaveTheList(sleepingHouseholds, first);
                RemoveFromSleeping(first);
                foreach (var household in first) AddToWake(household, batch);
                count -= first.Count;
            }
            count = System.Math.Max(0, System.Math.Min(count, sleepingHouseholds.Count));
            for (int index = 0; index < count; index++) AddToWake(sleepingHouseholds[index], batch);
            sleepingHouseholds.RemoveRange(0, count);
            ShopTwin.LeftTheFront(count);
            FrontWoke(count);
            if (batch.Count == 0) return;
            using (var array = new NativeArray<Entity>(batch.ToArray(), Allocator.Temp)) endFrame.CreateCommandBuffer().RemoveComponent<Disabled>(array);
        }

        /// <summary>Adds a sleeping household, its members and their walkers to <paramref name="batch"/>, to wake.</summary>
        private void AddToWake(Entity household, List<Entity> batch)
        {
            sleepingSet.Remove(household);
            if (!EntityManager.Exists(household)) { goodsUsedAt.Remove(household); return; }
            UseUpGoodsOnWaking(household);
            ForgetSleepShopping(household);
            sleepingCitizens -= AddWithMembers(household, batch);
        }

        /// <summary>Adds a household, its members and their walkers asleep on foot to <paramref name="batch"/>: how many members.</summary>
        private int AddWithMembers(Entity household, List<Entity> batch)
        {
            batch.Add(household);
            // Remembered from an earlier frame, so it may have been changed since (see StopCrowds' give-up): woken as it is.
            if (!EntityManager.HasBuffer<HouseholdCitizen>(household)) return 0;
            var members = EntityManager.GetBuffer<HouseholdCitizen>(household, true);
            for (int at = 0; at < members.Length; at++)
            {
                var citizen = members[at].m_Citizen;
                batch.Add(citizen);
                // Members who fell asleep out on foot sleep with their walker.
                if (!EntityManager.HasComponent<CurrentTransport>(citizen)) continue;
                var walker = EntityManager.GetComponentData<CurrentTransport>(citizen).m_CurrentTransport;
                if (EntityManager.Exists(walker) && EntityManager.HasComponent<Disabled>(walker)) batch.Add(walker);
            }
            return members.Length;
        }

        /// <summary>For the test runner: households woken because they were moving away, since the game started.</summary>
        internal static int WokenMovingAway;

        /// <summary>
        /// Wakes sleeping households the game has told to move away. Asleep, the game never takes them off their building nor
        /// sends them off, so they stayed, homes and all: a household the game tags in the same frame it goes to sleep gets past
        /// the check in Sleep (test run, 12 December 2026: 3 sleepers tagged, then 14 a window later). The tag is on the household
        /// only, so its members and walkers wake with it. One not in the list (asleep some other way) wakes the same, without
        /// counting as a sleeper.
        /// </summary>
        private void WakeMovingAway()
        {
            if (movingAsleep.IsEmptyIgnoreFilter) return;
            var ours = new HashSet<Entity>();
            var batch = new List<Entity>();
            using (var stuck = movingAsleep.ToEntityArray(Allocator.Temp))
            {
                WokenMovingAway += stuck.Length;
                foreach (var household in stuck)
                {
                    if (sleepingSet.Contains(household)) ours.Add(household);
                    else AddWithMembers(household, batch);
                }
            }
            if (ours.Count > 0) WakeLongestAsleep(0, ours);
            if (batch.Count == 0) return;
            using (var array = new NativeArray<Entity>(batch.ToArray(), Allocator.Temp)) endFrame.CreateCommandBuffer().RemoveComponent<Disabled>(array);
        }

        /// <summary>For the test runner: people woken because the game split them off a sleeping household, since the game started.</summary>
        internal static int WokenSplitOffs;

        /// <summary>
        /// Wakes the adult the game's divorce split off a sleeping household (SleeperBookkeeping lets it reach sleepers). The game
        /// makes a new household for them, awake and looking for a home, but they were still tagged asleep from the old one; the
        /// rest of the old household sleeps on. A split-off has no home yet, so only homeless households need a look.
        /// </summary>
        // ponytail: one that rents a home before the next top-up keeps its member tagged until its household sleeps and wakes in
        // turn (1M save, 17 December 2026: 1,901 woken in 0.09 game days, 4 awake households left with a tagged member). Scan the
        // housed households too if that number grows.
        private void WakeSplitOffs()
        {
            List<Entity> batch = null;
            using (var found = homeless.ToEntityArray(Allocator.Temp))
                foreach (var household in found)
                {
                    var members = EntityManager.GetBuffer<HouseholdCitizen>(household, true);
                    for (int at = 0; at < members.Length; at++)
                    {
                        var citizen = members[at].m_Citizen;
                        if (!EntityManager.HasComponent<Disabled>(citizen) || EntityManager.HasComponent<Deleted>(citizen)) continue;
                        (batch ??= new List<Entity>()).Add(citizen);
                        // Counted with the household they slept in, which no longer lists them.
                        sleepingCitizens--;
                        WokenSplitOffs++;
                        if (!EntityManager.HasComponent<CurrentTransport>(citizen)) continue;
                        var walker = EntityManager.GetComponentData<CurrentTransport>(citizen).m_CurrentTransport;
                        if (EntityManager.Exists(walker) && EntityManager.HasComponent<Disabled>(walker)) batch.Add(walker);
                    }
                }
            if (batch == null) return;
            using (var array = new NativeArray<Entity>(batch.ToArray(), Allocator.Temp)) endFrame.CreateCommandBuffer().RemoveComponent<Disabled>(array);
        }

        /// <summary>
        /// Households with someone out of work who could take one of the city's open jobs: awake, they stay awake until the next
        /// look; asleep, they wake first. The game only sends people looking for work while they're awake, but sleepers still lose
        /// jobs and count in the unemployment rate, so with most of a city asleep unemployment crept up while jobs stayed open
        /// (a player's report, 29 November 2026: 16.9% out of work with 2,860 jobs open). As in the game, someone counts if
        /// they're a teen or an adult and their household isn't moving away, and only for a job open at or below their
        /// education. Never more than the open jobs: awake job hunters take them first, as they're already looking, then
        /// sleepers. And never more than an eighth of the households the limit keeps awake, kept and woken together: at a low
        /// limit the open jobs can outnumber them, and a job nobody can get to stays open, so without it the ones kept for work
        /// could fill the limit. Households woken to leave have another eighth of their own (see CheckSleepers).
        /// </summary>
        private void FindJobHunters(int awakeHouseholds)
        {
            keptForWork.Clear();
            wakeForWork.Clear();
            if (DevNoJobHunt) return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var free = workplaces.GetFreeWorkplaces();
            var open = new int[5];
            for (int level = 0; level < open.Length; level++) open[level] = System.Math.Max(0, free[level]);
            int most = awakeHouseholds / 8;
            FindJobHunters(joblessAwake, open, keptForWork, most, asleep: false);
            // A batch at a time, like any other wake (MostWokenPerTopUp).
            FindJobHunters(joblessAsleep, open, wakeForWork, System.Math.Min(MostWokenPerTopUp, most - keptForWork.Count), asleep: true);
            LastJobHuntMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        /// <summary>For the test runner: how long the last look for job hunters took.</summary>
        internal static double LastJobHuntMilliseconds;

        private void FindJobHunters(EntityQuery jobless, int[] open, HashSet<Entity> found, int most, bool asleep)
        {
            if (most <= 0) return;
            using (var citizens = jobless.ToComponentDataArray<Citizen>(Allocator.Temp))
            using (var members = jobless.ToComponentDataArray<HouseholdMember>(Allocator.Temp))
                for (int index = 0; index < citizens.Length; index++)
                {
                    // Awake, everyone looking takes a job from the count, kept awake or not; asleep, it stops at enough to wake.
                    if ((open[0] | open[1] | open[2] | open[3] | open[4]) == 0 || (asleep && found.Count >= most)) break;
                    var citizen = citizens[index];
                    var age = citizen.GetAge();
                    if ((age != CitizenAge.Teen && age != CitizenAge.Adult) || (citizen.m_State & CitizenFlags.Tourist) != 0) continue;
                    var household = members[index].m_Household;
                    if (asleep && !sleepingSet.Contains(household)) continue;
                    if (EntityManager.HasComponent<MovingAway>(household) || !JobSlots.Take(open, citizen.GetEducationLevel())) continue;
                    if (found.Count < most) found.Add(household);
                }
        }

        /// <summary>Dev only: sleepers the game removed stay asleep until their turn, as before 0.3.18 (for comparing).</summary>
        internal static bool DevKeepRemoved = false;

        /// <summary>
        /// Wakes sleepers the game has removed. It removes people while they sleep (when a citizen dies or leaves the city, their
        /// figure in the street goes too, asleep at a stop or not), but its clean-up skips sleepers, so they stayed, and a save
        /// left them out while keeping the rest of a group one of them led: loading it crashed the game (a player's crash log, 21
        /// November 2026). Awake, the game finishes removing them and re-forms their group: 30 such leaders were gone within a
        /// second, their groups re-formed (test run, 27 November 2026).
        /// </summary>
        private void WakeRemoved()
        {
            using (var removed = removedAsleep.ToEntityArray(Allocator.Temp))
            {
                if (removed.Length == 0) return;
                var gone = new HashSet<Entity>();
                foreach (var entity in removed)
                {
                    if (sleepingSet.Remove(entity))
                    {
                        gone.Add(entity);
                        goodsUsedAt.Remove(entity);
                        if (EntityManager.HasBuffer<HouseholdCitizen>(entity)) sleepingCitizens -= EntityManager.GetBuffer<HouseholdCitizen>(entity, true).Length;
                    }
                    // A member of a household that sleeps on: it no longer counts among the sleepers.
                    else if (EntityManager.HasComponent<HouseholdMember>(entity))
                    {
                        var household = EntityManager.GetComponentData<HouseholdMember>(entity).m_Household;
                        if (sleepingSet.Contains(household) && !EntityManager.HasComponent<Deleted>(household)) sleepingCitizens--;
                    }
                }
                if (gone.Count > 0)
                {
                    ShopTwin.LeaveTheList(sleepingHouseholds, gone);
                    RemoveFromSleeping(gone);
                }
                // ponytail: someone woken here from a stop's queue stays in it until their turn, skipped then as gone; the count
                // at stops is that much high until then.
                endFrame.CreateCommandBuffer().RemoveComponent<Disabled>(removed);
            }
        }

        /// <summary>Dev only: sleepers shop as before 0.3.13, in debt if need be and with their asleep shopping kept (for comparing).</summary>
        internal static bool DevOldShopping = false;

        /// <summary>Dev only: households sleep with someone waiting for a hearse or an ambulance, as before 0.3.13 (for comparing).</summary>
        internal static bool DevOldHealth = false;

        /// <summary>Dev only: households sleep with someone out for leisure at a park, restaurant or shop, as before 0.3.22 (for comparing).</summary>
        internal static bool DevOldVisits = false;

        /// <summary>
        /// A household waking starts a new day of shopping. Asleep, the game's daily turnover of "shopped today" into "shopped
        /// last day" never ran, so every purchase the sleepers' shopping (<see cref="ShopTwin"/>) charged it piled up, two days'
        /// worth or more; awake, that pile became its "last day", raised the average the sleepers' shopping copies, and every
        /// sleeper was charged more the next hour. In a 300,000-person city sleepers came to spend 20 times what they did in a
        /// fresh one, ran into debt and moved out by the thousand (a player's logs and graphs, 19 November 2026). Its last real
        /// day stays as it was before it slept.
        /// </summary>
        private void ForgetSleepShopping(Entity household)
        {
            // Also runs as a save starts (SaveWakePatch): a household that isn't one any more must not throw there.
            if (DevOldShopping || !EntityManager.HasComponent<Household>(household)) return;
            var data = EntityManager.GetComponentData<Household>(household);
            data.m_ShoppedValuePerDay = 0;
            data.m_LastDayFrameIndex = simulation.frameIndex;
            EntityManager.SetComponentData(household, data);
        }


        /// <summary>
        /// Before a save: every sleeper's pile goes too. A save keeps sleepers as ordinary households and they load awake, where
        /// the pile would become their "last day" just the same (code review, 19 November 2026).
        /// </summary>
        internal void ForgetSleepersShopping()
        {
            UseUpAllGoods();
            foreach (var household in sleepingHouseholds) if (EntityManager.Exists(household)) ForgetSleepShopping(household);
        }

        /// <summary>Dev only: members out on foot sleep where they stand, with their walker, as before 0.3.12 (for comparing).</summary>
        internal static bool DevWalkersSleep = false;

        /// <summary>True when every member is indoors (with <see cref="DevWalkersSleep"/>, out on foot too: their walkers listed).</summary>
        /// <remarks>
        /// Someone who hails a taxi at the kerb has a ride request but no waiting flag, and steps along the kerb to meet the taxi.
        /// Put to sleep then, the taxi came and waited for them until their next turn awake, blocking the road (a player's report, 21
        /// taxis in two saves, 15 November 2026). The game keeps a dispatched taxi waiting for as long as its fare holds the request.
        /// </remarks>
        private bool AllIndoors(DynamicBuffer<HouseholdCitizen> members, List<Entity> walkers)
        {
            for (int at = 0; at < members.Length; at++)
            {
                var citizen = members[at].m_Citizen;
                // Waiting for a hearse or an ambulance: the game's health system skips sleepers, so the body or the patient never
                // came out and the hearse waited at the door for good, blocking the road (a player's report, 18 November 2026).
                if (!DevOldHealth && EntityManager.HasComponent<HealthProblem>(citizen)
                    && (EntityManager.GetComponentData<HealthProblem>(citizen).m_Flags & HealthProblemFlags.RequireTransport) != 0) return false;
                // Out for leisure (a park, a restaurant, a shop): since game 1.7 the place keeps a list of these visitors and counts it
                // against its capacity when others choose where to go, and only the visitor's own leaving takes them off it, which
                // the game never runs for sleepers. Asleep there, they would fill places nobody was really visiting.
                if (!DevOldVisits && EntityManager.HasComponent<CurrentVisit>(citizen) && EntityManager.IsComponentEnabled<CurrentVisit>(citizen)) return false;
                if (!EntityManager.HasComponent<CurrentTransport>(citizen)) continue;
                var walker = EntityManager.GetComponentData<CurrentTransport>(citizen).m_CurrentTransport;
                if (!EntityManager.Exists(walker) || !EntityManager.HasComponent<Human>(walker) || !EntityManager.HasComponent<Resident>(walker)) return false;
                var flags = EntityManager.GetComponentData<Resident>(walker).m_Flags;
                if (EntityManager.HasComponent<CurrentVehicle>(walker) || EntityManager.HasComponent<RideNeeder>(walker)
                    || (flags & (ResidentFlags.InVehicle | ResidentFlags.WaitingTransport | ResidentFlags.Disembarking)) != 0
                    || (EntityManager.GetComponentData<Human>(walker).m_Flags & HumanFlags.Waiting) != 0) return false;
                // Asleep on foot, a walker stood frozen wherever it was, a crosswalk included, and cars waited at the junction for
                // it to cross (a player's 900,000-person city, 17 November 2026). The household sleeps once they're indoors.
                if (!DevWalkersSleep) return false;
                walkers.Add(walker);
            }
            return true;
        }

        /// <summary>
        /// True if a member is an adult at elementary school, which the game never does by itself: Adult Basic Education's learners.
        /// That mod follows its learners through a query that can't see sleepers, so one asleep looked to it like one who had
        /// left school (a player's 3-million city, 15 November 2026).
        /// </summary>
        private bool HasAdultLearner(DynamicBuffer<HouseholdCitizen> members)
        {
            for (int at = 0; at < members.Length; at++)
            {
                var citizen = members[at].m_Citizen;
                if (!EntityManager.HasComponent<Game.Citizens.Student>(citizen) || EntityManager.GetComponentData<Game.Citizens.Student>(citizen).m_Level != 1) continue;
                var age = EntityManager.GetComponentData<Citizen>(citizen).GetAge();
                if (age == CitizenAge.Adult || age == CitizenAge.Elderly) return true;
            }
            return false;
        }

        /// <summary>Everyone awake at once: when the mod unloads, before a save if its patch failed, and for the last few (people
        /// asleep at stops) once the households have woken a batch at a time.</summary>
        internal void WakeAll()
        {
            UseUpAllGoods();
            Forget();
            // Everyone with the tag, not only the ones this system remembers: the game never disables anything itself, so
            // nobody can be left asleep by a slip in the bookkeeping.
            using (var everyone = asleep.ToEntityArray(Allocator.Temp))
            {
                if (everyone.Length == 0) return;
                foreach (var entity in everyone) if (EntityManager.HasComponent<Household>(entity)) ForgetSleepShopping(entity);
                // At the end of the frame, like every other tag change: changing them mid-frame crashed the game (test run,
                // 7 November 2026). A save waits for it (SaveHoldPatch).
                endFrame.CreateCommandBuffer().RemoveComponent<Disabled>(everyone);
                wakeProbe = everyone[everyone.Length - 1];
                wokeForSave = SaveInProgress;
                Mod.Logger.Info($"Woke {everyone.Length} people and households{(SaveInProgress ? " for a save" : "")}.");
            }
        }

        private void Forget()
        {
            crowds.TakeAll();
            keptForWork.Clear();
            wakeForWork.Clear();
            topUpsToJobLook = 0;
            sleepingHouseholds.Clear();
            sleepingSet.Clear();
            sleepingCitizens = 0;
            ForgetLeaving();
        }

        /// <summary>
        /// A city loaded. It has nobody asleep: the Disabled tag isn't saved. Anyone still tagged was left from the city before
        /// (the game's clear takes sleepers with it, see <see cref="SleeperBookkeeping"/>): a ghost of a city that's gone, so it's
        /// removed, never woken. Waking them doubled a player's households (12 November 2026).
        /// </summary>
        private void RemoveLeftovers()
        {
            Forget();
            using (var leftovers = asleep.ToEntityArray(Allocator.Temp))
            {
                if (leftovers.Length == 0) return;
                endFrame.CreateCommandBuffer().DestroyEntity(leftovers);
                Mod.Logger.Warn($"{leftovers.Length} people and households were still asleep from the city before: removed, not woken.");
            }
        }

        [Preserve]
        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            // The first top-up on the first frame: a city loads with everyone awake, and in the 120 frames of waiting they asked
            // for 15,000 routes at once (test run, 8 November 2026).
            frames = TopUpFrames;
            lastRotation = simulation.frameIndex;
            rotationDue = 0;
            ready = mode == GameMode.Game;
            HoldClock = ready && Limit > 0;
            heldFrames = 0;
            sleepProbe = Entity.Null;
            CountPace.Reset();
            // The sleepers' shopping keeps an hour's sellers between updates: none from the city before may carry over.
            ShopTwin.Reset();
            // Reflection on another mod's system: a failure is logged, never in the way of loading the city.
            try { SleeperBookkeeping.ApplyToOtherMods(World); }
            catch (System.Exception exception) { Mod.Logger.Error(exception, "Big City Performance: other mods' household queries failed"); }
            RemoveLeftovers();
            if (!ready) return;
            try { Diagnostics.MovedAwayLog.Write(World); }
            catch (System.Exception exception) { Mod.Logger.Error(exception, "Big City Performance: the moved-away history failed"); }
        }

        [Preserve]
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            ready = false;
        }
    }

    /// <summary>
    /// The game writes a save in SaveGameSystem's update, a frame or more after RunOnce asks for it. If sleepers had to be woken
    /// for it, the writing waits until they are awake (the tag comes off at the end of a frame); at most 30 frames, so a save
    /// never hangs.
    /// </summary>
    [HarmonyPatch(typeof(SaveGameSystem), "OnUpdate")]
    internal static class SaveHoldPatch
    {
        private static int held;

        private static bool Prefix(SaveGameSystem __instance)
        {
            var dormancy = DormancySystem.Instance;
            if (SaveQueryPatch.Applied || __instance.m_Writing || dormancy == null || dormancy.Awake || ++held > 30)
            {
                if (held > 30) Mod.Logger.Warn("A save went ahead before everyone was awake.");
                held = 0;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// While <see cref="DormancySystem.HoldClock"/> is set after a city loads, the simulation doesn't step (drawing goes on): a
    /// moment at the very start of play, while the first sleepers go to sleep.
    /// </summary>
    [HarmonyPatch(typeof(SimulationSystem), "OnUpdate")]
    internal static class LoadHoldPatch
    {
        private static bool Prefix(SimulationSystem __instance) => !DormancySystem.HoldClock || __instance.m_IsLoading;
    }

    /// <summary>Marks a save as started; wakes everyone first only if the save writer couldn't be made to include sleepers.</summary>
    [HarmonyPatch(typeof(SaveGameSystem), nameof(SaveGameSystem.RunOnce))]
    internal static class SaveWakePatch
    {
        private static void Prefix()
        {
            DormancySystem.SaveInProgress = true;
            if (!SaveQueryPatch.Applied) DormancySystem.Instance?.WakeAll();
            else DormancySystem.Instance?.ForgetSleepersShopping();
        }
    }
}
