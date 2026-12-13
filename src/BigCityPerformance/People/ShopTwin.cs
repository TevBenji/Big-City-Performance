// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
using System.Collections.Generic;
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
using Unity.Mathematics;

namespace BigCityPerformance.People
{
    /// <summary>
    /// Sleeping households still shop, so shops and offices keep their customers. Each game hour they spend what the awake
    /// households spent per household on their last full day (the game keeps that figure for each one), split over what they
    /// buy as awake households split it (<see cref="WeighByWhatAwakeHouseholdsBuy"/>): goods from shops, and the goods with
    /// no weight (software, telecom, financial services, media) from offices, as the game sells them. Within each, sellers get
    /// their share in proportion to their real customers this month: places awake people like get the sleepers' custom too.
    /// It's paid in many
    /// smaller sales, each by the next sleeping household in turn, so every household pays its share over time. Each purchase goes
    /// into the game's own sales queue as a sale with no trip, so the game itself moves the money and the goods, counts the
    /// customer and uses up the shop's service, as for any other sale. Never vehicles: a household buying one gets a new car.
    /// </summary>
    [HarmonyPatch(typeof(ResourceBuyerSystem), "OnUpdate")]
    internal static class ShopTwin
    {
        // A game day is 262,144 simulation frames.
        private const uint FramesPerHour = 262144u / 24u;

        private static readonly System.Reflection.MethodInfo DependencyGetter = AccessTools.PropertyGetter(typeof(SystemBase), "Dependency");

        /// <summary>At most this many sales an hour, and none smaller than <see cref="SmallestSale"/> money.</summary>
        private const int MaxSalesPerHour = 4096;
        private const long SmallestSale = 200;

        private static uint lastHour = uint.MaxValue;
        private static int nextBuyer;
        private static double pickOffset;
        private static EntityQuery awakeHouseholds, shops, offices, outsideConnections;
        private static bool queriesMade;
        private static readonly HashSet<Resource> leftOut = new HashSet<Resource>();

        // What the sleepers bought of each resource in each of the last 24 game hours, to take out of the game's count of what
        // all citizens buy and leave the awake households' part.
        private static readonly Dictionary<Resource, long[]> boughtByHour = new Dictionary<Resource, long[]>();

        /// <summary>Dev only: everything from shops by their customers alone, as before 0.3.22 (for comparing).</summary>
        internal static bool DevOldMix = false;

        // This hour's buyers, their goods at home before the sale and what they bought, checked once the game has settled the
        // sales (see Postfix). Each sleeping household buys at most once an hour.
        private static readonly List<(Entity Buyer, int GoodsBefore, Resource Resource, int Amount)> buyers = new List<(Entity, int, Resource, int)>();
        private static int boughtSlot;

        /// <summary>Last hour's sales and money, for the test runner.</summary>
        internal static int LastSales;
        internal static long LastSpent;

        /// <summary>Dev only: totals since the city loaded, and a switch that stops the sleepers' shopping (for comparing).</summary>
        internal static long DevUnitsSoFar, DevSpentSoFar;
        internal static int DevSalesSoFar, DevEmptiedSoFar;
        internal static long DevImportedSoFar;
        internal static bool DevOff = false;

        private struct Shop
        {
            public Entity Entity;
            public Resource Resource;
            public long Weight;
            public int Stock;
            public bool Office;
            public float Price;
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

        private static void Prefix(ResourceBuyerSystem __instance)
        {
            var dormancy = DormancySystem.Instance;
            if (DevOff || dormancy == null || dormancy.SleepingHouseholds == 0)
            {
                lastHour = uint.MaxValue;
                return;
            }
            uint hour = __instance.m_SimulationSystem.frameIndex / FramesPerHour;
            if (hour == lastHour) return;
            // The first hour only starts the count, so a whole hour is billed each time.
            bool first = lastHour == uint.MaxValue;
            lastHour = hour;
            // A new start (a city loaded, or the limit back on): what sleepers bought before isn't in this count.
            if (first) boughtByHour.Clear();
            if (first) return;
            var entities = __instance.EntityManager;
            MakeQueries(entities);
            long budget = HourlySpending(dormancy.SleepingHouseholds);
            var prefabs = __instance.m_ResourceSystem.GetPrefabs();
            var found = Sellers(entities, prefabs);
            Entity importFrom = ImportSeller();
            if (!DevOldMix) WeighByWhatAwakeHouseholdsBuy(__instance.World.GetOrCreateSystemManaged<CityProductionStatisticSystem>(), found);
            long totalWeight = 0;
            foreach (var seller in found) totalWeight += seller.Weight;
            int slot = (int)(hour % 24);
            boughtSlot = slot;
            foreach (var units in boughtByHour.Values) units[slot] = 0;
            if (budget <= 0 || totalWeight == 0) return;
            // The queue was last used by the system's own jobs, finished once its dependencies are.
            ((JobHandle)DependencyGetter.Invoke(__instance, null)).Complete();
            var sleepers = dormancy.SleepingHouseholdList;
            // Many smaller sales, each charged to the next sleeping household in turn (the turn carries over from hour to hour), so
            // every household pays its share over time. One sale per shop put each shop's whole share on one household, the same
            // few households every hour (code review, 8 November 2026).
            int saleCount = (int)System.Math.Max(1L, System.Math.Min(System.Math.Min(sleepers.Count, MaxSalesPerHour), budget / SmallestSale));
            var weights = new long[found.Count];
            for (int index = 0; index < found.Count; index++) weights[index] = found[index].Weight;
            // Where the picks land moves on each hour (by the golden ratio, which never repeats), so when there are fewer sales
            // than shops every shop still gets its share over the hours (code review, 8 November 2026).
            pickOffset = (pickOffset + 0.6180339887) % 1.0;
            var counts = ShareOut.Counts(weights, saleCount, pickOffset);
            long perSale = budget / saleCount;
            int sales = 0, visited = 0;
            long spent = 0;
            bool noBuyerLeft = false;
            var charged = new HashSet<Entity>();
            var stockLeft = new int[found.Count];
            var officesOf = new Dictionary<Resource, List<int>>();
            for (int index = 0; index < found.Count; index++)
            {
                stockLeft[index] = found[index].Stock;
                if (!found[index].Office || found[index].Entity == Entity.Null) continue;
                if (!officesOf.TryGetValue(found[index].Resource, out var list)) officesOf[found[index].Resource] = list = new List<int>();
                list.Add(index);
            }
            for (int index = 0; index < found.Count && !noBuyerLeft; index++)
            {
                if (counts[index] == 0) continue;
                var shop = found[index];
                float price = shop.Price;
                if (price <= 0f) continue;
                for (int sale = 0; sale < counts[index]; sale++)
                {
                    // An office out of these goods passes the sale to another office that has them; only once no office in the
                    // city has any do they come from outside, as the game buys them for households. Goods from shops never do.
                    int from = index;
                    if (stockLeft[from] <= 0 && shop.Office) from = OfficeWithStock(officesOf, shop.Resource, stockLeft);
                    bool import = from < 0;
                    if (import && (!shop.Office || importFrom == Entity.Null)) break;
                    if (!import && stockLeft[from] <= 0) break;
                    int amount = import ? (int)(perSale / price) : (int)math.min(stockLeft[from], perSale / price);
                    if (amount <= 0) break;
                    Entity buyer = NextBuyerWhoCanPay(entities, sleepers, (long)(amount * price), charged, ref visited);
                    // Nobody left who can pay this much: the next shop's sales may be cheaper (a shop low on stock sells less).
                    if (buyer == Entity.Null) { noBuyerLeft = visited >= 2 * sleepers.Count; break; }
                    if (!import)
                    {
                        stockLeft[from] -= amount;
                        if (stockLeft[from] == 0) DevEmptiedSoFar++;
                    }
                    else DevImportedSoFar += amount;
                    DevUnitsSoFar += amount;
                    if (!boughtByHour.TryGetValue(shop.Resource, out var bought)) boughtByHour[shop.Resource] = bought = new long[24];
                    bought[slot] += amount;
                    // As the game sells to households: a shop at its market price, an office at the industrial price. No trip either way.
                    __instance.m_SalesQueue.Enqueue(new ResourceBuyerSystem.SalesEvent
                    {
                        m_Flags = shop.Office ? ResourceBuyerSystem.SaleFlags.Virtual | (import ? ResourceBuyerSystem.SaleFlags.ImportFromOC : 0)
                            : ResourceBuyerSystem.SaleFlags.CommercialSeller | ResourceBuyerSystem.SaleFlags.Virtual,
                        m_Buyer = buyer,
                        m_Seller = import ? importFrom : found[from].Entity,
                        m_Resource = shop.Resource,
                        m_Amount = amount,
                    });
                    if (entities.HasComponent<Household>(buyer))
                    {
                        // Its goods used up to now before the sale adds to them (and before they're noted, to spot a sale turned down).
                        DormancySystem.Instance?.SettleGoods(buyer);
                        buyers.Add((buyer, entities.GetComponentData<Household>(buyer).m_Resources, shop.Resource, amount));
                    }
                    sales++;
                    spent += (long)(amount * price);
                }
            }
            LastSales = sales;
            LastSpent = spent;
            DevSalesSoFar += sales;
            DevSpentSoFar += spent;
        }

        /// <summary>
        /// A sale moves its price from the buyer's money to its goods at home, as for any household, and the sleeper uses them up
        /// at the game's rate (<see cref="DormancySystem"/>'s look at sleepers). Before 0.3.30 the game used goods up only for
        /// households awake, so every purchase a sleeper made stayed in its home (a player's Household Wealth chart went from 50
        /// million to 2.4 billion, 21 November 2026), and each buyer's goods went back to what they were before the sale; that
        /// left the goods it fell asleep with untouched, so a sleeper in debt never ran short. A sale the game turned down still
        /// comes off the sleepers' record of what they bought.
        /// </summary>
        private static void Postfix(ResourceBuyerSystem __instance)
        {
            if (buyers.Count == 0) return;
            // The sales are settled by the job the system has just scheduled, not yet known to the other systems.
            ((JobHandle)DependencyGetter.Invoke(__instance, null)).Complete();
            var entities = __instance.EntityManager;
            foreach (var (buyer, goodsBefore, resource, amount) in buyers)
            {
                if (!entities.Exists(buyer) || !entities.HasComponent<Household>(buyer)) continue;
                var household = entities.GetComponentData<Household>(buyer);
                // A sale the game turned down (the seller sold out) added nothing, so it leaves the record of what the sleepers
                // bought too: the game's own count never had it (code review, 3 December 2026).
                if (household.m_Resources <= goodsBefore)
                {
                    if (boughtByHour.TryGetValue(resource, out var bought)) bought[boughtSlot] -= amount;
                    continue;
                }
                if (!DormancySystem.DevOldLeaving) continue;
                household.m_Resources = goodsBefore;
                entities.SetComponentData(buyer, household);
            }
            buyers.Clear();
        }

        /// <summary>
        /// The next sleeping household in turn that has the money and hasn't bought this hour, or none after a whole round. The
        /// game takes a sale's money even from a household without it, so charged regardless, sleepers ran into debt and the game
        /// moved them out (a player's 300,000-person city, 19 November 2026). Awake households only shop with money to spend,
        /// and keep back a day's rent and some more (<see cref="SleeperShopping.CanPay"/>). Sleepers charged down to their last
        /// coin had no rent left, and the game charges more than the market price (a busy shop's dearer price, its own cost of
        /// buying the goods in), so some went into debt; the game counts a household with no money and an income under its rent
        /// as one that can't afford it, and shows High rent where most can't (code review, 1 December 2026).
        /// </summary>
        private static Entity NextBuyerWhoCanPay(EntityManager entities, IReadOnlyList<Entity> sleepers, long cost, HashSet<Entity> charged, ref int visited)
        {
            // ponytail: at most two rounds of the sleepers a game hour, so a cheaper sale after a dear one can still find a buyer
            // without the search growing with the number of sales.
            for (int tries = 0; tries < sleepers.Count && visited < 2 * sleepers.Count; tries++)
            {
                visited++;
                nextBuyer = (nextBuyer + 1) % sleepers.Count;
                var household = sleepers[nextBuyer];
                if (charged.Contains(household)) continue;
                if (DormancySystem.DevOldShopping || CanPay(entities, household, cost))
                {
                    charged.Add(household);
                    return household;
                }
            }
            return Entity.Null;
        }

        private static bool CanPay(EntityManager entities, Entity household, long cost)
        {
            if (!entities.Exists(household) || !entities.HasBuffer<Game.Economy.Resources>(household)) return false;
            long money = EconomyUtils.GetResources(Resource.Money, entities.GetBuffer<Game.Economy.Resources>(household, true));
            // ponytail: the household's share of its building's upkeep, which the game also keeps back, is left out: rent is most of it.
            long rent = entities.HasComponent<PropertyRenter>(household) ? entities.GetComponentData<PropertyRenter>(household).m_Rent : 0;
            return SleeperShopping.CanPay(money, rent, cost, HouseholdBehaviorSystem.kMinimumShoppingMoney);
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

        /// <summary>An office with these goods left to sell this hour, or -1 if none has any.</summary>
        private static int OfficeWithStock(Dictionary<Resource, List<int>> officesOf, Resource resource, int[] stockLeft)
        {
            if (!officesOf.TryGetValue(resource, out var list)) return -1;
            foreach (int index in list) if (stockLeft[index] > 0) return index;
            return -1;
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
                found.Add(new Shop { Entity = Entity.Null, Resource = iterator.resource, Weight = 1, Stock = 0, Office = true, Price = data.m_Price.x });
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
                        Price = office ? data.m_Price.x : EconomyUtils.GetMarketPrice(data) });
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
