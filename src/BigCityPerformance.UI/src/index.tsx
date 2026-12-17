// Big City Performance UI entry. Each hook-up is in its own try/catch: a game update changing the interface must not break
// the rest of it. Registration pattern adapted from Placemaker (jackwrichards, GPL-3.0) by way of Footbridge Builder. Modified
// by TevBenji, 2026-11: the count in the population box; 2026-12: the performance report's panel.
import { ModRegistrar } from "cs2/modding";
import { PopulationBox } from "./PeopleInDetail";
import { ReportPanel } from "./ReportPanel";

const register: ModRegistrar = registry => {
    try { registry.append("Game", PopulationBox); }
    catch (error) { console.error("[BigCityPerformance] Population box registration failed", error); }
    try { registry.append("Game", ReportPanel); }
    catch (error) { console.error("[BigCityPerformance] Report panel registration failed", error); }
};
export default register;
