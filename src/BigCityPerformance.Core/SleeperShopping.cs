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
        /// True if a household with this money and rent would pay for a sale costing <paramref name="cost"/> at market price.
        /// As the game has it for awake households: after a day's rent, at least <paramref name="minimumMoney"/> left and
        /// enough for the sale, and at the till the minimum kept back with room for a price 1.4 times the market's.
        /// </summary>
        public static bool CanPay(long money, long rent, long cost, int minimumMoney)
        {
            long afterRent = money - rent;
            return afterRent >= minimumMoney && cost <= afterRent && cost * 14 <= (money - minimumMoney) * 10;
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
