import {ConversionPractice} from "./conversion-practice";
import React, { useState } from "react";
import { bindValue, trigger, useValue } from "cs2/api";
import { ActionButton, ConfirmationBox } from "./landfill-ui-controls";
import styles from "./landfill-lifecycle.module.scss";

const group = "landfillLifecycle";
export const showMaintenanceBinding = bindValue<boolean>(group, "showMaintenance", false);
const visualBinding = bindValue<string>(group, "visualReport", "");
const integrityBinding = bindValue<string>(group, "integrityReport", "");
const removalBinding = bindValue<string>(group, "removalReport", "");
const removalStatusBinding = bindValue<number>(group, "removalStatus", 0);
const restoreBinding = bindValue<boolean>(group, "canRestoreVisuals", false);

export function LandfillMaintenance({ showMaintenance, development, experiment }: {
    showMaintenance: boolean;
    development?: React.ReactNode;
    experiment?: React.ReactNode;
}) {
    const [selectedView, setView] = useState<"integrity" | "removal" | "development" | "experiment">(
        experiment ? "experiment" : showMaintenance ? "integrity" : "development",
    );
    const available = selectedView === "experiment" ? !!experiment : selectedView === "development" ? !!development : showMaintenance;
    const view = available ? selectedView : experiment ? "experiment" : showMaintenance ? "integrity" : "development";
    const [section,choose]=useState(0);
    const [confirm, setConfirm] = useState(false);
    const visuals = useValue(visualBinding);
    const integrity = useValue(integrityBinding);
    const removal = useValue(removalBinding);
    const status = useValue(removalStatusBinding);
    const canRestore = useValue(restoreBinding);
    const request = (action: number) => trigger(group, "maintenance", action);
    const removeStarted = status >= 2;
    return <>
        <nav className={styles.managementTabs} aria-label="Maintenance sections">
            {experiment && <ActionButton tab current={view === "experiment"} className={styles.workflowTab}
                tooltip="Open landfill utilities, including fill and hold."
                onClick={() => setView("experiment")}>Utilities</ActionButton>}
            {showMaintenance && <>
            <ActionButton tab current={view === "integrity"} className={styles.workflowTab}
                tooltip="Check landfill covers and the mod data attached to landfills."
                onClick={() => setView("integrity")}>Integrity</ActionButton>
            <ActionButton tab current={view === "removal"} className={styles.workflowTab}
                tooltip="Prepare this city for removal of Landfill Lifecycle."
                onClick={() => setView("removal")}>Mod removal</ActionButton>
            </>}
            {development && <ActionButton tab current={view === "development"} className={styles.workflowTab}
                tooltip="Open cover tests and development controls."
                onClick={() => setView("development")}>Development</ActionButton>}
        </nav>
        {view === "experiment" ? experiment : view === "development" ? <>
            <div className={`${styles.maintenanceConfirm} ${styles.developmentWarning}`} role="note">
                <strong>Development tools · Use at your own risk</strong>
                <p>These tools are unstable. They may disrupt the game or other mods and damage your save. Test on a disposable copy.</p>
            </div>
            <nav className={styles.managementTabs} aria-label="Development sections">
                {["General","Post-capping","Post-conversion"].map((name,i)=>
                    <ActionButton key={name} tab current={section===i} className={styles.workflowTab}
                        tooltip={i?"Open an isolated example of the original conversion interface.":"Open the existing development tools."}
                        onClick={()=>choose(i)}>{name}</ActionButton>)}
            </nav>
            {section===0&&development}
            <ConversionPractice completed={false} visible={section===1}/>
            <ConversionPractice completed visible={section===2}/>

        </> : view === "integrity" ? <>
            <h3>Landfill visual integrity</h3>
            <div className={styles.buttonRow}>
                <ActionButton disabled={removeStarted} tooltip="Check all marked landfill surfaces and capping plans."
                    onClick={() => request(1)}>Check all landfill visuals</ActionButton>
                <ActionButton disabled={!canRestore || removeStarted} tooltip="Restore covers whose ownership and intended appearance can be verified."
                    onClick={() => request(2)}>Restore intended visuals</ActionButton>
            </div>
            {visuals && <p className={styles.feedback} role="status">{visuals}</p>}
            <h3>Mod integrity</h3>
            <ActionButton disabled={removeStarted} tooltip="Check the lifecycle and conversion records attached to landfills."
                onClick={() => request(3)}>Check mod integrity</ActionButton>
            {integrity && <p className={styles.feedback} role="status">{integrity}</p>}
        </> : <>
            <h3>Prepare this city for mod removal</h3>
            <p className={styles.note}>Use a separate save. Preparation checks mod records and verifies ownership of covers and attached objects.</p>
            <div className={styles.buttonRow}>
                <ActionButton disabled={removeStarted} tooltip="Check for active work, invalid records, and any cover whose ownership is uncertain."
                    onClick={() => { setConfirm(false); request(4); }}>Prepare for removal</ActionButton>
                <ActionButton disabled={status !== 1} tooltip="Review the final confirmation for removing the verified cover entities and mod data."
                    onClick={() => setConfirm(true)}>Remove mod data</ActionButton>
                <ActionButton disabled={status !== 3 && status !== 4} tooltip="Check that mod records and covered entities are gone and the original landfill boundaries still match."
                    onClick={() => request(6)}>Verify removal integrity</ActionButton>
            </div>
            {status === 1 && confirm && <ConfirmationBox className={styles.maintenanceConfirm} onCancel={() => setConfirm(false)}>
                <p>This removes verified covers, lifecycle states, and conversion plans from the current city. Save that result as a separate file after verification.</p>
                <div className={styles.buttonRow}>
                    <ActionButton onClick={() => { setConfirm(false); request(5); }}>Confirm removal</ActionButton>
                    <ActionButton onClick={() => setConfirm(false)}>Cancel</ActionButton>
                </div>
            </ConfirmationBox>}
            {removal && <p className={styles.feedback} role="status">{removal}</p>}
        </>}
    </>;
}
