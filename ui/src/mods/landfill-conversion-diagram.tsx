import React from "react";
import styles from "./landfill-conversion.module.scss";

export type TemplateId = "meadow" | "solar";
export type Choices = { layout: number; ground: number; features: number; access: number; perimeter: number };

const trees = [
    [14, 26], [19, 20], [11, 57], [23, 72], [29, 78], [71, 20], [82, 25], [89, 46], [79, 70],
];
const grassBeds = [
    [34, 28], [52, 47], [63, 32], [43, 66], [66, 57],
];
const solarRows = [0, 1, 2, 3, 4, 5];

export function ConversionDiagram({ id, choices }: { id: TemplateId; choices: Choices }) {
    const meadow = id === "meadow";
    return <div className={styles.diagram} role="img" aria-label={`Overhead ${meadow ? "Meadow Park" : "Solar Park"} concept layout`}
        data-template={id} data-layout={choices.layout} data-ground={choices.ground} data-features={choices.features} data-access={choices.access} data-perimeter={choices.perimeter}>
        <span className={styles.diagramNorth} aria-hidden>↑ N</span>
        <div className={styles.diagramPlot}>
            {choices.perimeter > 0 && <span className={styles.planPerimeter} aria-hidden />}
            {choices.access > 0 && <span className={styles.planExtraAccess} aria-hidden />}
            {meadow ? <>
                <div className={styles.meadowPath} />
                {choices.layout === 1 && <div className={styles.meadowPathRight} />}
                {choices.layout !== 2 && <div className={styles.meadowAccess} />}
                {trees.map(([x, y]) => <span key={x} className={styles.planTree} style={{ left: `${x}%`, top: `${y}%` }} />)}
                {grassBeds.map(([x, y]) => <span key={x} className={styles.planPlanting} style={{ left: `${x}%`, top: `${y}%` }} />)}
                {choices.features === 0 && <><span className={styles.planDeck} /><span className={styles.planDeck} /></>}
                {choices.features === 1 && [28, 49, 68].map(x =>
                    <span key={x} className={styles.planBench} style={{ left: `${x}%` }} />)}
            </> : <>
                <div className={styles.solarAccess} />
                <div className={styles.solarArray}>
                    {solarRows.map(row => <div key={row} className={styles.solarRow}>
                        <i />{choices.layout !== 0 && <i />}
                    </div>)}
                </div>
                {choices.features === 0 && <div className={styles.solarYard} />}
                {choices.features === 1 && <div className={styles.solarFence} />}
            </>}
        </div>
        <span className={styles.diagramCaption} aria-hidden>Concept layout</span>
    </div>;
}
