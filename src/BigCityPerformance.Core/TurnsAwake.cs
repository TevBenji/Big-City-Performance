// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
namespace BigCityPerformance.Core
{
    /// <summary>The sleepers' turns awake: how many wake in a top-up.</summary>
    public static class TurnsAwake
    {
        /// <summary>
        /// How many households wake this top-up, those woken for work or to leave among them, out of the turns <paramref name="due"/>
        /// (which builds up with game time). Woken early, a household takes its turn early: as many fewer of the longest asleep wake,
        /// now or, when more wake for work than turns are due, in the top-ups after, so waking early adds no turns.
        /// </summary>
        public static int Wake(ref double due, int sleeping, int wokenForWork)
        {
            int turns = System.Math.Max(0, System.Math.Min((int)due, sleeping));
            due -= System.Math.Max(turns, wokenForWork);
            return turns;
        }
    }
}
