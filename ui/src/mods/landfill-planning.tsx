import React, { useState } from "react";
import { bindValue, useValue } from "cs2/api";
import { ActionButton, Dropdown } from "./landfill-ui-controls";
import styles from "./landfill-lifecycle.module.scss";

const snapshotBinding = bindValue<string>("landfillLifecycle", "planningSnapshot", "");
const referenceBinding = bindValue<string>("landfillLifecycle", "planningReference", "");
const horizons = [1, 3, 7, 14];
const shares = [25, 50, 75, 100];
const reserve = 0.20;

function readSnapshot(raw: string) {
    try {
        const values = JSON.parse(raw);
        if (Array.isArray(values) && values.length === 5 && values.every(Number.isFinite))
            return values as [number, number, number, number, number];
    } catch { return undefined; }
}

const number = (value: number, digits = 0) => value.toLocaleString(undefined, { maximumFractionDigits: digits });
const mass = (capacity: number) => `${number(capacity / 1000, 1)} t`;

export function LandfillPlanning() {
    const snapshot = readSnapshot(useValue(snapshotBinding));
    const reference = useValue(referenceBinding);
    const [days, setDays] = useState(3);
    const [share, setShare] = useState(25);
    if (!snapshot || snapshot[0] < 0) return <p>City data will appear once a city is loaded.</p>;

    const [population, dailyWaste, base, density, free] = snapshot;
    const routedDaily = dailyWaste * share / 100;
    const target = Math.ceil(routedDaily * days * (1 + reserve) / 1000) * 1000;
    const area = density > 0 ? Math.ceil(Math.max(0, target - base) / density) : undefined;
    const hasDemand = dailyWaste > 0;

    return <div className={styles.planning}>
        <dl className={styles.detailsList}>
            <dt>City population</dt><dd>{number(population)}</dd>
            <dt>City garbage production</dt><dd>{mass(dailyWaste)} / game day</dd>
            {population > 0 && hasDemand && <><dt>Production per 1,000 residents</dt><dd>{mass(dailyWaste * 1000 / population)} / game day</dd></>}
            <dt>Free storage at active, operating landfills</dt><dd>{mass(free)}</dd>
        </dl>
        <Dropdown label="Sizing assumptions" defaultOpen>
            <div aria-label="Share of city garbage">
                <strong>Share routed to the new landfill</strong>
                <div className={styles.buttonRow}>{shares.map(value => <ActionButton key={value}
                    current={share === value} className={share === value ? styles.activeTab : ""} onClick={() => setShare(value)}>
                    {value}%
                </ActionButton>)}</div>
            </div>
            <div aria-label="Days of storage">
                <strong>Storage buffer in game days</strong>
                <div className={styles.buttonRow}>{horizons.map(value => <ActionButton key={value}
                    current={days === value} className={days === value ? styles.activeTab : ""} onClick={() => setDays(value)}>
                    {value}
                </ActionButton>)}</div>
            </div>
            <p className={styles.note}>The target adds 20% headroom and assumes the incoming waste stays in storage. Choose the share you expect this landfill to handle.</p>
        </Dropdown>
        <Dropdown label="Recommended landfill size" defaultOpen>
            {hasDemand ? <>
                <dl className={styles.detailsList}>
                    <dt>Waste routed to this landfill</dt><dd>{mass(routedDaily)} / game day</dd>
                    <dt>Recommended storage capacity</dt><dd>{mass(target)}</dd>
                    {reference && <><dt>Reference landfill</dt><dd>{reference}</dd><dt>Base building storage</dt><dd>{mass(base)}</dd></>}
                    {area !== undefined && <>
                        <dt>Recommended storage area</dt><dd>{area === 0 ? "Base capacity covers target" : `${number(area)} m²`}</dd>
                        {area > 0 && <><dt>Equivalent square</dt><dd>≈ {number(Math.sqrt(area), 1)} m per side</dd></>}
                    </>}
                </dl>
                {area === undefined ? <p className={styles.note}>Storage area depends on the landfill prefab. The capacity target is available while the area coefficient is unavailable.</p>
                    : <p className={styles.note}>This area is for waste storage. Allow extra room for the building and its road connection.</p>}
            </> : <p className={styles.note}>The game has yet to report garbage production. Let the city run to calculate a size from measured demand.</p>}
        </Dropdown>
    </div>;
}
