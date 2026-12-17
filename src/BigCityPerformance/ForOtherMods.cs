// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
using BigCityPerformance.Settings;

namespace BigCityPerformance
{
    /// <summary>
    /// For other mods, read by reflection so they need no reference to this one:
    /// <c>Type.GetType("BigCityPerformance.ForOtherMods, BigCityPerformance")?.GetProperty("PeoplePerPersonInDetail")?.GetValue(null)</c>.
    /// With the people limit on, most of a city sleeps at home and only the people simulated in detail go out, so a mod that
    /// draws or counts the people in the streets (Bustling Streets draws a figure for each pedestrian) sees a fraction of the
    /// city. It can multiply by this to show the whole city.
    /// </summary>
    public static class ForOtherMods
    {
        /// <summary>
        /// How many of the city's people each person simulated in detail stands for: 1 with nobody asleep or no city loaded, 10
        /// with one in ten awake. Refreshed about once a second.
        /// </summary>
        public static float PeoplePerPersonInDetail =>
            LiveStatus.InDetail <= 0 || LiveStatus.Population <= LiveStatus.InDetail ? 1f : (float)LiveStatus.Population / LiveStatus.InDetail;
    }
}
