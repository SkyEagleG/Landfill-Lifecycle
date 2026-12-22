import React, { useState } from "react";
import { ActionButton, ConfirmationBox, Dropdown, ProgressGauge } from "./landfill-ui-controls";
import { PlanDetails, seconds, templateName, useConversionTiming, type MaterialAmounts, type Workflow } from "./landfill-conversion";
import { fee, financial, useInputLevel } from "./landfill-inputs";
import { ConversionDiagram } from "./landfill-conversion-diagram";
import styles from "./landfill-conversion.module.scss";

const materialNames = ["Topsoil", "Aggregate", "Solar panels"];
const materialUnits = ["m³", "m³", ""];
const zero: MaterialAmounts = [0, 0, 0];

function MaterialLines({ label, quantities, received }: { label: string; quantities: MaterialAmounts; received?: MaterialAmounts }) {
    const count = (value: number, index: number) => `${value.toLocaleString()}${materialUnits[index] ? " " + materialUnits[index] : ""}`;
    return <section className={styles.materialGroup}>
        <strong>{label}</strong>
        {quantities.every(value => value === 0) ? <p>None</p> : received ? quantities.map((value, index) =>
            value > 0 && <ProgressGauge key={materialNames[index]} label={materialNames[index]}
                percent={100 * received[index] / value} detail={`${count(received[index], index)} / ${count(value, index)}`} />
        ) : <dl className={styles.planDetails}>{quantities.map((value, index) => value > 0 && <React.Fragment key={materialNames[index]}>
            <dt>{materialNames[index]}</dt><dd>{count(value, index)}</dd>
        </React.Fragment>)}</dl>}
    </section>;
}

function Timer({ label, total, done }: { label: string; total: number; done: number }) {
    return <ProgressGauge label={label} percent={100 * done / total} detail={`${seconds(Math.max(0, total - done))} left`} />;
}

export function ConversionRedesign({ workflow }: { workflow: Workflow }) {
    const { plan, change } = workflow.site;
    const [confirm, setConfirm] = useState(false);
    const [, , removal, rebuild] = useConversionTiming();
    if (!plan) return <p>No completed conversion is selected.</p>;
    const editorOpen = workflow.editor !== null;
    const active = change?.kind === 1;
    const blocked = change?.kind === 2;
    const removed = active && change.elapsed >= removal;
    return <>
        <h3>{templateName(plan.template)}</h3>
        <Dropdown label="Existing options" defaultOpen>
            {removed ? <p>Existing configuration removed. Rebuilding the selected options.</p> :
                <PlanDetails id={plan.template} choices={plan.choices} />}
        </Dropdown>
        <Dropdown label="Redesign" defaultOpen>
            <div className={styles.actions}><ActionButton tooltip="Save a new layout for the current template before confirming a redesign."
                disabled={editorOpen || active || blocked} onClick={workflow.customizeRedesign}>
                Customize template <span className={styles.subtitle}>Open customization window</span>
            </ActionButton></div>
            {change?.draft && <>
                <strong>New options</strong>
                <PlanDetails id={plan.template} choices={change.draft} />
                <ConversionDiagram id={plan.template} choices={change.draft} />
            </>}
            <Dropdown key={active ? "live-redesign" : "estimated-redesign"}
                label={active ? "Live redesign timers" : "Estimated time"} defaultOpen={active}>
                {active ? <>
                    <Timer label="Remove existing options" total={removal} done={Math.min(change.elapsed, removal)} />
                    <Timer label="Rebuild selected options" total={rebuild} done={Math.max(0, change.elapsed - removal)} />
                </> : <dl className={styles.planDetails}>
                    <dt>Remove existing options</dt><dd>{seconds(removal)}</dd>
                    <dt>Rebuild selected options</dt><dd>{seconds(rebuild)}</dd>
                    <dt>Total</dt><dd>{seconds(removal + rebuild)}</dd>
                </dl>}
            </Dropdown>
            <div className={styles.actions}>
                <ActionButton className={styles.buildAction} disabled={!change?.draft || active || blocked}
                    tooltip="Review the permanent change and then start the removal and rebuild timers."
                    onClick={() => setConfirm(true)}>Rebuild conversion</ActionButton>
            </div>
            {blocked && <p>Demolition is underway in Post-closure.</p>}
            {confirm && !editorOpen && !active && !blocked &&
                <ConfirmationBox className={styles.confirmation} onCancel={() => setConfirm(false)}>
                <p>This permanently replaces the existing options for {templateName(plan.template)}.</p>
                <div className={styles.actions}>
                    <ActionButton tooltip="Replace the existing options with this redesign." onClick={() => { workflow.rebuild(); setConfirm(false); }}>Confirm redesign</ActionButton>
                    <ActionButton tooltip="Dismiss the confirmation." onClick={() => setConfirm(false)}>Cancel</ActionButton>
                </div>
            </ConfirmationBox>}
        </Dropdown>
        {!active && workflow.redesignFeedback && <p role="status">{workflow.redesignFeedback}</p>}
    </>;
}

export function ConversionDemolition({ workflow, practice=false }: { workflow: Workflow; practice?:boolean }) {
    const { change, stock } = workflow.site;
    const inputs = useInputLevel();
    const [confirm, setConfirm] = useState(false);
    const [delivery, rebuild, , , approval, demolition] = useConversionTiming();
    if (!change || (!practice && workflow.site.plan?.template === "meadow" && !change.enabled && !change.kind && !change.replacement)) return null;
    const active = change.kind === 2;
    const blocked = change.kind === 1;
    const enabled = change.enabled && !blocked;
    const selected = change.replacement;
    const approved = active && change.elapsed >= approval;
    return <Dropdown label="Commence conversion demolition" defaultOpen={active} disabled={workflow.editor !== null}>
        <div className={styles.actions}>
            <ActionButton label="Enable conversion demolition" disabled={active || blocked}
                tooltip="Unlock replacement template selection and estimate the rezoning, demolition, and material costs."
                current={enabled} onClick={() => { workflow.enableDemolition(!enabled); setConfirm(false); }}>
                Enable conversion demolition · {enabled ? "On" : "Off"}
            </ActionButton>
        </div>
        {blocked && <p>A redesign is underway.</p>}
        {enabled && <p>{selected ? `Replacement · ${templateName(selected.template)}` : "Choose a different template in Conversion templates above."}</p>}
        {!active && selected && inputs === financial &&
            <p>Demolition and replacement fee · {fee(workflow.site.run?.area ?? 0, selected.template === "meadow" ? 9 : 15)}</p>}
        <Dropdown key={active ? "live-materials" : "estimated-materials"}
            label={active ? "Live demolition materials" : "Estimated materials"} disabled={!enabled} defaultOpen={active}>
            <MaterialLines label="Required initial demolition materials" quantities={change.demolitionCost} />
            {active && <MaterialLines label="Initial materials delivered" quantities={change.demolitionDeliveries} received={change.demolitionReceived} />}
            <MaterialLines label="Recovered materials from the existing conversion" quantities={change.recovery}
                received={active ? change.recovered : undefined} />
            {selected && <>
                <MaterialLines label={`${templateName(selected.template)} material requirements`} quantities={change.replacementCost} />
                <MaterialLines label="Net new materials after demolition and recovery" quantities={change.net}
                    received={active ? [
                        change.demolitionReceived[0] + change.early[0],
                        change.demolitionReceived[1] + change.early[1],
                        change.demolitionReceived[2] + change.early[2],
                    ] : undefined} />
            </>}
            {active && <>
                <MaterialLines label="Delivered early for the replacement" quantities={change.early} />
                <MaterialLines label="Current landfill stock" quantities={stock ?? zero} />
            </>}
        </Dropdown>
        <Dropdown key={active ? "live-demolition" : "estimated-demolition"}
            label={active ? "Live demolition timers" : "Estimated time requirements"} disabled={!enabled} defaultOpen={active}>
            <p>A change of template requires city council rezoning approval. Approval may take time.</p>
            {active ? <>
                <p role="status">{approved ? "Demolishing the existing conversion" : "Obtaining rezoning approval"}</p>
                <Timer label="Obtain rezoning approval" total={approval} done={Math.min(change.elapsed, approval)} />
                <Timer label="Demolish existing conversion" total={demolition} done={Math.max(0, change.elapsed - approval)} />
                <p>Replacement deliveries and rebuilding start automatically after demolition with the available stock. Allow up to {seconds(delivery + rebuild)}.</p>
            </> : <dl className={styles.planDetails}>
                <dt>Obtain rezoning approval</dt><dd>{seconds(approval)}</dd>
                <dt>Demolish existing conversion</dt><dd>{seconds(demolition)}</dd>
                <dt>Replacement deliveries and rebuild</dt><dd>Up to {seconds(delivery + rebuild)}</dd>
            </dl>}
        </Dropdown>
        <div className={styles.actions}>
            {active && !approved && <ActionButton tooltip="Cancel the rezoning request and keep the existing conversion."
                onClick={workflow.abortDemolition}>Abort demolition</ActionButton>}
            <ActionButton className={styles.buildAction} disabled={!enabled || active || !selected}
                tooltip="Review the irreversible demolition warning after selecting a different template."
                onClick={() => setConfirm(true)}>Confirm conversion demolition</ActionButton>
        </div>
        {confirm && enabled && selected && !active && !workflow.editor &&
            <ConfirmationBox className={styles.confirmation} onCancel={() => setConfirm(false)}>
            {practice?<p>Simulate removal and replacement in this practice tab only.</p>:<p>Demolition is irreversible. Some original materials will be lost, and the selected replacement will start after demolition.</p>}
            {!practice && inputs === financial && <p>The city will pay {fee(workflow.site.run?.area ?? 0, selected.template === "meadow" ? 9 : 15)} when you confirm.</p>}
            <div className={styles.actions}>
                <ActionButton tooltip="Commit the change and start the council approval timer."
                    onClick={() => { workflow.demolish(); setConfirm(false); }}>{practice?"Start practice demolition":"Start irreversible demolition"}</ActionButton>
                <ActionButton tooltip="Dismiss the confirmation." onClick={() => setConfirm(false)}>Cancel</ActionButton>
            </div>
        </ConfirmationBox>}
        {!active && !blocked && workflow.feedback && <p role="status">{workflow.feedback}</p>}
    </Dropdown>;
}
