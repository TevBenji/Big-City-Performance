// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
using System.Collections.Generic;
using BigCityPerformance.Core;
using Game.Buildings;
using Game.Citizens;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;

namespace BigCityPerformance.People
{
    /// <summary>
    /// Sleepers use up their goods at home, and the ones the game would move out wake to leave (see <see cref="SleeperLeaving"/>).
    /// Asleep, a household in debt kept the goods it had when it fell asleep, which count with its money, so it never ran short
    /// and never left: unemployment piled up in a player's city while nobody moved away (Discord, 12 December 2026: 1,062 a month
    /// moved away against 7,396 without the mod), and when he raised the limit about 12,000 people left at once.
    ///
    /// A few times a game day each sleeper's goods go down by what it would have used awake, at the game's own rate for its
    /// wealth and size. A sleeper the game would then move out wakes in place of one of the turns awake (as job hunters do), so
    /// no more wake than the turns allow and their trips out of the city come at that pace, and stays awake until the game has
    /// dealt with it. So does one with someone who has reached the age the game ends their life at (LeaveReason.OldAge), so that
    /// the game's death check, which skips sleepers, comes round to them while they're awake and a hearse can come.
    /// </summary>
    public sealed partial class DormancySystem
    {
        /// <summary>Dev only: sleepers keep their goods and the game never sees them to move out, as before 0.3.30 (for comparing).</summary>
        internal static bool DevOldLeaving = false;

        /// <summary>
        /// Dev only: the first sleepers after a load count as asleep this many game days already, so a short test sees their goods
        /// run out (a game day takes hours in a city of a million).
        /// </summary>
        internal static float DevSleptDays = 0f;
        private bool devBackdate;

        /// <summary>When a household falling asleep now starts using up its goods asleep.</summary>
        private uint SleepStart(uint now) =>
            devBackdate ? now - (uint)System.Math.Min(now, DevSleptDays * SleeperLeaving.FramesPerDay) : now;

        /// <summary>For the test runner: households woken to leave (or at the end of a life) since the game started, by reason.</summary>
        internal static readonly int[] WokenToLeave = new int[(int)LeaveReason.OldAge + 1];
        internal int KeptToLeave => keptToLeave.Count;

        /// <summary>How often each sleeper is looked at: its goods used up so far, and whether it's due to leave.</summary>
        private const int ChecksPerDay = 4;

        // When each sleeper's goods were last used up (from when it fell asleep).
        private readonly Dictionary<Entity, uint> goodsUsedAt = new Dictionary<Entity, uint>();
        // Found due to leave at this top-up, woken with the turns awake (see Rotate); and the ones woken, kept awake meanwhile.
        private readonly Dictionary<Entity, LeaveReason> wakeToLeave = new Dictionary<Entity, LeaveReason>();
        private readonly Dictionary<Entity, (uint WokenAt, LeaveReason Reason)> keptToLeave = new Dictionary<Entity, (uint, LeaveReason)>();
        private readonly List<Entity> notKept = new List<Entity>();
        private int checkCursor;
        private double checksDue;
        private uint lastCheck;

        private EntityQuery economyParameters;
        private TaxSystem taxes;
        private ComponentLookup<Worker> workerLookup;
        private ComponentLookup<Citizen> citizenLookup;
        private ComponentLookup<HealthProblem> healthLookup;
        private ComponentLookup<Game.Citizens.Student> studentLookup;

        // What the game's death check goes by (DeathCheckSystem.HasReachedDeathAge), read once a look at sleepers.
        private DeathCheckSystem deathCheck;
        private TimeSystem time;
        private EntityQuery timeData, timeSettings;
        private bool deathAgeKnown;
        private Colossal.Collections.AnimationCurve1 deathRate;
        private Game.Common.TimeData today;
        private float timeOfDay;
        private int daysPerYear;

        private void CreateLeaving()
        {
            economyParameters = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
            taxes = World.GetOrCreateSystemManaged<TaxSystem>();
            workerLookup = GetComponentLookup<Worker>(true);
            citizenLookup = GetComponentLookup<Citizen>(true);
            healthLookup = GetComponentLookup<HealthProblem>(true);
            studentLookup = GetComponentLookup<Game.Citizens.Student>(true);
            deathCheck = World.GetOrCreateSystemManaged<DeathCheckSystem>();
            time = World.GetOrCreateSystemManaged<TimeSystem>();
            timeData = GetEntityQuery(ComponentType.ReadOnly<Game.Common.TimeData>());
            timeSettings = GetEntityQuery(ComponentType.ReadOnly<TimeSettingsData>());
        }

        private void ForgetLeaving()
        {
            goodsUsedAt.Clear();
            wakeToLeave.Clear();
            keptToLeave.Clear();
            checkCursor = 0;
            checksDue = 0;
            lastCheck = simulation.frameIndex;
            devBackdate = DevSleptDays > 0f;
        }

        /// <summary>
        /// Looks at the sleepers due a look this top-up, from where the last top-up stopped: uses up their goods, and finds the
        /// ones the game would move out, to wake with this top-up's turns.
        /// </summary>
        private void CheckSleepers(int awakeHouseholds)
        {
            uint now = simulation.frameIndex;
            uint elapsed = now - lastCheck;
            lastCheck = now;
            if (DevOldLeaving) return;
            ReleaseKeptToLeave(now);
            // Paused, or a jump (a city just loaded): nothing due.
            if (elapsed == 0 || elapsed > SleeperLeaving.FramesPerDay || sleepingHouseholds.Count == 0 || economyParameters.IsEmptyIgnoreFilter) return;
            checksDue += sleepingHouseholds.Count * (double)elapsed * ChecksPerDay / SleeperLeaving.FramesPerDay;
            int checks = (int)System.Math.Min(checksDue, sleepingHouseholds.Count);
            checksDue -= checks;
            if (checks == 0) return;
            // The turns Rotate will find due in this top-up.
            double turnsDue = rotationDue + sleepingHouseholds.Count * (double)elapsed / (RotationDays * FramesPerDay);
            int most = SleeperLeaving.MostToWake(turnsDue, MostWokenPerTopUp, wakeForWork.Count, awakeHouseholds, keptToLeave.Count);
            var economy = economyParameters.GetSingleton<EconomyParameterData>();
            var taxRates = taxes.GetTaxRates();
            EntityManager.CompleteDependencyBeforeRO<Worker>();
            EntityManager.CompleteDependencyBeforeRO<Citizen>();
            EntityManager.CompleteDependencyBeforeRO<HealthProblem>();
            EntityManager.CompleteDependencyBeforeRO<Game.Citizens.Student>();
            workerLookup.Update(this);
            citizenLookup.Update(this);
            healthLookup.Update(this);
            studentLookup.Update(this);
            deathAgeKnown = !timeData.IsEmptyIgnoreFilter && !timeSettings.IsEmptyIgnoreFilter && deathCheck.TryGetDeathRate(out deathRate);
            if (deathAgeKnown)
            {
                today = timeData.GetSingleton<Game.Common.TimeData>();
                daysPerYear = timeSettings.GetSingleton<TimeSettingsData>().m_DaysPerYear;
                timeOfDay = time.normalizedTime;
            }
            for (int at = 0; at < checks; at++)
            {
                if (checkCursor >= sleepingHouseholds.Count) checkCursor = 0;
                var household = sleepingHouseholds[checkCursor++];
                var reason = UseUpGoods(household, now, economy, taxRates);
                if (reason != LeaveReason.None && wakeToLeave.Count < most && !wakeForWork.Contains(household)) wakeToLeave[household] = reason;
            }
        }

        /// <summary>
        /// Uses up a sleeper's goods at home since they were last used up, at the game's own rate (HouseholdBehaviorSystem: its
        /// consumption multiplier for the household's wealth, times the consumption per citizen, times its members, 256 times a
        /// game day), and returns what would move it out now. Not the household's own last rate (m_ConsumptionPerDay): the game
        /// sets that to 0 once the goods run out, so one asleep at 0 that bought something later would never use it up.
        /// </summary>
        private LeaveReason UseUpGoods(Entity household, uint now, EconomyParameterData economy, Unity.Collections.NativeArray<int> taxRates, bool judge = true)
        {
            if (!EntityManager.Exists(household) || !EntityManager.HasComponent<Household>(household) || !EntityManager.HasBuffer<HouseholdCitizen>(household)
                || !EntityManager.HasBuffer<Resources>(household)) return LeaveReason.None;
            uint since = goodsUsedAt.TryGetValue(household, out var at) ? at : now;
            goodsUsedAt[household] = now;
            var members = EntityManager.GetBuffer<HouseholdCitizen>(household, true);
            if (members.Length == 0) return LeaveReason.None;
            var data = EntityManager.GetComponentData<Household>(household);
            var resources = EntityManager.GetBuffer<Resources>(household, true);
            if (data.m_Resources > 0 && now > since)
            {
                int used = SleeperLeaving.GoodsUsed(GoodsPerDay(data, resources, members.Length, economy), now - since);
                if (used > 0)
                {
                    data.m_Resources = System.Math.Max(0, data.m_Resources - used);
                    EntityManager.SetComponentData(household, data);
                }
            }
            if (!judge || !EntityManager.HasComponent<PropertyRenter>(household)) return LeaveReason.None;
            bool anyAdult = false, oldAge = false;
            int happiness = 0;
            for (int index = 0; index < members.Length; index++)
            {
                var citizen = members[index].m_Citizen;
                if (!citizenLookup.HasComponent(citizen)) return LeaveReason.None;
                var person = citizenLookup[citizen];
                happiness += person.Happiness;
                if (person.GetAge() >= CitizenAge.Adult) anyAdult = true;
                if (!oldAge && deathAgeKnown && !(healthLookup.HasComponent(citizen) && (healthLookup[citizen].m_Flags & HealthProblemFlags.Dead) != 0))
                    oldAge = DeathCheckSystem.HasReachedDeathAge(person, person.GetAgeInDays(now, today), timeOfDay, daysPerYear, deathRate);
            }
            int income = EconomyUtils.GetHouseholdIncome(members, ref workerLookup, ref citizenLookup, ref healthLookup, ref economy, taxRates);
            bool supportOnly = CitizenUtils.IsHouseholdNeedSupport(members, ref citizenLookup, ref studentLookup);
            var reason = SleeperLeaving.Due(anyAdult, happiness / members.Length, EconomyUtils.GetHouseholdTotalWealth(data, resources), income, supportOnly,
                EntityManager.GetComponentData<PropertyRenter>(household).m_Rent);
            // Someone at the end of their life: woken so the game's own death check, which skips sleepers, comes round to them.
            return reason == LeaveReason.None && oldAge ? LeaveReason.OldAge : reason;
        }

        /// <summary>
        /// The game's rate of using up goods at home, a game day: its consumption multiplier for the household's wealth, times the
        /// consumption per citizen, times the members, 256 times a day (HouseholdBehaviorSystem).
        /// </summary>
        private static float GoodsPerDay(Household data, DynamicBuffer<Resources> resources, int members, EconomyParameterData economy) =>
            HouseholdBehaviorSystem.GetConsumptionMultiplier(economy.m_ResourceConsumptionMultiplier, EconomyUtils.GetHouseholdTotalWealth(data, resources))
            * economy.m_ResourceConsumptionPerCitizen * members * HouseholdBehaviorSystem.kUpdatesPerDay;

        /// <summary>
        /// True when a sleeper has no goods at home by now, counting what it used up since they were last settled (the look at
        /// sleepers settles them only four times a game day): the game lets a household shop only then (<see cref="ShopTwin"/>).
        /// Only reads; a sale settles them first (<see cref="SettleGoods"/>).
        /// </summary>
        internal bool OutOfGoods(Entity household, EconomyParameterData economy)
        {
            if (!EntityManager.HasComponent<Household>(household)) return false;
            var data = EntityManager.GetComponentData<Household>(household);
            if (data.m_Resources <= 0) return true;
            uint now = simulation.frameIndex;
            if (!goodsUsedAt.TryGetValue(household, out var since) || now <= since || !EntityManager.HasBuffer<HouseholdCitizen>(household)
                || !EntityManager.HasBuffer<Resources>(household)) return false;
            int members = EntityManager.GetBuffer<HouseholdCitizen>(household, true).Length;
            return SleeperShopping.OutOfGoods(data.m_Resources, GoodsPerDay(data, EntityManager.GetBuffer<Resources>(household, true), members, economy), now - since);
        }

        /// <summary>Goods used up to the moment a sleeper wakes, so the game picks it up where it would be.</summary>
        private void UseUpGoodsOnWaking(Entity household)
        {
            if (!goodsUsedAt.ContainsKey(household)) return;
            if (!DevOldLeaving && !economyParameters.IsEmptyIgnoreFilter)
                UseUpGoods(household, simulation.frameIndex, economyParameters.GetSingleton<EconomyParameterData>(), default, judge: false);
            goodsUsedAt.Remove(household);
        }

        /// <summary>
        /// Goods used up to now for every sleeper, with one look-up of the parameters: before all wake at once (<see cref="WakeAll"/>),
        /// and before a save, which writes sleepers as ordinary households that load awake.
        /// </summary>
        private void UseUpAllGoods()
        {
            if (DevOldLeaving || goodsUsedAt.Count == 0 || economyParameters.IsEmptyIgnoreFilter) return;
            uint now = simulation.frameIndex;
            var economy = economyParameters.GetSingleton<EconomyParameterData>();
            foreach (var household in sleepingHouseholds)
                if (goodsUsedAt.ContainsKey(household)) UseUpGoods(household, now, economy, default, judge: false);
        }

        /// <summary>The front of the sleeping list just woke: the look carries on from the same household, now that many places earlier.</summary>
        private void FrontWoke(int count) => checkCursor = System.Math.Max(0, checkCursor - count);

        /// <summary>
        /// Takes <paramref name="set"/> out of the sleeping list, in order, and moves the look back by the ones taken from before
        /// it, so nobody after them is skipped.
        /// </summary>
        private void RemoveFromSleeping(HashSet<Entity> set)
        {
            int kept = 0, before = 0;
            for (int index = 0; index < sleepingHouseholds.Count; index++)
            {
                var household = sleepingHouseholds[index];
                if (set.Contains(household)) { if (index < checkCursor) before++; continue; }
                sleepingHouseholds[kept++] = household;
            }
            sleepingHouseholds.RemoveRange(kept, sleepingHouseholds.Count - kept);
            checkCursor = System.Math.Max(0, checkCursor - before);
        }

        /// <summary>
        /// A sleeper about to buy something (<see cref="ShopTwin"/>): its goods used up to now first, so what it buys isn't used up
        /// for the hours before it bought it.
        /// </summary>
        internal void SettleGoods(Entity household)
        {
            if (DevOldLeaving || !goodsUsedAt.ContainsKey(household) || economyParameters.IsEmptyIgnoreFilter) return;
            UseUpGoods(household, simulation.frameIndex, economyParameters.GetSingleton<EconomyParameterData>(), default, judge: false);
        }

        /// <summary>The households woken to leave at this top-up's turns: kept awake from now, a home search started for rent.</summary>
        private void WokenToLeaveNow(uint now)
        {
            if (wakeToLeave.Count == 0) return;
            var commands = endFrame.CreateCommandBuffer();
            foreach (var pair in wakeToLeave)
            {
                keptToLeave[pair.Key] = (now, pair.Value);
                WokenToLeave[(int)pair.Value]++;
                // The game looks for a cheaper home only now and then (HouseholdBehaviorSystem's roll), and its rent check comes
                // with that look; asleep, the household missed its looks.
                if (pair.Value == LeaveReason.RentOverIncome && EntityManager.Exists(pair.Key) && EntityManager.HasComponent<Game.Agents.PropertySeeker>(pair.Key))
                    commands.SetComponentEnabled<Game.Agents.PropertySeeker>(pair.Key, true);
            }
            wakeToLeave.Clear();
        }

        /// <summary>True while a household woken to leave should stay awake (see <see cref="SleeperLeaving.StayAwake"/>).</summary>
        private bool KeptToLeaveAwake(Entity household, uint now)
        {
            if (!keptToLeave.TryGetValue(household, out var kept)) return false;
            bool seeking = kept.Reason == LeaveReason.RentOverIncome && EntityManager.HasComponent<Game.Agents.PropertySeeker>(household)
                && EntityManager.IsComponentEnabled<Game.Agents.PropertySeeker>(household);
            int happiness = kept.Reason == LeaveReason.Unhappy ? Happiness(household) : 100;
            return SleeperLeaving.StayAwake(kept.Reason, now - kept.WokenAt, seeking, happiness);
        }

        private int Happiness(Entity household)
        {
            if (!EntityManager.HasBuffer<HouseholdCitizen>(household)) return 100;
            var members = EntityManager.GetBuffer<HouseholdCitizen>(household, true);
            if (members.Length == 0) return 100;
            int sum = 0;
            for (int index = 0; index < members.Length; index++)
                sum += EntityManager.HasComponent<Citizen>(members[index].m_Citizen) ? EntityManager.GetComponentData<Citizen>(members[index].m_Citizen).Happiness : 100;
            return sum / members.Length;
        }

        /// <summary>Lets go of households woken to leave once they've left, are moving away, or no longer need to be awake.</summary>
        private void ReleaseKeptToLeave(uint now)
        {
            notKept.Clear();
            foreach (var pair in keptToLeave)
            {
                var household = pair.Key;
                if (!EntityManager.Exists(household) || EntityManager.HasComponent<Game.Common.Deleted>(household)
                    || EntityManager.HasComponent<Game.Agents.MovingAway>(household) || !KeptToLeaveAwake(household, now)) notKept.Add(household);
            }
            foreach (var household in notKept) keptToLeave.Remove(household);
        }
    }
}
