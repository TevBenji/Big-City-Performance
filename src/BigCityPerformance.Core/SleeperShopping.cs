// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
using System.Collections.Generic;

namespace BigCityPerformance.Core
{
    /// <summary>The game's own shopping rules for awake households, which sleeping households' shopping follows too.</summary>
    public static class SleeperShopping
    {
        /// <summary>
        /// True if households ever shop for this resource. The game picks what a household buys by how much it consumes,
        /// leaving leisure out (people get that on outings, not shopping), plus what its cars use. Anything else households
        /// never buy.
        /// </summary>
        public static bool HouseholdsShopFor(bool leisure, float baseConsumption, int carConsumption) =>
            (!leisure && baseConsumption > 0f) || carConsumption > 0;

        /// <summary>
        /// The most a household with this money and rent spends in one sale at market price, 0 if it doesn't shop. As the game
        /// has it for awake households: after a day's rent, at least <paramref name="minimumMoney"/> left and the sale within it,
        /// and at the till the minimum kept back with room for a price 1.4 times the market's (a busy shop's dearer price).
        /// </summary>
        public static long MostItCanSpend(long money, long rent, int minimumMoney)
        {
            long afterRent = money - rent;
            return afterRent < minimumMoney ? 0 : System.Math.Min(afterRent, (money - minimumMoney) * 10 / 14);
        }

        /// <summary>
        /// True if a household's goods at home are gone by now: none left, or what the game's rate (<paramref name="perDay"/>)
        /// uses up in the <paramref name="frames"/> since they were last counted covers them. The game lets a household shop
        /// only then (HouseholdBehaviorSystem picks something to buy once its goods are at 0).
        /// </summary>
        public static bool OutOfGoods(int goods, float perDay, uint frames) => goods <= 0 || SleeperLeaving.GoodsUsed(perDay, frames) >= goods;

        /// <summary>
        /// How many of the <paramref name="left"/> sleepers still to look at this hour to look at in this update: an even share
        /// over the updates left in the hour (one every <paramref name="framesPerUpdate"/> frames in the <paramref name="framesLeft"/>
        /// frames to the hour's end, this one included), so the last update takes what's left, but never more than
        /// <paramref name="most"/>.
        /// </summary>
        public static int VisitsThisUpdate(int left, uint framesLeft, int framesPerUpdate, int most)
        {
            if (left <= 0 || most <= 0) return 0;
            long updatesLeft = System.Math.Max(1L, (framesLeft + (long)framesPerUpdate - 1) / System.Math.Max(1, framesPerUpdate));
            return (int)System.Math.Min(most, (left + updatesLeft - 1) / updatesLeft);
        }

        /// <summary>
        /// Each seller's weight when the money is shared out over resources as awake households share theirs: a resource gets
        /// its part of <paramref name="moneyByResource"/>, spread over that resource's sellers by their own weights. With nothing
        /// known yet of what households buy (a city just loaded), the sellers' own weights stand.
        /// </summary>
        public static long[] SellerWeights(ulong[] resourceOf, long[] sellerWeights, IReadOnlyDictionary<ulong, double> moneyByResource)
        {
            var sellersOf = new Dictionary<ulong, long>();
            for (int index = 0; index < resourceOf.Length; index++)
            {
                sellersOf.TryGetValue(resourceOf[index], out long sum);
                sellersOf[resourceOf[index]] = sum + sellerWeights[index];
            }
            double totalMoney = 0;
            foreach (var resource in sellersOf.Keys)
                if (moneyByResource.TryGetValue(resource, out double money) && money > 0) totalMoney += money;
            if (totalMoney <= 0) return (long[])sellerWeights.Clone();
            // ponytail: scaled to a billion in all, fine enough for the few thousand sales an hour they share out.
            var weights = new long[resourceOf.Length];
            for (int index = 0; index < resourceOf.Length; index++)
            {
                moneyByResource.TryGetValue(resourceOf[index], out double money);
                long sellers = sellersOf[resourceOf[index]];
                if (money <= 0 || sellers <= 0) continue;
                weights[index] = (long)(1e9 * money / totalMoney * sellerWeights[index] / sellers);
            }
            return weights;
        }
    }
}
