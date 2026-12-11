// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.

namespace BigCityPerformance.Core
{
    /// <summary>
    /// How much the game's birth rates are raised while part of the city sleeps. The game gives each adult woman with a home a
    /// chance of a baby, sixteen times a game day (BirthSystem), and sleepers never get it; children still grow up and old people
    /// still die on time, so with most of a city asleep its children dwindled: a player's went from 73,000 to 24,000 (Discord, 11
    /// December 2026). Awake households, which take turns, get the rate times the share asleep, so the city as a whole has as
    /// many babies as with everyone awake.
    /// </summary>
    public static class BirthRate
    {
        /// <summary>
        /// The most the rate is raised: enough for a city with nine in ten households asleep. A household kept awake for long (out
        /// of work with a job open, an adult learner, someone out) gets the raised rate the whole time, a couple up to one baby a
        /// game day instead of the game's 0.1; past this a few households would get most of the city's babies.
        /// </summary>
        public const float MostStretch = 10f;

        /// <summary>The factor for the game's birth rates: 1 with nobody asleep.</summary>
        public static float Stretch(int awakeHouseholds, int allHouseholds) =>
            allHouseholds <= 0 || awakeHouseholds >= allHouseholds ? 1f
            : System.Math.Min(MostStretch, (float)allHouseholds / System.Math.Max(1, awakeHouseholds));
    }
}
