// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using BigCityPerformance.Core;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace BigCityPerformance.People
{
    /// <summary>
    /// Sleeping households still shop, so shops and offices keep their customers. Each game hour they spend what the awake
    /// households spent per household on their last full day (the game keeps that figure for each one), split over what they
    /// buy as awake households split it (<see cref="WeighByWhatAwakeHouseholdsBuy"/>): goods from shops, and the goods with
    /// no weight (software, telecom, financial services, media) from offices, as the game sells them. Within each, sellers get
    /// their share in proportion to their real customers this month: places awake people like get the sleepers' custom too.
    /// Each sleeping household out of goods buys as an awake one does, as much as its money allows up to the game's most in one
    /// go, from the seller next round a wheel on which each seller's part is its share of the money (<see cref="MoneyWheel"/>):
    /// a sale the size of what the hour's money split into equal parts made, poorer households couldn't pay it, and the
    /// sellers listed last (offices, then outside sellers) went without once the buyers ran out (the game's benchmark city,
    /// 13 December 2026). The sleepers are looked at a few hundred at a time, spread over the hour's updates, so a city with a
    /// million households asleep gets to each of them in turn (see <see cref="MaxVisitsPerUpdate"/>); the hour's sellers are still
    /// found all at once, at its first update.
    /// Each purchase goes into the game's own sales queue as a sale with no trip, so the game itself moves the money and the goods, counts the
    /// customer and uses up the shop's service, as for any other sale. Never vehicles: a household buying one gets a new car.
    /// </summary>
    [HarmonyPatch(typeof(ResourceBuyerSystem), "OnUpdate")]
    internal static class ShopTwin
    {
        // A game day is 262,144 simulation frames.
        private const uint FramesPerHour = 262144u / 24u;

        private static readonly System.Reflection.MethodInfo DependencyGetter = AccessTools.PropertyGetter(typeof(SystemBase), "Dependency");

        /// <summary>
        /// At most this many sleepers looked at in one of the system's updates (every 16 frames, about 680 a game hour). The
        /// hour's shopping used to run in one go, capped at 16,384 sales: a player's 3-million-person city with 1.2 million
        /// households asleep hit the cap every hour, so each sleeper got its turn about once every 3 game days (14 December
        /// 2026). On the game's benchmark city a sleeper looked at, with its sale, took about 3.5 microseconds (13 December
        /// 2026). ponytail: a fixed cap, about 2 ms an update; 512 an update is about 350,000 sleepers an hour, so in a city with
        /// more asleep each one's turn comes every few hours. Raise it if big cities show room.
        /// </summary>
        private const int MaxVisitsPerUpdate = 512;

        /// <summary>
        /// Sleepers in a row who can't afford one unit at the seller at the wheel's pointer before it's passed over for the hour.
        /// ponytail: a fixed count; a seller passed over keeps its share unspent rather than handing it to cheaper ones.
        /// </summary>
        private const int PricedOutInARow = 32;

        private static uint lastHour = uint.MaxValue;
        private static int nextBuyer;
        private static double pickOffset;
        private static EntityQuery awakeHouseholds, shops, offices, outsideConnections, economyParameters;
        private static bool queriesMade;
        private static readonly HashSet<Resource> leftOut = new HashSet<Resource>();

        // What the sleepers bought of each resource in each of the last 24 game hours, to take out of the game's count of what
        // all citizens buy and leave the awake households' part.
        private static readonly Dictionary<Resource, long[]> boughtByHour = new Dictionary<Resource, long[]>();

        /// <summary>Dev only: everything from shops by their customers alone, as before 0.3.22 (for comparing).</summary>
        internal static bool DevOldMix = false;

        // The last update's buyers, their goods at home before the sale, what they bought and in which hour's slot, checked at the
        // next update once the game has settled the sales (see CheckLastBuyers).
        private static readonly List<(Entity Buyer, int GoodsBefore, Resource Resource, int Amount, int Slot)> buyers = new List<(Entity, int, Resource, int, int)>();

        /// <summary>The last whole game hour's sales, money spent and the money the sleepers had to spend, for the status line.</summary>
        internal static int LastSales;
        internal static long LastSpent, LastBudget;

        /// <summary>
        /// The game hour being shopped for. Its sellers and money wheel are found once, at the hour's first update (a
        /// 3-million-person city has 29,000 companies), then the sleepers are looked at a few hundred an update over the hour.
        /// </summary>
        private sealed class Hour
        {
            public List<Shop> Found;
            public MoneyWheel Wheel;
            public int[] StockLeft;
            /// <summary>The update each seller's stock was last read from the game in (see StockNow), and this update.</summary>
            public int[] ReadAt;
            public int Update;
            public Dictionary<Resource, List<int>> OfficesOf;
            public Entity ImportFrom;
            public EconomyParameterData Economy;
            public int Slot, SleepersLeft, PricedOut, Sales;
            public long Budget, Spent;
        }

        private static Hour current;

        /// <summary>Dev only: totals since the city loaded, and a switch that stops the sleepers' shopping (for comparing).</summary>
        internal static long DevUnitsSoFar, DevSpentSoFar;
        internal static int DevSalesSoFar, DevEmptiedSoFar;
        internal static long DevImportedSoFar, DevBudgetSoFar;
        internal static bool DevOff = false;

        /// <summary>Dev only: sleepers buy whatever goods they still have at home, as before 0.3.32 (for comparing).</summary>
        internal static bool DevBuyWithGoods = false;


        private struct Shop
        {
            public Entity Entity;
            public Resource Resource;
            public long Weight;
            public int Stock;
            public bool Office;
            /// <summary>What the seller gets for a unit: a shop the market price, an office the industrial price.</summary>
            public float Price;
            /// <summary>The market price, which sizes a household's purchase whoever sells it.</summary>
            public float Market;
        }

        /// <summary>
        /// The households asleep longest have woken and left the front of the list: the buyers' turn moves with it, so the
        /// next sale goes to the household after the last buyer, not to one further along (code review, 10 November 2026). It
        /// can go to -1, before the first: when the last buyer itself left, the next sale goes to the new first household.
        /// </summary>
        internal static void LeftTheFront(int count) => nextBuyer = System.Math.Max(-1, nextBuyer - count);

        /// <summary>
        /// Households the game removed leave the list from anywhere in it (<see cref="DormancySystem"/>'s WakeRemoved): the turn
        /// moves back by those at or before the last buyer, so the next sale still goes to the household after it (code review,
        /// 27 November 2026). Called before they leave the list.
        /// </summary>
        internal static void LeaveTheList(List<Entity> sleepers, HashSet<Entity> gone)
        {
            int before = 0;
            for (int index = 0; index <= nextBuyer && index < sleepers.Count; index++)
                if (gone.Contains(sleepers[index])) before++;
            LeftTheFront(before);
        }

        /// <summary>A city loaded, or the sleepers' shopping stopped: nothing found for an hour before carries over.</summary>
        internal static void Reset()
        {
            lastHour = uint.MaxValue;
            current = null;
            buyers.Clear();
            LastSales = 0;
            LastSpent = LastBudget = 0;
        }

        private static void Prefix(ResourceBuyerSystem __instance)
        {
            var dormancy = DormancySystem.Instance;
            if (DevOff || dormancy == null || dormancy.SleepingHouseholds == 0)
            {
                Reset();
                return;
            }
            var entities = __instance.EntityManager;
            // The last update's sales first, settled by its jobs by now: an hour starting below reads what the sleepers bought.
            if (buyers.Count > 0)
            {
                ((JobHandle)DependencyGetter.Invoke(__instance, null)).Complete();
                CheckLastBuyers(entities);
            }
            uint frame = __instance.m_SimulationSystem.frameIndex;
            uint hour = frame / FramesPerHour;
            if (hour != lastHour)
            {
                // The hour before is over: its totals are the last hour's. The first hour only starts the count, so a whole hour is
                // billed each time; a new start (a city loaded, or the limit back on) leaves out what sleepers bought before.
                if (current != null)
                {
                    LastSales = current.Sales;
                    LastSpent = current.Spent;
                    LastBudget = current.Budget;
                }
                bool first = lastHour == uint.MaxValue;
                lastHour = hour;
                current = null;
                if (first) boughtByHour.Clear();
                else current = StartHour(__instance, entities, dormancy, hour);
            }
            var sleepers = dormancy.SleepingHouseholdList;
            // Fewer asleep than are left to look at (some woke during the hour): no more than are there, so the turn doesn't go
            // round to the same households again within the hour.
            if (current != null && current.SleepersLeft > sleepers.Count) current.SleepersLeft = sleepers.Count;
            // This update's share of the sleepers still to look at, spread over the updates left in the hour.
            int visits = current == null || current.Wheel.Seller < 0 ? 0
                : SleeperShopping.VisitsThisUpdate(current.SleepersLeft, FramesPerHour - frame % FramesPerHour,
                    __instance.GetUpdateInterval(SystemUpdatePhase.GameSimulation), MaxVisitsPerUpdate);
            if (visits == 0) return;
            // The queue was last used by the system's own jobs, finished once its dependencies are.
            ((JobHandle)DependencyGetter.Invoke(__instance, null)).Complete();
            ShopSlice(__instance, entities, dormancy, current, sleepers, visits);
        }

        /// <summary>
        /// The hour's sellers, shared out over what households buy, and its money: found once an hour, not at every update (a
        /// 3-million-person city has 29,000 companies).
        /// </summary>
        private static Hour StartHour(ResourceBuyerSystem system, EntityManager entities, DormancySystem dormancy, uint hour)
        {
            MakeQueries(entities);
            if (economyParameters.IsEmptyIgnoreFilter) return null;
            long budget = HourlySpending(dormancy.SleepingHouseholds);
            DevBudgetSoFar += budget;
            var found = Sellers(entities, system.m_ResourceSystem.GetPrefabs());
            if (!DevOldMix) WeighByWhatAwakeHouseholdsBuy(system.World.GetOrCreateSystemManaged<CityProductionStatisticSystem>(), found);
            int slot = (int)(hour % 24);
            foreach (var units in boughtByHour.Values) units[slot] = 0;
            var weights = new long[found.Count];
            for (int index = 0; index < found.Count; index++) weights[index] = found[index].Weight;
            // Where the wheel's pointer starts moves on each hour (by the golden ratio, which never repeats), so an hour that runs
            // out of buyers before the money still reaches every seller over the hours (code review, 8 November 2026).
            pickOffset = (pickOffset + 0.6180339887) % 1.0;
            var started = new Hour
            {
                Found = found,
                Wheel = new MoneyWheel(weights, budget, pickOffset),
                StockLeft = new int[found.Count],
                ReadAt = new int[found.Count],
                OfficesOf = new Dictionary<Resource, List<int>>(),
                ImportFrom = ImportSeller(),
                Economy = economyParameters.GetSingleton<EconomyParameterData>(),
                Slot = slot,
                SleepersLeft = dormancy.SleepingHouseholds,
                Budget = budget,
            };
            for (int index = 0; index < found.Count; index++)
            {
                started.StockLeft[index] = found[index].Stock;
                if (!found[index].Office || found[index].Entity == Entity.Null) continue;
                if (!started.OfficesOf.TryGetValue(found[index].Resource, out var list)) started.OfficesOf[found[index].Resource] = list = new List<int>();
                list.Add(index);
            }
            return started;
        }

        /// <summary>
        /// The next few sleeping households in turn (the turn carries over from update to update and hour to hour, so every
        /// household gets its go): one that would shop buys from the seller at the wheel's pointer. One sale per shop put each
        /// shop's whole share on one household, the same few households every hour (code review, 8 November 2026).
        /// </summary>
        private static void ShopSlice(ResourceBuyerSystem system, EntityManager entities, DormancySystem dormancy, Hour hour, IReadOnlyList<Entity> sleepers, int visits)
        {
            var found = hour.Found;
            var stockLeft = hour.StockLeft;
            var wheel = hour.Wheel;
            hour.Update++;
            for (int tries = 0; tries < visits && wheel.Seller >= 0; tries++)
            {
                hour.SleepersLeft--;
                nextBuyer = (nextBuyer + 1) % sleepers.Count;
                Entity buyer = sleepers[nextBuyer];
                long most = MostItCanSpend(entities, dormancy, hour.Economy, buyer);
                if (most <= 0) continue;
                // An office out of these goods passes the sale to another office that has them; only once no office in the
                // city has any do they come from outside, as the game buys them for households. Goods from shops never do. A
                // seller with nothing to sell, or gone since the hour began, keeps the rest of its share this hour.
                int from = -1;
                while (wheel.Seller >= 0)
                {
                    var at = found[wheel.Seller];
                    from = wheel.Seller;
                    if (StockNow(entities, hour, from) <= 0 && at.Office) from = OfficeWithStock(entities, hour, at.Resource);
                    if (from < 0 && hour.ImportFrom != Entity.Null && !Alive(entities, hour.ImportFrom)) hour.ImportFrom = Entity.Null;
                    if (at.Price > 0f && at.Market > 0f && (from >= 0 ? stockLeft[from] > 0 : at.Office && hour.ImportFrom != Entity.Null)) break;
                    wheel.Skip();
                }
                if (wheel.Seller < 0) break;
                var shop = found[wheel.Seller];
                bool import = from < 0;
                // As much as its money buys at market price, up to the most the game's households buy in one go
                // (HouseholdBehaviorSystem). ponytail: a game mode's demand multiplier on that (1 unless a mode sets one) is left out.
                long amount = System.Math.Min(HouseholdBehaviorSystem.kMaxHouseholdNeedAmount, (long)(most / shop.Market));
                amount = System.Math.Min(amount, (long)(wheel.Left / shop.Price));
                if (!import) amount = System.Math.Min(amount, stockLeft[from]);
                if (amount <= 0)
                {
                    // Not one unit left in the hour's money: done; otherwise this household can't afford one here, as an awake
                    // household sometimes can't the goods it picked. Once that many in a row can't, the seller keeps the rest of
                    // its share this hour, as one sold out does: left at the pointer, a seller too dear for the poorer sleepers
                    // held up every seller after it for the hour (code review, 14 December 2026).
                    if (wheel.Left < shop.Price) { hour.SleepersLeft = 0; break; }
                    if (++hour.PricedOut >= PricedOutInARow) { wheel.Skip(); hour.PricedOut = 0; }
                    continue;
                }
                hour.PricedOut = 0;
                if (!import)
                {
                    stockLeft[from] -= (int)amount;
                    if (stockLeft[from] == 0) DevEmptiedSoFar++;
                }
                else DevImportedSoFar += amount;
                DevUnitsSoFar += amount;
                if (!boughtByHour.TryGetValue(shop.Resource, out var bought)) boughtByHour[shop.Resource] = bought = new long[24];
                bought[hour.Slot] += amount;
                // As the game sells to households: a shop at its market price, an office at the industrial price. No trip either way.
                system.m_SalesQueue.Enqueue(new ResourceBuyerSystem.SalesEvent
                {
                    m_Flags = shop.Office ? ResourceBuyerSystem.SaleFlags.Virtual | (import ? ResourceBuyerSystem.SaleFlags.ImportFromOC : 0)
                        : ResourceBuyerSystem.SaleFlags.CommercialSeller | ResourceBuyerSystem.SaleFlags.Virtual,
                    m_Buyer = buyer,
                    m_Seller = import ? hour.ImportFrom : found[from].Entity,
                    m_Resource = shop.Resource,
                    m_Amount = (int)amount,
                });
                // Its goods used up to now before the sale adds to them (and before they're noted, to spot a sale turned down).
                dormancy.SettleGoods(buyer);
                buyers.Add((buyer, entities.GetComponentData<Household>(buyer).m_Resources, shop.Resource, (int)amount, hour.Slot));
                hour.Sales++;
                DevSalesSoFar++;
                // Not rounded down: a unit of something cheaper than 1 would move the wheel on by nothing.
                double cost = amount * (double)shop.Price;
                hour.Spent += (long)cost;
                DevSpentSoFar += (long)cost;
                wheel.Spend(cost);
            }
            // The hour's money is spent: nobody else shops until the next hour.
            if (wheel.Seller < 0) hour.SleepersLeft = 0;
        }

        /// <summary>True if the seller still exists: the hour's sellers are found at its start and kept over its updates.</summary>
        private static bool Alive(EntityManager entities, Entity seller) =>
            seller != Entity.Null && entities.Exists(seller) && !entities.HasComponent<Deleted>(seller);

        /// <summary>
        /// A sale moves its price from the buyer's money to its goods at home, as for any household, and the sleeper uses them up
        /// at the game's rate (<see cref="DormancySystem"/>'s look at sleepers). Before 0.3.30 the game used goods up only for
        /// households awake, so every purchase a sleeper made stayed in its home (a player's Household Wealth chart went from 50
        /// million to 2.4 billion, 21 November 2026), and each buyer's goods went back to what they were before the sale; that
        /// left the goods it fell asleep with untouched, so a sleeper in debt never ran short. A sale the game turned down still
        /// comes off the sleepers' record of what they bought. Checked at the next update, once the game's jobs have settled the
        /// sales on their own: settling them at once after every update held the frame up as often (ponytail: a goods
        /// check one update later; what the buyer used up in those 16 frames is a few units).
        /// </summary>
        private static void CheckLastBuyers(EntityManager entities)
        {
            foreach (var (buyer, goodsBefore, resource, amount, slot) in buyers)
            {
                if (!entities.Exists(buyer) || !entities.HasComponent<Household>(buyer)) continue;
                var household = entities.GetComponentData<Household>(buyer);
                // A sale the game turned down (the seller sold out) added nothing, so it leaves the record of what the sleepers
                // bought too: the game's own count never had it (code review, 3 December 2026).
                if (household.m_Resources <= goodsBefore)
                {
                    if (boughtByHour.TryGetValue(resource, out var bought)) bought[slot] -= amount;
                    continue;
                }
                if (!DormancySystem.DevOldLeaving) continue;
                household.m_Resources = goodsBefore;
                entities.SetComponentData(buyer, household);
            }
            buyers.Clear();
        }

        /// <summary>
        /// The most this sleeping household spends in one sale at market price now, 0 if it doesn't shop. The game takes a sale's
        /// money even from a household without it, so charged regardless, sleepers ran into debt and the game moved them out (a
        /// player's 300,000-person city, 19 November 2026). Awake households only shop with money to spend, and keep back a day's
        /// rent and some more (<see cref="SleeperShopping.MostItCanSpend"/>). Sleepers charged down to their last coin had no rent
        /// left, and the game charges more than the market price (a busy shop's dearer price, its own cost of buying the goods in),
        /// so some went into debt; the game counts a household with no money and an income under its rent as one that can't afford
        /// it, and shows High rent where most can't (code review, 1 December 2026). And only once its goods at home are used up,
        /// as the game lets a household shop: buying with goods still at home, sleepers' goods piled up while those it skipped sat
        /// empty, so they used up a quarter less than awake households and their wealth grew twice as fast (the game's benchmark
        /// city, 13 December 2026).
        /// </summary>
        private static long MostItCanSpend(EntityManager entities, DormancySystem dormancy, EconomyParameterData economy, Entity household)
        {
            if (!entities.Exists(household) || !entities.HasComponent<Household>(household) || !entities.HasBuffer<Game.Economy.Resources>(household)) return 0;
            if (DormancySystem.DevOldShopping) return long.MaxValue;
            long money = EconomyUtils.GetResources(Resource.Money, entities.GetBuffer<Game.Economy.Resources>(household, true));
            // ponytail: the household's share of its building's upkeep, which the game also keeps back, is left out: rent is most of it.
            long rent = entities.HasComponent<PropertyRenter>(household) ? entities.GetComponentData<PropertyRenter>(household).m_Rent : 0;
            long most = SleeperShopping.MostItCanSpend(money, rent, HouseholdBehaviorSystem.kMinimumShoppingMoney);
            if (most <= 0 || DevBuyWithGoods || DormancySystem.DevOldLeaving) return most;
            return dormancy.OutOfGoods(household, economy) ? most : 0;
        }

        private static void MakeQueries(EntityManager entities)
        {
            if (queriesMade) return;
            queriesMade = true;
            awakeHouseholds = entities.CreateEntityQuery(ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>(),
                ComponentType.Exclude<TouristHousehold>(), ComponentType.Exclude<CommuterHousehold>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            shops = entities.CreateEntityQuery(ComponentType.ReadOnly<CommercialCompany>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<CompanyStatisticData>(), ComponentType.ReadOnly<Game.Economy.Resources>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            offices = entities.CreateEntityQuery(ComponentType.ReadOnly<OfficeCompany>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Game.Economy.Resources>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            outsideConnections = entities.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<Game.Economy.Resources>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            economyParameters = entities.CreateEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        /// <summary>
        /// Where goods with no weight come from when no office has them: an outside connection, as the game imports them for
        /// households (no trip, so which one doesn't matter). None in a city without connections: those sales are left out.
        /// </summary>
        private static Entity ImportSeller()
        {
            using (var found = outsideConnections.ToEntityArray(Allocator.Temp))
                return found.Length > 0 ? found[0] : Entity.Null;
        }

        /// <summary>What the sleepers spend in an hour: the awake households' spending on their last full day, per household.</summary>
        private static long HourlySpending(int sleeping)
        {
            using (var households = awakeHouseholds.ToComponentDataArray<Household>(Allocator.Temp))
            {
                if (households.Length == 0) return 0;
                long total = 0;
                foreach (var household in households) total += household.m_ShoppedValueLastDay;
                return total * sleeping / households.Length / 24;
            }
        }

        /// <summary>
        /// Shops and offices with what households buy, each weighted by its customers. The game counts a customer for every few
        /// minutes someone spends on an outing (a restaurant, say), and for every hotel guest each time it charges for the room,
        /// while the money the sleepers spend is what awake households spent shopping, never on outings or hotels. Weighted by
        /// those counts, places for outings and hotels got a share of it with each visit or stay counted several times over, and
        /// the game makes meals, entertainment and rooms from beverages and food (code review, 1 December 2026). Offices sell
        /// households the goods with no weight, as the game's own seller search has it (its ResourcePathfindSetup).
        /// </summary>
        private static List<Shop> Sellers(EntityManager entities, ResourcePrefabs resourcePrefabs)
        {
            var found = new List<Shop>();
            AddSellers(entities, resourcePrefabs, shops, false, found);
            if (DevOldMix) return found;
            AddSellers(entities, resourcePrefabs, offices, true, found);
            AddImports(entities, resourcePrefabs, found);
            return found;
        }

        /// <summary>An office with these goods left to sell now, or -1 if none has any.</summary>
        private static int OfficeWithStock(EntityManager entities, Hour hour, Resource resource)
        {
            if (!hour.OfficesOf.TryGetValue(resource, out var list)) return -1;
            foreach (int index in list) if (StockNow(entities, hour, index) > 0) return index;
            return -1;
        }

        /// <summary>
        /// What the seller has left to sell: read from the game the first time it's asked for in an update, less this update's sales
        /// to sleepers after that (the game settles them after the update), and 0 once it's gone. Read once at the hour's start and
        /// kept, the stock missed what awake households bought between updates, so sleepers bought from sellers already sold out:
        /// the game turned those sales down and the hour's money for them was lost (code review, 15 December 2026).
        /// </summary>
        private static int StockNow(EntityManager entities, Hour hour, int index)
        {
            if (hour.ReadAt[index] == hour.Update) return hour.StockLeft[index];
            hour.ReadAt[index] = hour.Update;
            var seller = hour.Found[index];
            hour.StockLeft[index] = Alive(entities, seller.Entity) && entities.HasBuffer<Game.Economy.Resources>(seller.Entity)
                ? EconomyUtils.GetResources(seller.Resource, entities.GetBuffer<Game.Economy.Resources>(seller.Entity, true)) : 0;
            return hour.StockLeft[index];
        }

        /// <summary>
        /// One seller from outside the city for each good with no weight that households buy and no office in the city has, so
        /// that good still gets its share. Goods some office has come from outside only once every office has run out (code
        /// review, 3 December 2026: an outside seller beside stocked offices took sales they would have made).
        /// </summary>
        private static void AddImports(EntityManager entities, ResourcePrefabs resourcePrefabs, List<Shop> found)
        {
            var iterator = ResourceIterator.GetIterator();
            while (iterator.Next())
            {
                if (!EconomyUtils.IsOfficeResource(iterator.resource)) continue;
                var resourcePrefab = resourcePrefabs[iterator.resource];
                if (!entities.HasComponent<ResourceData>(resourcePrefab)) continue;
                var data = entities.GetComponentData<ResourceData>(resourcePrefab);
                if (!SleeperShopping.HouseholdsShopFor(data.m_IsLeisure, data.m_BaseConsumption, data.m_CarConsumption)) continue;
                var resource = iterator.resource;
                if (found.Exists(seller => seller.Office && seller.Resource == resource)) continue;
                found.Add(new Shop { Entity = Entity.Null, Resource = iterator.resource, Weight = 1, Stock = 0, Office = true, Price = data.m_Price.x,
                    Market = EconomyUtils.GetMarketPrice(data) });
            }
        }

        private static void AddSellers(EntityManager entities, ResourcePrefabs resourcePrefabs, EntityQuery query, bool office, List<Shop> found)
        {
            using (var companies = query.ToEntityArray(Allocator.Temp))
            using (var prefabs = query.ToComponentDataArray<PrefabRef>(Allocator.Temp))
                for (int index = 0; index < companies.Length; index++)
                {
                    if (!entities.HasComponent<IndustrialProcessData>(prefabs[index].m_Prefab)) continue;
                    var resource = entities.GetComponentData<IndustrialProcessData>(prefabs[index].m_Prefab).m_Output.m_Resource;
                    if (resource == Resource.NoResource || resource == Resource.Vehicles) continue;
                    if (office && !EconomyUtils.IsOfficeResource(resource)) continue;
                    var resourcePrefab = resourcePrefabs[resource];
                    if (!entities.HasComponent<ResourceData>(resourcePrefab)) continue;
                    var data = entities.GetComponentData<ResourceData>(resourcePrefab);
                    if (!SleeperShopping.HouseholdsShopFor(data.m_IsLeisure, data.m_BaseConsumption, data.m_CarConsumption))
                    {
                        if (leftOut.Add(resource)) Mod.Logger.Info($"Sleepers' shopping leaves out {resource}: households don't shop for it.");
                        continue;
                    }
                    if (entities.GetComponentData<PropertyRenter>(companies[index]).m_Property == Entity.Null) continue;
                    int stock = EconomyUtils.GetResources(resource, entities.GetBuffer<Game.Economy.Resources>(companies[index], true));
                    if (stock <= 0) continue;
                    var statistics = entities.HasComponent<CompanyStatisticData>(companies[index]) ? entities.GetComponentData<CompanyStatisticData>(companies[index]) : default;
                    long weight = statistics.m_MonthlyCustomerCount + statistics.m_CurrentNumberOfCustomers + 1;
                    found.Add(new Shop { Entity = companies[index], Resource = resource, Weight = weight, Stock = stock, Office = office,
                        Price = office ? data.m_Price.x : EconomyUtils.GetMarketPrice(data), Market = EconomyUtils.GetMarketPrice(data) });
                }
        }

        /// <summary>
        /// Shares the money out over what households buy as the awake households share it out. The game counts what all citizens
        /// buy of each resource a day; less what the sleepers themselves bought in the last 24 game hours, that's the awake
        /// households' part. Before, all of it went to shops: in game 1.7 two thirds of what households spend goes on goods with
        /// no weight, which offices sell, so sleepers bought more from shops than the whole city did with nobody asleep and the
        /// shops ran out (test runs, 3 December 2026: 11.8 million units of goods a day from shops against 9.6 million with the
        /// mod off; shops with nothing left went from 284 to 500 in a fifth of a game day).
        /// </summary>
        private static void WeighByWhatAwakeHouseholdsBuy(CityProductionStatisticSystem statistics, List<Shop> found)
        {
            var resourceOf = new ulong[found.Count];
            var sellerWeights = new long[found.Count];
            var money = new Dictionary<ulong, double>();
            for (int index = 0; index < found.Count; index++)
            {
                var resource = found[index].Resource;
                resourceOf[index] = (ulong)resource;
                sellerWeights[index] = found[index].Weight;
                if (money.ContainsKey((ulong)resource)) continue;
                long sleepersBought = 0;
                if (boughtByHour.TryGetValue(resource, out var hours)) foreach (long units in hours) sleepersBought += units;
                long awakeBought = System.Math.Max(0L, statistics.GetCityResourceUsages(CityProductionStatisticSystem.CityResourceUsage.Consumer.Citizens, resource) - sleepersBought);
                money[(ulong)resource] = awakeBought * (double)found[index].Price;
            }
            var weights = SleeperShopping.SellerWeights(resourceOf, sellerWeights, money);
            for (int index = 0; index < found.Count; index++)
            {
                var seller = found[index];
                seller.Weight = weights[index];
                found[index] = seller;
            }
        }
    }
}
