// Big City Performance. Original work by TevBenji, 2026-12. GPL-3.0.
// The panel a performance report opens when it finishes: the main thread's time per simulation step as one bar split between
// the game and each mod, a row per slice with its time and share, and whether the processor or the graphics card set the pace.
// Every word comes from the mod already in the player's language; the panel only lays it out.
import React from "react";
import { bindValue, trigger, useValue } from "cs2/api";
import { ErrorBoundary } from "./errorBoundary";
import styles from "./ReportPanel.module.css";

const GROUP = "BigCityPerformance";
const report = bindValue<string>(GROUP, "report", "{}");
// The game, then the five costliest mods, in this order; "other mods" (the seventh slice, when there is one) in grey.
// The six hues pass a colour-blind separation and contrast check against the panel's navy.
const COLOURS = ["#338ced", "#e76624", "#00a888", "#d28e05", "#e24d8b", "#0aac23"];
const OTHER = "#8a949c";

interface Report {
    show?: boolean;
    title?: string;
    heading?: string;
    slices?: [string, string, number][];  // name, time, share in percent
    pace?: string;
    hint?: string;
    close?: string;
}

/** Never throws: a broken value just hides the panel. */
function read(json: string): Report {
    try {
        const value = JSON.parse(json);
        return value && typeof value === "object" ? value : {};
    } catch { return {}; }
}

const colour = (index: number) => index < COLOURS.length ? COLOURS[index] : OTHER;

function Panel() {
    const data = read(useValue(report));
    if (!data.show) return null;
    const slices = data.slices ?? [];
    return <div className={styles.screen}>
        <div className={styles.panel}>
            <div className={styles.title}>
                <div className={styles.mark} />
                <span className={styles.titleText}>{data.title}</span>
                <div className={styles.close} onClick={() => trigger(GROUP, "closeReport")}>{data.close}</div>
            </div>
            <div className={styles.heading}>{data.heading}</div>
            <div className={styles.bar}>
                {slices.map(([name, , share], index) => share > 0 &&
                    <div key={name} className={styles.slice} style={{ flexGrow: share, backgroundColor: colour(index) }} />)}
            </div>
            {slices.map(([name, time, share], index) => <div key={name} className={styles.row}>
                <div className={styles.swatch} style={{ backgroundColor: colour(index) }} />
                <span className={styles.name}>{name}</span>
                <span className={styles.value}>{time}</span>
                <span className={styles.share}>{share.toFixed(0)}%</span>
            </div>)}
            {data.pace && <div className={styles.pace}>{data.pace}</div>}
            {data.hint && <div className={styles.hint}>{data.hint}</div>}
        </div>
    </div>;
}

export function ReportPanel() {
    return <ErrorBoundary name="report panel"><Panel /></ErrorBoundary>;
}
