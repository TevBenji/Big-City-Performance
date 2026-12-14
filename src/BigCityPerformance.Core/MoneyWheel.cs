// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
namespace BigCityPerformance.Core
{
    /// <summary>
    /// Shares an amount of money out over sellers by their weights when every sale is a different size: the sellers lie end to
    /// end round a wheel, each part as long as its share of the money. Each sale goes to the seller at the pointer and moves the
    /// pointer on by what it cost, so every seller gets its share whatever the sizes, and sellers of different kinds take turns
    /// rather than the first ones in the list taking everything. Once the pointer has gone all the way round the money is spent.
    /// </summary>
    public sealed class MoneyWheel
    {
        private readonly double[] parts;
        private double left, untilNext;

        /// <summary>The seller at the pointer, or -1 once the money is spent (or there's none, or no seller has a weight).</summary>
        public int Seller { get; private set; } = -1;

        /// <summary>Money not spent yet this time round.</summary>
        public double Left => left;

        /// <param name="offset">Where the pointer starts, 0 to 1 of the way round: moving it between rounds lets a round that
        /// stops early (no buyer left) reach every seller in turn, instead of the same first ones every time.</param>
        public MoneyWheel(long[] weights, long money, double offset)
        {
            long total = 0;
            foreach (long weight in weights) total += weight;
            parts = new double[weights.Length];
            if (total <= 0 || money <= 0) return;
            for (int index = 0; index < weights.Length; index++) parts[index] = (double)weights[index] * money / total;
            left = money;
            // From the wheel's start to the pointer, then onto the first seller whose part ends past it.
            double start = offset * money;
            Seller = 0;
            double end = parts[0];
            while (end <= start && Seller < parts.Length - 1) end += parts[++Seller];
            untilNext = end - start;
            if (untilNext <= 0) Move();
        }

        /// <summary>A sale at the seller at the pointer: the pointer moves on by what it cost.</summary>
        public void Spend(double cost)
        {
            left -= cost;
            untilNext -= cost;
            Move();
        }

        /// <summary>The seller at the pointer has nothing to sell: the rest of its part goes unspent.</summary>
        public void Skip()
        {
            left -= untilNext;
            untilNext = 0;
            Move();
        }

        private void Move()
        {
            if (left <= 0) { Seller = -1; return; }
            while (untilNext <= 0)
            {
                Seller = (Seller + 1) % parts.Length;
                untilNext += parts[Seller];
            }
        }
    }
}
