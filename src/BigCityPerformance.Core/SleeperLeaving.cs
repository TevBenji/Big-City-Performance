// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.

namespace BigCityPerformance.Core
{
    /// <summary>
    /// Why a sleeping household wakes before its turn: the game would move it out (in the order it checks), or, OldAge, one of
    /// its people has reached the age the game ends their life at. The game's death check skips sleepers, so asleep they lived
    /// on until their turn awake, up to two game days (two months on the game's charts), and a player's 3-million-person city
    /// saw deaths fall from about 31,000 a month to 9,000 overnight (Discord, 15 December 2026). Awake, the game's own check
    /// ends their life and a hearse can come for them; asleep it couldn't (0.3.13).
    /// </summary>
    public enum LeaveReason { None, NoAdults, Unhappy, Broke, RentOverIncome, OldAge }

    /// <summary>
    /// Sleeping households and the game's reasons for leaving the city. The game only checks households awake: no adults, an
    /// unhappiness roll and money every 1,024 frames (HouseholdBehaviorSystem), and rent against income when one looks for a
    /// home (HouseholdFindPropertySystem). Their goods at home are only used up awake too, and count with their money, so a
    /// household asleep in debt kept the goods it had when it fell asleep and never ran short (a measurement on the 1M save, 12
    /// December 2026: 56% of sleepers in cash debt, their goods at home flat at about 18,000).
    /// </summary>
    public static class SleeperLeaving
    {
        /// <summary>A game day is 262,144 simulation frames.</summary>
        public const uint FramesPerDay = 262144;

        /// <summary>The game checks each household this often: 256 times a game day.</summary>
        public const uint CheckFrames = 1024;

        /// <summary>
        /// The longest a household stays awake for one reason. A home search waits on routes (HouseholdFindPropertySystem's queue
        /// of 80 frames, stretched up to 64 times while the route-finder is behind) and then a cool-down of 5,000 frames.
        /// </summary>
        public const uint MostAwakeFrames = 10240;

        /// <summary>The game's death check looks at each person this often: 16 times a game day (DeathCheckSystem).</summary>
        public const uint DeathCheckFrames = FramesPerDay / 16;

        /// <summary>The game's unhappiness roll only has a chance at this household happiness or below.</summary>
        public const int UnhappyAt = 30;

        /// <summary>The game moves a household out when its money, goods and income together are below this.</summary>
        public const long BrokeBelow = -1000;

        /// <summary>
        /// How many sleepers may wake to leave this top-up: half the turns awake due now at most, so a wave of them spreads out
        /// and the other sleepers keep taking turns (on the 1M save, 2 game days of goods used up at once took nearly every turn,
        /// 12 December 2026); within the top-up's batch after the job hunters; and never more kept awake to leave than an eighth
        /// of the households awake, a share of their own so job hunters can't fill it.
        /// </summary>
        public static int MostToWake(double turnsDue, int mostPerTopUp, int wokenForWork, int awakeHouseholds, int keptToLeave) =>
            System.Math.Max(0, System.Math.Min(System.Math.Min(mostPerTopUp - wokenForWork, (int)System.Math.Max(0, turnsDue) / 2),
                awakeHouseholds / 8 - keptToLeave));

        /// <summary>Goods at home a household uses up in <paramref name="frames"/>, at <paramref name="perDay"/> a game day.</summary>
        public static int GoodsUsed(float perDay, uint frames) =>
            perDay <= 0f ? 0 : (int)System.Math.Min(int.MaxValue, System.Math.Round((double)perDay * frames / FramesPerDay));

        /// <summary>
        /// What would move a household out if the game checked it now: no adult, happiness where the roll has a chance, money and
        /// goods with income below <see cref="BrokeBelow"/>, or rent above income with an adult who could earn it (the game spares
        /// households with no such adult, <paramref name="supportOnly"/>).
        /// </summary>
        public static LeaveReason Due(bool anyAdult, int happiness, long wealth, int income, bool supportOnly, int rent)
        {
            if (!anyAdult) return LeaveReason.NoAdults;
            if (happiness <= UnhappyAt) return LeaveReason.Unhappy;
            if (wealth + income < BrokeBelow) return LeaveReason.Broke;
            if (!supportOnly && income < rent) return LeaveReason.RentOverIncome;
            return LeaveReason.None;
        }

        /// <summary>
        /// Whether a household woken to leave stays awake: until the game has checked it twice for a sure reason, while its home
        /// search runs for rent, while still unhappy for the roll; never past <see cref="MostAwakeFrames"/>. At the end of a life,
        /// until the game's death check has come round once (after that a body waiting for a hearse keeps its household awake).
        /// </summary>
        public static bool StayAwake(LeaveReason reason, uint framesAwake, bool seekingHome, int happiness)
        {
            if (reason == LeaveReason.OldAge) return framesAwake < DeathCheckFrames + CheckFrames;
            if (framesAwake >= MostAwakeFrames) return false;
            switch (reason)
            {
                case LeaveReason.RentOverIncome: return seekingHome;
                case LeaveReason.Unhappy: return happiness <= UnhappyAt;
                default: return framesAwake < 2 * CheckFrames;
            }
        }
    }
}
