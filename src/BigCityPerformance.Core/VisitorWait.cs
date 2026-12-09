// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.

namespace BigCityPerformance.Core
{
    /// <summary>
    /// How long a park or other leisure place may stay empty before game 1.7 shows its "No visitors" icon: the game waits a quarter
    /// of a day with nobody there, counting only 6:00-23:00, and one visitor starts the wait over (VisitLocationNotificationSystem).
    /// Sleepers never go out, so with most of the city asleep a place sees only the awake share of its visitors and goes empty far
    /// sooner: a player had 75 such icons (Discord, 9 December 2026). The wait is stretched by the share asleep, so a place is
    /// flagged only when it would be as empty with everyone awake; with nobody asleep it is the game's own.
    /// </summary>
    public static class VisitorWait
    {
        /// <summary>Below a hundredth of the households awake the wait stops growing: a hundred times the game's.</summary>
        public const float LeastAwake = 0.01f;

        public static float Days(float gameDays, int awakeHouseholds, int allHouseholds) =>
            allHouseholds <= 0 || awakeHouseholds >= allHouseholds ? gameDays : gameDays / System.Math.Max(LeastAwake, (float)awakeHouseholds / allHouseholds);
    }
}
