import React, { useState } from "react";
import { bindValue, trigger, useValue } from "cs2/api";
import styles from "./landfill-lifecycle.module.scss";
import { ActionButton, ConfirmationBox } from "./landfill-ui-controls";

const group = "landfillLifecycle";
const modeBinding = bindValue<number>(group, "preGradeMode", 0);
const fullBinding = bindValue<boolean>(group, "preGradeFull", false);
const editableBinding = bindValue<boolean>(group, "preGradeEditable", false);
const resultBinding = bindValue<string>(group, "preGradeResult", "");

export function usePreGradeHold() { return useValue(modeBinding) === 2; }
export function useCanEmptyLandfill() {
    return useValue(modeBinding) === 3;
}

export function LandfillPreGrade({ siteKey, panel = "pre-capping" }: {
    siteKey: string;
    panel?: "pre-capping" | "experiment";
}) {
    const mode = useValue(modeBinding);
    const full = useValue(fullBinding);
    const editable = useValue(editableBinding);
    const result = useValue(resultBinding);
    const [confirmation, setConfirmation] = useState<"disable" | "empty">();
    const held = mode === 2;
    const canEmpty = mode === 3;
    const inPreCapping = panel === "pre-capping";
    const close = () => setConfirmation(undefined);
    const apply = (action: number) => {
        close();
        trigger(group, "preGradeAction", siteKey, action);
    };
    if (!mode) return null;
    return <>
        {panel === "experiment" && <div className={styles.preGradeActions}>
            <ActionButton disabled={!editable || held} onClick={() => apply(0)}>
                Set landfill to full and enable Pre-grade mode
            </ActionButton>
        </div>}
        {panel === "experiment" && canEmpty && <div className={styles.preGradeActions}>
            <ActionButton disabled={!editable} onClick={() => setConfirmation("empty")}>
                Empty landfill and return to operational state
            </ActionButton>
        </div>}
        {inPreCapping && <section className={styles.preGradeMode} aria-label="Pre-grade mode">
            <ActionButton toggle={held} disabled={!editable || (!held && !full)}
                tooltip={held ? "Review options for disabling Pre-grade mode." : full ? "Hold the current full landfill without adding waste." : "Available at full capacity. To fill manually, use Maintenance > Utilities."}
                onClick={() => held ? setConfirmation("disable") : apply(4)}>
                <span className={styles.preGradeDot} data-held={held} aria-hidden="true" /> Pre-grade mode: {held ? "on" : "off"}
            </ActionButton>
            <p>{held ? "Held at capacity. Processing, transfers and waste relocation are paused."
                : full ? "Enable to pause processing and transfers at the current full level." : "Available when full. To fill manually, use Maintenance > Utilities."}</p>
        </section>}
        {result && <p className={styles.feedback} role="status">{result}</p>}
        {inPreCapping && editable && confirmation === "disable" && held && <ConfirmationBox className={styles.preGradeConfirmation} onCancel={close}>
            <h3>Disable Pre-grade mode?</h3>
            <p>Processing, transfers, and waste relocation will resume. The landfill may fall below capacity and become ineligible for capping until it fills again. Unlocking Empty landfill still requires a separate confirmation to empty it.</p>
            <ActionButton className={styles.preGradeCancel} onClick={close}>Cancel and keep holding at capacity</ActionButton>
            <ActionButton className={styles.preGradeChoice} onClick={() => apply(1)}>
                Resume operations at the current fill level
            </ActionButton>
            <ActionButton className={styles.preGradeChoice} onClick={() => apply(2)}>
                Resume operations and unlock Empty landfill in Utilities
            </ActionButton>
        </ConfirmationBox>}
        {panel === "experiment" && editable && confirmation === "empty" && canEmpty && <ConfirmationBox className={styles.preGradeConfirmation} onCancel={close}>
            <h3>Empty this landfill?</h3>
            <p>This removes all stored garbage from the selected landfill and its storage areas. Normal waste service can refill it afterward.</p>
            <ActionButton className={styles.preGradeCancel} onClick={close}>Cancel, keep current waste</ActionButton>
            <ActionButton className={styles.preGradeChoice} onClick={() => apply(3)}>Yes, empty landfill and return to operational state</ActionButton>
        </ConfirmationBox>}
    </>;
}
