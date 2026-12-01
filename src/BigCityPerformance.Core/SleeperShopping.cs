// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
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
    }
}
