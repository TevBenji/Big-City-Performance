// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BigCityPerformance.Core;
using Game;
using Game.Simulation;
using HarmonyLib;
using Unity.Entities;

namespace BigCityPerformance.People
{
    /// <summary>
    /// The game's own bookkeeping keeps covering sleeping households, so the city adds up as if everyone were awake: the
    /// population count (and with it the workforce, education, ages and what households need from shops, which drive demand),
    /// wages, residential tax, students' graduation, the household wealth chart and the info views that count households and citizens (education,
    /// healthcare, pollution, wealth, telecom). Each of those systems finds its households through a query; a copy of that query that also
    /// matches disabled entities takes its place. These queries only find households and citizens, so their copies add only
    /// sleepers. The two city-wide ones, the save and the clear before a load, match sleepers by type (<see cref="WithOwnSleepers"/>).
    /// </summary>
    internal static class SleeperBookkeeping
    {
        internal static void Apply(World world)
        {
            var entities = world.EntityManager;
            var count = world.GetOrCreateSystemManaged<CountHouseholdDataSystem>();
            count.m_HouseholdQuery = WithSleepers(entities, count.m_HouseholdQuery);
            count.m_NotHomelessHouseholdQuery = WithSleepers(entities, count.m_NotHomelessHouseholdQuery);
            count.m_HomelessHouseholdQuery = WithSleepers(entities, count.m_HomelessHouseholdQuery);
            count.m_CitizensQuery = WithSleepers(entities, count.m_CitizensQuery);
            var wages = world.GetOrCreateSystemManaged<PayWageSystem>();
            wages.m_HouseholdGroup = WithSleepers(entities, wages.m_HouseholdGroup);
            var tax = world.GetOrCreateSystemManaged<TaxSystem>();
            tax.m_ResidentialTaxPayerGroup = WithSleepers(entities, tax.m_ResidentialTaxPayerGroup);
            // Graduation: each student gets one check a day, but growing up goes by the birthday, so a child who missed its
            // checks asleep still turned teen on time and left elementary school uneducated, for good (teens and adults never go
            // back to it). With most of a city asleep its own children grew up unable to take any job but the uneducated ones,
            // and once the city stopped growing, unemployment climbed while educated jobs stayed open (a player's test, 10
            // December 2026). Graduating changes the citizen and the school's list only, no trips; the schools' own update
            // already takes sleepers off their lists the same way.
            // ponytail: the game only runs the update while its own query (awake students) finds someone; at least 10,000
            // people stay awake, students among them in any city with schools.
            var graduation = world.GetOrCreateSystemManaged<GraduationSystem>();
            graduation.m_StudentQuery = WithSleepers(entities, graduation.m_StudentQuery);
            // Growing up: the game moves a child to teen, a teen to adult and an adult to retired once a game day, by birthday, and
            // only for households awake. Asleep, children stayed children in the counts until their turn awake (up to two game
            // days, two months on the game's charts), and a player's 3-million-person city saw its children climb by 45,000 in
            // a night while the babies born stayed level (Discord, 15 December 2026); teens stayed home and people past retiring
            // kept working. Growing up changes the person, their school's list and their job only: a new adult's move to a home
            // of their own waits for the household to wake (LeaveHouseholdSystem skips sleepers), and a retiree's employer drops
            // them in its own update (WorkProviderSystem).
            var aging = world.GetOrCreateSystemManaged<AgingSystem>();
            aging.m_HouseholdQuery = WithSleepers(entities, aging.m_HouseholdQuery);
            // Divorce: the game splits a household with two or more adults at 0.16 a game day, and only households awake. With most
            // of a city asleep it split a fraction as many, so fewer split-offs looked for a home or left the city: 1M save with a
            // limit of 30,000, 8,982 a day, the rate for the 61,000 awake households alone; widened, 39,767 a day, 105% of it for
            // all 236,000 (test runs, 17 December 2026). The split makes a new household, awake, for the adult who leaves; the
            // rest sleeps on, and DormancySystem wakes the one who left (WakeSplitOffs).
            var divorce = world.GetOrCreateSystemManaged<DivorceSystem>();
            divorce.m_HouseholdQuery = WithSleepers(entities, divorce.m_HouseholdQuery);
            // The Household Wealth chart: with sleepers left out it showed a tenth of the city's money, and a player read it
            // as everyone going broke the moment the mod loaded (20 November 2026).
            var wealth = world.GetOrCreateSystemManaged<WealthStatisticsSystem>();
            wealth.m_HouseholdGroup = WithSleepers(entities, wealth.m_HouseholdGroup);
            // The info views count households and citizens through queries of their own. Education's showed 28,605 people
            // eligible for elementary school where there were 184,000, and its enrolment beside it (from the schools' own
            // lists) counted sleepers: a player's 1.2-million city, 3 December 2026.
            var education = world.GetOrCreateSystemManaged<Game.UI.InGame.EducationInfoviewUISystem>();
            education.m_EligibleQuery = WithSleepers(entities, education.m_EligibleQuery);
            education.m_HouseholdQuery = WithSleepers(entities, education.m_HouseholdQuery);
            var health = world.GetOrCreateSystemManaged<Game.UI.InGame.HealthcareInfoviewUISystem>();
            health.m_HouseholdQuery = WithSleepers(entities, health.m_HouseholdQuery);
            var pollution = world.GetOrCreateSystemManaged<Game.UI.InGame.PollutionInfoviewUISystem>();
            pollution.m_HouseholdQuery = WithSleepers(entities, pollution.m_HouseholdQuery);
            var wealthView = world.GetOrCreateSystemManaged<Game.UI.InGame.WealthInfoviewUISystem>();
            wealthView.m_Query = WithSleepers(entities, wealthView.m_Query);
            var telecom = world.GetOrCreateSystemManaged<Game.UI.InGame.TelecomInfoviewUISystem>();
            telecom.m_DensityQuery = WithSleepers(entities, telecom.m_DensityQuery);
            // Before another city loads, the game's ClearSystem destroys the old one through a query that skips disabled
            // entities: every sleeper survived it and woke into the next city, doubling its households (a player's log, 12
            // November 2026). With sleepers matched, they go with the rest of the old city.
            var clear = world.GetOrCreateSystemManaged<Game.Serialization.ClearSystem>();
            clear.m_ClearQuery = WithOwnSleepers(entities, clear.m_ClearQuery);
        }

        // What this mod puts to sleep: households, their citizens, and the people waiting at crowded stops.
        private static readonly ComponentType[] SleeperTypes =
        {
            ComponentType.ReadOnly<Game.Citizens.Household>(), ComponentType.ReadOnly<Game.Citizens.Citizen>(), ComponentType.ReadOnly<Game.Creatures.Human>(),
        };

        /// <summary>
        /// A copy of a city-wide query that also matches this mod's sleepers, and no other disabled entity. Other mods hide their
        /// own entities with Disabled too: Placemaker keeps its helper areas out of saves that way and rebuilds them at each load.
        /// Saved anyway, they came back without their prefabs, and the game crashed creating from them (two players, 14
        /// November 2026). The original stays as it was, with disabled entities left out, and one small description adds the
        /// disabled entities of the sleeper types.
        /// </summary>
        internal static EntityQuery WithOwnSleepers(EntityManager entities, EntityQuery query)
        {
            var originals = query.GetEntityQueryDescs();
            var descriptions = new List<EntityQueryDesc>();
            // The same options on every description: the originals keep disabled entities out by naming the tag instead.
            var options = EntityQueryOptions.IncludeDisabledEntities;
            foreach (var original in originals) options |= original.Options;
            foreach (var original in originals)
            {
                var none = original.None ?? Array.Empty<ComponentType>();
                descriptions.Add(new EntityQueryDesc
                {
                    All = original.All ?? Array.Empty<ComponentType>(),
                    Any = original.Any ?? Array.Empty<ComponentType>(),
                    None = none.Append(ComponentType.ReadOnly<Disabled>()).ToArray(),
                    Options = options,
                });
            }
            // The sleepers without copying the original's types: the save's query lists every saved component type, hundreds,
            // and copies of that for each sleeper type outgrew the space the game builds a query in (a load with 54 mods came
            // up empty, 14 November 2026). Both city-wide queries match anything with a PrefabRef, which every sleeper has.
            descriptions.Add(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Disabled>() },
                Any = SleeperTypes,
                None = originals.SelectMany(original => original.None ?? Array.Empty<ComponentType>()).Distinct().ToArray(),
                Options = options,
            });
            return entities.CreateEntityQuery(descriptions.ToArray());
        }

        private static bool otherModsApplied;

        /// <summary>
        /// Once, when a city loads and every mod's systems exist: other mods' queries that skipped sleepers and so got the city
        /// wrong get the same copy as the game's (<see cref="OtherModSystems.QueryCountingSleepers"/>). FiscalOverhaul's tax
        /// engine charged them no residential tax (a player's mod list, 11 November 2026); Adult Basic Education's counts of the
        /// city's adults came out far too low (a player's 3-million city, 15 November 2026).
        /// </summary>
        internal static void ApplyToOtherMods(World world)
        {
            if (otherModsApplied) return;
            otherModsApplied = true;
            foreach (var system in world.Systems)
            {
                var type = system.GetType();
                string name = OtherModSystems.QueryCountingSleepers(type.Name);
                if (name == null) continue;
                var field = AccessTools.Field(type, name);
                if (field == null || field.FieldType != typeof(EntityQuery))
                {
                    Mod.Logger.Warn($"{type.FullName} has no {name} query where it used to: it leaves sleeping households out.");
                    continue;
                }
                field.SetValue(system, WithSleepers(world.EntityManager, (EntityQuery)field.GetValue(system)));
                Mod.Logger.Info($"{type.FullName} counts sleeping households too ({name}).");
            }
        }

        internal static EntityQuery WithSleepers(EntityManager entities, EntityQuery query)
        {
            var descriptions = query.GetEntityQueryDescs();
            foreach (var description in descriptions) description.Options |= EntityQueryOptions.IncludeDisabledEntities;
            return entities.CreateEntityQuery(descriptions);
        }
    }

    /// <summary>
    /// The save writer finds what to write through one query, and on its own that query skips disabled entities: sleepers
    /// would be lost. With sleepers matched too, they are written without waking anyone, and as ordinary households, because
    /// the writer drops any tag it has no serializer for and Disabled has none.
    /// </summary>
    [HarmonyPatch(typeof(Game.Serialization.SerializerSystem), "CreateQuery")]
    internal static class SaveQueryPatch
    {
        /// <summary>False if a game update moved this method: saves then wake everyone first, as they did before.</summary>
        internal static bool Applied;

        private static void Postfix(Game.Serialization.SerializerSystem __instance) =>
            __instance.m_Query = SleeperBookkeeping.WithOwnSleepers(__instance.EntityManager, __instance.m_Query);
    }

    /// <summary>
    /// The city-wide counts each walk the whole city every 16 frames and start their totals over each time: every household
    /// and citizen, sleepers included (about 47 ms of work per call on a million people; test run, 7 November 2026), every
    /// company (about 9 ms per call on a million, 150 ms on three million) and every home (about 5 and 58 ms; test runs, 9 and
    /// 12 November 2026). They feed demand and the statistics, which don't need a fresh count four times a second, and
    /// sleepers don't change. While anyone sleeps each runs one time in four: every 64 frames instead of 16, still several
    /// times a game hour. A skipped update keeps the last whole count. The first update after a city loads always runs: the
    /// company count starts from zero production.
    /// </summary>
    [HarmonyPatch]
    internal static class CountPace
    {
        internal const int Every = 4;

        /// <summary>The game's own pace, for the test runner's comparisons.</summary>
        internal static bool DevOff = false;

        private static readonly Dictionary<Type, int> Calls = new Dictionary<Type, int>();

        private static IEnumerable<MethodBase> TargetMethods() => new[] { typeof(CountHouseholdDataSystem), typeof(CountCompanyDataSystem), typeof(CountResidentialPropertySystem) }
            .Select(type => (MethodBase)AccessTools.DeclaredMethod(type, "OnUpdate"));

        /// <summary>A city loaded: each count's next update runs.</summary>
        internal static void Reset() => Calls.Clear();

        private static bool Prefix(GameSystemBase __instance)
        {
            if (DevOff || (DormancySystem.Instance?.SleepingHouseholds ?? 0) == 0) return true;
            var type = __instance.GetType();
            Calls.TryGetValue(type, out int calls);
            Calls[type] = calls + 1;
            return calls % Every == 0;
        }
    }
}
