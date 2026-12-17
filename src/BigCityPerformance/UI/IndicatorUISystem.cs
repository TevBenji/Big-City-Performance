// Big City Performance. Original work by TevBenji, 2026-11. GPL-3.0.
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BigCityPerformance.Core;
using BigCityPerformance.Diagnostics;
using BigCityPerformance.People;
using BigCityPerformance.Settings;
using Colossal.UI.Binding;
using Game.SceneFlow;
using Game.UI;
using Game.UI.Menu;
using UnityEngine.Scripting;

namespace BigCityPerformance.UI
{
    /// <summary>
    /// Feeds the count in the population box: one JSON string, refreshed about once a second, every word already in the
    /// player's language, so the panel only lays it out. Shown only while people are actually asleep (the city is bigger than
    /// the limit) and the player hasn't turned it off. A click opens the mod's page in Options. Also feeds the panel a performance
    /// report opens when it finishes, until the player closes it.
    /// </summary>
    public sealed partial class IndicatorUISystem : UISystemBase
    {
        private const string Group = "BigCityPerformance";
        private const int ModsInChart = 5;
        private ValueBinding<string> indicator, report;
        private PerformanceReport.Chart shown;
        private string shownLocale;
        private float next;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            AddBinding(indicator = new ValueBinding<string>(Group, "indicator", "{}"));
            AddBinding(new TriggerBinding(Group, "openOptions", OpenOptions));
            AddBinding(report = new ValueBinding<string>(Group, "report", "{}"));
            AddBinding(new TriggerBinding(Group, "closeReport", () => PerformanceReport.Panel = null));
        }

        [Preserve]
        protected override void OnUpdate()
        {
            base.OnUpdate();
            // Rebuilt when the report changes or the player picks another language while it is open.
            string locale = GameManager.instance?.localizationManager?.activeLocaleId ?? "en-US";
            if (PerformanceReport.Panel != shown || locale != shownLocale) report.Update(ReportJson(shown = PerformanceReport.Panel, shownLocale = locale));
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < next) return;
            next = now + 1f;
            indicator.Update(Json());
        }

        private static string Json()
        {
            var settings = Mod.Settings;
            var dormancy = DormancySystem.Instance;
            if (settings == null || !settings.ShowOnScreen || !settings.LimitPeople || dormancy == null || !dormancy.Ready || dormancy.SleepingHouseholds == 0)
                return "{\"show\":false}";
            var words = Translations.For(GameManager.instance?.localizationManager?.activeLocaleId ?? "en-US");
            int limit = settings.AutoLimit ? ClockWatch.Auto.Limit : settings.PeopleInDetail * 1000;
            var rows = new List<string[]>
            {
                new[] { words["StatusPeople"], LiveStatus.People },
                new[] { words["StatusSpeed"], LiveStatus.Speed },
                new[] { words["Indicator.Limit"], (settings.AutoLimit ? words["Indicator.Automatic"] : words["Indicator.Fixed"]) + ": " + limit.ToString("N0", CultureInfo.InvariantCulture) },
                new[] { words["StatusStops"], LiveStatus.Stops },
            };
            int atHome = System.Math.Max(0, LiveStatus.Population - LiveStatus.InDetail);
            var json = new StringBuilder("{\"show\":true");
            json.Append(",\"count\":").Append(Quote(Compact(LiveStatus.InDetail)));
            json.Append(",\"auto\":").Append(settings.AutoLimit ? "true" : "false");
            json.Append(",\"title\":").Append(Quote("Big City Performance"));
            json.Append(",\"rows\":[");
            for (int index = 0; index < rows.Count; index++)
            {
                if (index > 0) json.Append(',');
                json.Append('[').Append(Quote(rows[index][0])).Append(',').Append(Quote(rows[index][1])).Append(']');
            }
            json.Append("],\"footer\":").Append(Quote(string.Format(words["Indicator.AtHome"], atHome.ToString("N0", CultureInfo.InvariantCulture))));
            json.Append(",\"hint\":").Append(Quote(words["Indicator.Click"]));
            return json.Append('}').ToString();
        }

        /// <summary>
        /// The report's panel: the main thread's time per simulation step as one bar split between the game and each mod, the
        /// slices' names and times, and whether the processor or the graphics card set the pace.
        /// </summary>
        private static string ReportJson(PerformanceReport.Chart chart, string locale)
        {
            if (chart == null) return "{\"show\":false}";
            var words = Translations.For(locale);
            var slices = ReportSlices.Of(chart.ByOwner, SystemTimes.Game, ModsInChart, words["Report.OtherMods"]);
            double total = 0;
            foreach (var slice in slices) total += slice.Value;
            var json = new StringBuilder("{\"show\":true");
            json.Append(",\"title\":").Append(Quote(words["Report.Title"]));
            json.Append(",\"heading\":").Append(Quote(string.Format(words[chart.PerFrame ? "Report.MainThreadPaused" : "Report.MainThread"], total.ToString("F1", CultureInfo.InvariantCulture))));
            json.Append(",\"slices\":[");
            for (int index = 0; index < slices.Count; index++)
            {
                if (index > 0) json.Append(',');
                string name = slices[index].Key == SystemTimes.Game ? words["Report.Game"] : slices[index].Key;
                double share = total > 0 ? slices[index].Value / total * 100 : 0;
                json.Append('[').Append(Quote(name)).Append(',').Append(Quote(slices[index].Value.ToString("F2", CultureInfo.InvariantCulture) + " ms"))
                    .Append(',').Append(share.ToString("F1", CultureInfo.InvariantCulture)).Append(']');
            }
            string main = chart.MainMs.ToString("F0", CultureInfo.InvariantCulture), gpu = chart.GpuMs.ToString("F0", CultureInfo.InvariantCulture);
            string pace = chart.GpuMs <= 0 ? words["Report.NoTimings"]
                : string.Format(words[chart.MainMs >= chart.GpuMs * 0.9 ? "Report.Processor" : "Report.GraphicsCard"], main, gpu);
            json.Append("],\"pace\":").Append(Quote(pace));
            json.Append(",\"hint\":").Append(Quote(words["Report.InLog"]));
            json.Append(",\"close\":").Append(Quote(words["Report.Close"]));
            return json.Append('}').ToString();
        }

        /// <summary>48k, 1.2M: short enough for the box.</summary>
        private static string Compact(int people)
        {
            if (people < 1000) return people.ToString(CultureInfo.InvariantCulture);
            if (people < 1000000) return (people / 1000).ToString(CultureInfo.InvariantCulture) + "k";
            return (people / 1000000f).ToString("0.0", CultureInfo.InvariantCulture) + "M";
        }

        private static string Quote(string text)
        {
            var quoted = new StringBuilder("\"");
            foreach (char character in text ?? "")
            {
                switch (character)
                {
                    case '"': quoted.Append("\\\""); break;
                    case '\\': quoted.Append("\\\\"); break;
                    case '\n': quoted.Append("\\n"); break;
                    case '\r': break;
                    case '\t': quoted.Append("\\t"); break;
                    default:
                        if (character < ' ') quoted.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        else quoted.Append(character);
                        break;
                }
            }
            return quoted.Append('"').ToString();
        }

        private void OpenOptions()
        {
            try
            {
                if (Mod.Settings != null) World.GetOrCreateSystemManaged<OptionsUISystem>().OpenPage(Mod.Settings.id, null, false);
            }
            catch (System.Exception error) { Mod.Logger.Warn($"Could not open the settings: {error.Message}"); }
        }
    }
}
