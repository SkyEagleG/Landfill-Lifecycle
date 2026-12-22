import React, { useEffect, useState } from "react";
import { bindValue, trigger, useValue } from "cs2/api";
import meadowArt from "../assets/conversion/meadow-park.jpg";
import solarArt from "../assets/conversion/solar-park.jpg";
import { ActionButton, ConfirmationBox, Dropdown, ProgressGauge } from "./landfill-ui-controls";
import { fee, financial, materialPercent, useInputLevel } from "./landfill-inputs";
import { useWindowDrag } from "./use-window-drag";
import { ConversionDiagram, type Choices, type TemplateId } from "./landfill-conversion-diagram";
import { MeadowPreview, NatureReservePreview, TemplateFit } from "./meadow-preview";
import styles from "./landfill-conversion.module.scss";

type Category = keyof Choices;
const categoryTabs: { key: Category; title: string }[] = [
    { key: "layout", title: "Layout" }, { key: "ground", title: "Ground cover" }, { key: "features", title: "Features" },
    { key: "access", title: "Access" }, { key: "perimeter", title: "Perimeter" },
];
type Option = { title: string; description: string };
type Template = {
    title: string; art: string; alt: string; summary: string;
    options: Record<Category, Option[]>;
};

const templates: Record<TemplateId, Template> = {
    meadow: {
        title: "Meadow Park",
        art: meadowArt,
        alt: "A loop trail and timber overlooks on a planted landfill plateau",
        summary: "A public walking loop through open meadow, with viewpoints around the edge of the capped site.",
        options: {
            layout: [
                { title: "Loop trail", description: "One continuous walk around the meadow." },
                { title: "Two short loops", description: "Two circuits connected at the entrance." },
                { title: "Edge paths", description: "Short paths around the perimeter, leaving the center open." },
            ],
            ground: [
                { title: "Wildflower meadow", description: "A mix of meadow grasses and flowering plants." },
                { title: "Low meadow", description: "Low-growing plants along the paths and viewpoints." },
                { title: "Mixed grass", description: "A largely grass-covered meadow with planting at the edges." },
            ],
            features: [
                { title: "Lookout decks", description: "Small overlooks at two points along the loop." },
                { title: "Benches", description: "Rest stops along the path." },
                { title: "No fixtures", description: "Keep the plan to paths and planting." },
            ],
            access: [
                { title: "Standard entry", description: "Use one entrance and a standard trail width." },
                { title: "Accessible trail", description: "Widen the main trail and entry approach." },
                { title: "Two public entrances", description: "Add a second route into the park from the opposite edge." },
            ],
            perimeter: [
                { title: "Open edge", description: "Keep uninterrupted views into the meadow." },
                { title: "Native hedge", description: "Add a low strip of native shrubs along the boundary." },
                { title: "Woodland fringe", description: "Use a broader planting belt to shelter the site." },
            ],
        },
    },
    solar: {
        title: "Solar Park",
        art: solarArt,
        alt: "Low solar arrays arranged in parallel rows atop a capped landfill",
        summary: "Low-profile solar arrays with service access and planted ground between the racks.",
        options: {
            layout: [
                { title: "Parallel rows", description: "One continuous field of parallel panel rows." },
                { title: "Split array", description: "Two smaller panel fields with an aisle between them." },
                { title: "Service spine", description: "Shorter rows on either side of a central access route." },
            ],
            ground: [
                { title: "Meadow aisles", description: "Meadow planting between and around the rows." },
                { title: "Low grass", description: "Low grass cover across the array." },
                { title: "Gravel aisles", description: "Gravel in service aisles and grass around the perimeter." },
            ],
            features: [
                { title: "Screened service yard", description: "Screen the equipment yard at the edge of the array." },
                { title: "Perimeter fence", description: "Set off the array with a perimeter fence." },
                { title: "No extras", description: "Keep the plan to panel layout and ground cover." },
            ],
            access: [
                { title: "Standard service access", description: "Keep the standard aisle and service entrance." },
                { title: "Wide service aisle", description: "Give maintenance vehicles more room between arrays." },
                { title: "Emergency access loop", description: "Reserve a route around the array perimeter for service and emergency access." },
            ],
            perimeter: [
                { title: "Open edge", description: "Keep the standard boundary setback." },
                { title: "Screening hedge", description: "Add a narrow planted screen around the array." },
                { title: "Deep planted setback", description: "Reserve a wider planted margin and reduce the available panel area." },
            ],
        },
    },
};
// Preserve legacy template codes and existing plans. Only Meadow is offered for V1.
const availableTemplates: TemplateId[] = ["meadow"];
const templateIds = Object.keys(templates) as TemplateId[];
const defaults: Choices = { layout: 0, ground: 0, features: 0, access: 0, perimeter: 0 };
const templateCodes = { meadow: 1, solar: 2 };
export function conversionTemplateId(code: number) {
    return templateIds.find(key => templateCodes[key] === code);
}
export function convertedLabel(id?: TemplateId) {
    return id ? `Converted · ${templates[id].title}` : "Converted";
}
export const templateName = (id: TemplateId) => templates[id].title;
const group = "landfillLifecycle";
const conversionStateBinding = bindValue<string>(group, "conversionState", "");
const conversionFeedbackBinding = bindValue<string>(group, "conversionFeedback", "");
const redesignFeedbackBinding = bindValue<string>(group, "redesignFeedback", "");
const conversionTimingBinding = bindValue<string>(group, "conversionTiming", "[480,2400,360,600,7200,720]");
const pack = ({ layout, ground, features, access, perimeter }: Choices) =>
    layout | (ground << 4) | (features << 8) | (access << 12) | (perimeter << 16);
const unpack = (value: number): Choices => ({
    layout: value & 15, ground: (value >> 4) & 15, features: (value >> 8) & 15,
    access: (value >> 12) & 15, perimeter: (value >> 16) & 15,
});
const validChoices = (value: number) => Number.isInteger(value) && value >= 0 && value <= 0x22222 &&
    Object.values(unpack(value)).every(option => option <= 2);
export type Plan = { template: TemplateId; choices: Choices };
export type MaterialAmounts = [number, number, number];
type ConversionChange = {
    kind: number; enabled: boolean; draft?: Choices; replacement?: Plan; elapsed: number;
    demolitionCost: MaterialAmounts; recovery: MaterialAmounts; replacementCost: MaterialAmounts; net: MaterialAmounts;
    demolitionReceived: MaterialAmounts; recovered: MaterialAmounts; early: MaterialAmounts; demolitionDeliveries: MaterialAmounts;
};
type Run = {
    step: number; paused: boolean; area: number; percent: number; deliveryLeft: number;
    buildLeft: number; abortLeft: number; deliveryTotal: number; buildTotal: number; materialPercent: number; deliveryBlocked: boolean;
};
type Site = {
    area: number; ready: boolean; drafts: Partial<Record<TemplateId, Choices>>;
    plan?: Plan; run?: Run; change?: ConversionChange; stock?: MaterialAmounts;
};
type EditorSession = { practice?:boolean; site: string; siteId: number; revision: number; template: TemplateId; initial: Choices; area: number; redesign?: boolean };
const emptySite: Site = { area: 0, ready: false, drafts: {} };

function amounts(raw: unknown): MaterialAmounts | undefined {
    return Array.isArray(raw) && raw.length === 3 && raw.every(value => Number.isFinite(value) && value >= 0)
        ? raw as MaterialAmounts : undefined;
}

function readChange(raw: unknown): ConversionChange | undefined {
    if (!Array.isArray(raw) || raw.length !== 14 || !raw.slice(0, 6).every(Number.isFinite)) return;
    const [kind, enabled, draft, code, choices, elapsed] = raw;
    const materialSets = raw.slice(6).map(amounts);
    if (materialSets.some(item => item === undefined)) return;
    const [demolitionCost, recovery, replacementCost, net, demolitionReceived, recovered, early, demolitionDeliveries] =
        materialSets as MaterialAmounts[];
    const id = conversionTemplateId(code);
    return {
        kind, enabled: enabled === 1, elapsed, draft: draft > 0 && validChoices(draft - 1) ? unpack(draft - 1) : undefined,
        replacement: id && validChoices(choices) ? { template: id, choices: unpack(choices) } : undefined,
        demolitionCost, recovery, replacementCost, net, demolitionReceived, recovered, early, demolitionDeliveries,
    };
}

function readSite(raw: string, key: string): Site {
    try {
        const data = JSON.parse(raw);
        if (!Array.isArray(data) || data[0] !== key || !key) return emptySite;
        const [, area, selected, planChoices, meadow, solar, writable, work, change, stock] = data;
        const safeArea = Number.isFinite(area) && area > 0 ? area : 0;
        if (writable !== 1 || ![planChoices, meadow, solar].every(validChoices))
            return { ...emptySite, area: safeArea };
        const template = selected === templateCodes.meadow ? "meadow" : selected === templateCodes.solar ? "solar" : undefined;
        return {
            area: safeArea, ready: true,
            drafts: { meadow: meadow ? unpack(meadow) : undefined, solar: solar ? unpack(solar) : undefined },
            plan: template ? { template, choices: unpack(planChoices) } : undefined,
            change: readChange(change), stock: amounts(stock),
            run: Array.isArray(work) && (work.length === 9 || work.length === 11) && work.every(Number.isFinite) ? {
                step: work[0], paused: work[1] === 1, area: work[2], percent: work[3], deliveryLeft: work[4],
                buildLeft: work[5], abortLeft: work[6], deliveryTotal: work[7], buildTotal: work[8], materialPercent: work[9] ?? 100, deliveryBlocked: work[10] === 1,
            } : undefined,
        };
    } catch {
        return emptySite;
    }
}

export function useConversionWorkflow(siteKey: string, siteId: number, revision: number) {
    const raw = useValue(conversionStateBinding);
    const feedback = useValue(conversionFeedbackBinding);
    const redesignFeedback = useValue(redesignFeedbackBinding);
    const [preview, setPreview] = useState<{ site: string; id: TemplateId } | null>(null);
    const [openEditor, setOpenEditor] = useState<EditorSession | null>(null);
    useEffect(() => {
        setPreview(null);
        setOpenEditor(null);
    }, [revision, siteKey]);
    const editor = openEditor?.revision === revision && openEditor.site === siteKey ? openEditor : null;
    const site = readSite(raw, siteKey);
    const previewId: TemplateId = preview?.site === siteKey && availableTemplates.includes(preview.id) ? preview.id : availableTemplates[0];

    return {
        site, siteKey, editor, feedback, redesignFeedback,
        previewId,
        preview: (id: TemplateId) => setPreview({ site: siteKey, id }),
        customize: (id: TemplateId) => {
            if (availableTemplates.includes(id) && site.ready && !site.run) setOpenEditor({
                site: siteKey, siteId, revision, template: id, initial: site.drafts[id] ?? defaults, area: site.area,
            });
        },
        customizeRedesign: () => {
            if (!site.plan || site.run?.step !== 4 || site.change?.kind) return;
            setOpenEditor({
                site: siteKey, siteId, revision, template: site.plan.template, initial: site.change?.draft ?? site.plan.choices,
                area: site.run.area, redesign: true,
            });
        },
        save: (choices: Choices) => {
            if (!editor) return;
            trigger(group, editor.redesign ? "saveConversionRedesign" : "saveConversionChoices",
                editor.site, templateCodes[editor.template], pack(choices));
            setOpenEditor(null);
        },
        cancel: () => setOpenEditor(null),
        reset: (id: TemplateId) => trigger(group, "saveConversionChoices", siteKey, templateCodes[id], 0),
        select: (id: TemplateId) => trigger(group, "selectConversionPlan", siteKey, templateCodes[id]),
        begin: () => trigger(group, "beginConversion", siteKey),
        soil: (treatment: number) => trigger(group, "conversionSoil", siteKey, treatment),
        pause: () => trigger(group, "pauseConversion", siteKey),
        abort: () => trigger(group, "abortConversion", siteKey),
        resetConversion: () => trigger(group, "resetConversion", siteKey),
        rebuild: () => trigger(group, "rebuildConversion", siteKey),
        enableDemolition: (enabled: boolean) => trigger(group, "enableConversionDemolition", siteKey, enabled ? 1 : 0),
        selectReplacement: (id: TemplateId) => trigger(group, "selectReplacementTemplate", siteKey, templateCodes[id]),
        demolish: () => trigger(group, "demolishConversion", siteKey),
        abortDemolition: () => trigger(group, "abortDemolition", siteKey),
    };
}

export type Workflow = ReturnType<typeof useConversionWorkflow>;
type Confirmation = { template: TemplateId; action: "select" | "reset" };

export function PlanDetails({ id, choices }: { id: TemplateId; choices: Choices }) {
    return <dl className={styles.planDetails}>
        {categoryTabs.map(({ key, title }) => <React.Fragment key={key}>
            <dt>{title}</dt><dd>{templates[id].options[key][choices[key]].title}</dd>
        </React.Fragment>)}
    </dl>;
}

export function materialQuantities(id: TemplateId, choices: Choices, area: number, percent: number) {
    const isMeadow = id === "meadow";
    const accessShare = isMeadow ? [0.08, 0.12, 0.06][choices.layout] : [0.10, 0.14, 0.18][choices.layout];
    const extraAccess = [0, 0.03, 0.06][choices.access];
    const planting = [0, 0.008, 0.016][choices.perimeter];
    const aggregateArea = area * (accessShare + extraAccess + (!isMeadow && choices.ground === 2 ? 0.18 : 0));
    const plantedArea = area - aggregateArea;
    const aggregate = aggregateArea * (isMeadow ? 0.08 : 0.12);
    const coverDepth = isMeadow ? [0.10, 0.06, 0.08][choices.ground] : [0.07, 0.05, 0.04][choices.ground];
    const topsoil = plantedArea * coverDepth + area * planting;
    const panels = isMeadow ? 0 : Math.round(area * ([0.42, 0.35, 0.31][choices.layout] - extraAccess - planting * 2) / 2);
    const quantities = [
        { label: "Topsoil", unit: "m³", quantity: Math.round(topsoil) },
        { label: "Path and access aggregate", unit: "m³", quantity: Math.round(aggregate) },
        ...(!isMeadow ? [{ label: "Solar panels", unit: "", quantity: panels }] : []),
    ];
    return quantities.map(item => ({ ...item, quantity: Math.min(2_147_483_647, Math.floor(item.quantity * percent / 100)) }));
}

export const seconds = (ticks: number) => `${Math.ceil(ticks / 60)} simulated s`;
export const useConversionTiming = () => JSON.parse(useValue(conversionTimingBinding)) as number[];

function ConversionEstimates({ id, choices, area, live = false }: {
    id: TemplateId; choices: Choices; area: number; live?: boolean;
}) {
    const [delivery, build] = useConversionTiming();
    const inputs = useInputLevel();
    const percent = materialPercent(inputs);
    if (area <= 0) return <p className={styles.subtitle}>Estimates are available once the landfill has a readable storage area.</p>;

    return <div className={styles.estimates}>
        <Dropdown label={inputs === financial ? "Estimated conversion fee" : "Estimated materials"} defaultOpen={live}>
            <dl className={styles.planDetails}>
                <dt>Site area</dt><dd>{Math.round(area).toLocaleString()} m²</dd>
                {inputs === financial && <><dt>One-time fee</dt><dd>{fee(area, id === "meadow" ? 6 : 12)}</dd></>}
                {inputs === 0 && <><dt>Required inputs</dt><dd>None</dd></>}
                {percent > 0 && materialQuantities(id, choices, area, percent).map(item => <React.Fragment key={item.label}>
                    <dt>{item.label}</dt><dd>{item.quantity.toLocaleString()} {item.unit}</dd>
                </React.Fragment>)}
            </dl>
        </Dropdown>
        <Dropdown label="Estimated conversion time" defaultOpen={live}>
            <dl className={styles.planDetails}>
                <dt>Total estimate</dt><dd>{seconds(delivery + build)}</dd>
                {delivery > 0 && <><dt>Material deliveries</dt><dd>{seconds(delivery)}</dd></>}
                <dt>Build timer</dt><dd>{seconds(build)}</dd>
            </dl>
            <p className={styles.subtitle}>Prototype timing with simulated deliveries.</p>
        </Dropdown>
    </div>;
}

function ConversionProgress({ run, plan, stock }: { run: Run; plan: Plan; stock?: MaterialAmounts }) {
    const receiving = run.step <= 2;
    const left = receiving ? run.deliveryLeft : run.buildLeft;
    const duration = receiving ? run.deliveryTotal : run.buildTotal;
    const timerName = receiving ? "Material delivery timer" : "Build timer";
    return <>
        <p role="status">{run.paused ? "Conversion paused" : run.deliveryBlocked ? "Waiting for a road connection or the landfill to be switched on" : receiving
            ? run.step === 1 ? (stock?.some(value => value > 0) ? "Waiting for additional materials" : "Waiting for the first delivery")
                : "Receiving materials" : "Conversion underway"}</p>
        <ProgressGauge label={timerName} percent={100 * (duration - left) / duration} detail={`${seconds(left)} left`} />
        {run.step === 3 && <p className={styles.subtitle}>{run.abortLeft > 0
            ? `Abort available for ${seconds(run.abortLeft)}` : "Abort window ended."}</p>}
        {run.materialPercent > 0 && <Dropdown label="Simulated material inventory" defaultOpen>
            {materialQuantities(plan.template, plan.choices, run.area, run.materialPercent).map((item, index) => {
                const received = Math.min(item.quantity, stock?.[index] ?? Math.floor(item.quantity * run.percent / 100));
                return <ProgressGauge key={item.label} label={item.label} percent={item.quantity ? received * 100 / item.quantity : 100}
                    detail={`${received.toLocaleString()} / ${item.quantity.toLocaleString()} ${item.unit}`} />;
            })}
        </Dropdown>}
    </>;
}

export type ConversionPreviewAssessment = { status: string; reason: string; blocked?: boolean };

export function ConversionGallery({ workflow, practice=false, ready = false, previewOnly = false, previewArea, previewAssessments }: {
    workflow: Workflow; practice?:boolean; ready?: boolean; previewOnly?: boolean; previewArea?: number;
    previewAssessments?: Record<TemplateId, ConversionPreviewAssessment>;
}) {
    const inputs = useInputLevel();
    const [pending, setPending] = useState<Confirmation | null>(null);
    const { site } = workflow;
    const [reserveSite, setReserveSite] = useState<string | null>(null);
    const reserve = !!workflow.siteKey && reserveSite === workflow.siteKey;
    const [galleryOpen, setGalleryOpen] = useState(previewOnly || !site.plan);
    const [planOpen, setPlanOpen] = useState<boolean | undefined>(undefined);
    const id = workflow.previewId;
    const template = templates[id];
    const draft = site.drafts[id];
    const choices = draft ?? defaults;
    const canSave = ready && site.ready && !site.run;
    const active = !!site.run && site.run.step !== 4;
    const completed = site.run?.step === 4;
    const canReplace = !previewOnly && completed && !!site.change?.enabled && !site.change.kind;
    const galleryLocked = !previewOnly && completed && !canReplace;
    const confirmation = pending?.template === id ? pending : null;
    const otherDrafts = availableTemplates.filter(key => key !== id && site.drafts[key]);
    const chosenTemplate = site.plan?.template;
    useEffect(() => {
        if (!previewOnly && chosenTemplate) setGalleryOpen(false);
    }, [chosenTemplate, previewOnly]);
    useEffect(() => {
        if (canReplace) setGalleryOpen(true);
    }, [canReplace]);
    const confirm = () => {
        if (confirmation?.action === "reset") workflow.reset(id);
        if (confirmation?.action === "select") {
            workflow.select(id);
            setGalleryOpen(false);
        }
        setPending(null);
    };

    return <>
        <Dropdown label="Conversion templates" open={!galleryLocked && galleryOpen} onOpenChange={setGalleryOpen} disabled={galleryLocked}>
            <div className={styles.gallery} aria-label="Conversion template previews">
                <div className={styles.galleryRow}>
                    {(practice?templateIds:availableTemplates).map(key => {
                        const assessment = key && previewAssessments?.[key];
                        return <div className={styles.gallerySlot} key={key}>
                            {key ? <ActionButton className={`${styles.templateCard} ${assessment?.blocked ? styles.previewBlocked : ""}`}
                                disabled={!previewOnly && !!site.run && !canReplace}
                                appearance={{ display: "block", width: "100%", padding: 0,
                                    backgroundColor: "transparent", borderColor: "transparent" }}
                                current={!reserve && id === key} label={assessment ? templates[key].title : undefined}
                                tooltip={assessment?.blocked ? "Unavailable for this draft. Click to see why." :
                                    assessment?.reason ?? `Preview ${templates[key].title} and its estimated requirements.`}
                                onClick={() => { setPending(null); setReserveSite(null); workflow.preview(key); }}>
                                <img src={templates[key].art} alt="" />
                                <span className={styles.templateTitle}>
                                    {templates[key].title}{site.drafts[key] && <span className={styles.customized} aria-label="Customized">✎</span>}
                                </span>
                                {assessment && <span className={styles.subtitle}>{assessment.status}</span>}
                                {!practice&&<span className={styles.subtitle}><TemplateFit site={workflow.siteKey} choices={choices}/></span>}
                            </ActionButton> : <span className={styles.placeholderArt} aria-hidden="true" />}
                        </div>;
                    })}
                    {!practice&&<div className={styles.gallerySlot}>
                        <ActionButton className={styles.templateCard} current={reserve}
                            disabled={!workflow.siteKey || (!previewOnly && !!site.run && !canReplace)}
                            tooltip="Preview a woodland reserve with clearings and a lookout."
                            onClick={()=>{setPending(null); setReserveSite(workflow.siteKey);}}>
                            <svg width="62" height="62" viewBox="0 0 62 62" aria-hidden="true">
                                <rect width="62" height="62" rx="5" fill="#213e36" />
                                <path d="M3 49L17 14L31 49ZM30 49L45 10L59 49Z" fill="#69a779"/>
                                <path d="M13 51L30 4L47 51Z" fill="#b6d397"/>
                                <path d="M22 62Q48 54 29 46" fill="none" stroke="#e8c693" strokeWidth="4"/>
                            </svg>
                            <span className={styles.templateTitle}>Nature Reserve</span>
                            <span className={styles.subtitle}><TemplateFit site={workflow.siteKey} choices={defaults} forest /></span>
                        </ActionButton>
                    </div>}
                </div>
            </div>
            <div style={{ display: reserve ? "block" : "none" }}>
                {reserveSite !== null && <NatureReservePreview key={workflow.siteKey} site={workflow.siteKey} />}
            </div>
            <article className={styles.preview} style={{display:reserve?"none":"block"}}>
                {!reserve && id === "meadow" && workflow.siteKey ?
                    <figure className={styles.reference}><MeadowPreview site={workflow.siteKey} choices={choices} /></figure> :
                    draft ? <ConversionDiagram id={id} choices={draft} /> :
                    <img className={styles.previewArt} src={template.art} alt={template.alt} />}
                <h3>{template.title}</h3>
                <p>{id === "meadow" && workflow.siteKey ? template.options.layout[choices.layout].description : template.summary}</p>
                {previewAssessments && <div className={styles.previewAssessment} role="status">
                    <strong>{previewAssessments[id].status}</strong>
                    <p>{previewAssessments[id].reason}</p>
                </div>}
                <Dropdown label="Options"><PlanDetails id={id} choices={choices} /></Dropdown>
                <ConversionEstimates id={id} choices={choices} area={previewArea ?? site.area} />
                {previewOnly ? <p className={styles.subtitle}>Templates can be selected and customized in Post-closure.</p>
                    : <div className={styles.actions}>
                    <ActionButton className={styles.buildAction} disabled={!canSave}
                        tooltip="Set this as the landfill's conversion plan. The build starts from a separate button."
                        onClick={() => setPending({ template: id, action: "select" })}>Select template</ActionButton>
                    <ActionButton disabled={!canSave} tooltip="Edit the template’s layout, ground cover, and features in a separate window." onClick={() => {
                        setPending(null);
                        workflow.customize(id);
                    }}>
                        Customize template
                        <span className={styles.subtitle}>Open customization window</span>
                    </ActionButton>
                    <ActionButton tooltip="Restore this template's defaults after confirmation."
                        disabled={!canSave || !draft} onClick={() => setPending({ template: id, action: "reset" })}>Reset customization</ActionButton>
                    {canReplace && <ActionButton tooltip="Use this template after demolition. The current conversion stays in place until you confirm."
                        disabled={id === chosenTemplate} onClick={() => workflow.selectReplacement(id)}>
                        Select replacement template
                    </ActionButton>}
                </div>}
                {canReplace && site.change?.replacement && <p role="status">Replacement · {templateName(site.change.replacement.template)}</p>}
                {confirmation && !site.run && <ConfirmationBox className={styles.confirmation} onCancel={() => setPending(null)}>
                    {confirmation.action === "reset" ? <p>Restore the default settings for {template.title}?</p> : <>
                        <p>Confirm {template.title}{draft ? " with your custom settings" : ""} as the conversion plan for this landfill.</p>
                        {!practice && otherDrafts.length > 0 && <p>This clears the draft for {otherDrafts.map(key => templates[key].title).join(", ")} at this landfill.</p>}
                        <p>{practice?"Practice only. This example is never saved to your city.":"Confirm the plan here, then save the city to keep it after reload."}</p>
                    </>}
                    <div className={styles.actions}>
                        <ActionButton disabled={!canSave} tooltip="Save this choice for the selected landfill." onClick={confirm}>
                            {confirmation.action === "reset" ? "Confirm reset" : "Confirm template"}
                        </ActionButton>
                        <ActionButton tooltip="Dismiss the confirmation." onClick={() => setPending(null)}>Cancel</ActionButton>
                    </div>
                </ConfirmationBox>}
            </article>
        </Dropdown>
        {!previewOnly && site.plan && <Dropdown key={completed ? "completed-plan" : "pending-plan"}
            label="Selected conversion plan" open={completed ? undefined : planOpen ?? true} onOpenChange={setPlanOpen}>
            <strong>{completed ? convertedLabel(site.plan.template) : templates[site.plan.template].title}</strong>
            <Dropdown label="Options"><PlanDetails id={site.plan.template} choices={site.plan.choices} /></Dropdown>
            {!site.run && <ConversionEstimates id={site.plan.template} choices={site.plan.choices} area={site.area} live />}
            {site.run && active && <ConversionProgress run={site.run} plan={site.plan} stock={site.stock} />}
        </Dropdown>}
        {!reserve && !previewOnly && site.plan && !completed && <div className={styles.actions}>
                <ActionButton className={styles.buildAction} disabled={!canSave || site.area <= 0}
                tooltip={practice?"Run a sample conversion without city charges.":inputs === financial ? "Charge the estimated one-time fee and start conversion."
                    : "Start conversion. The build countdown starts as soon as any required materials are ready."}
                onClick={() => { setPlanOpen(true); workflow.begin(); }}>Begin conversion</ActionButton>
                <ActionButton tooltip="Hold the conversion, deliveries, and abort window." disabled={!ready || !active} onClick={workflow.pause}>
                    {site.run?.paused ? "Resume conversion" : "Pause conversion"}
                </ActionButton>
                <ActionButton tooltip="Cancel the active conversion before its abort window expires."
                    disabled={!ready || !active || !site.run?.abortLeft} onClick={workflow.abort}>Abort conversion</ActionButton>
        </div>}
        {!reserve && !previewOnly && site.plan && !site.run && <Dropdown label="Soil shaping">
            <p>Shape the finished cap by adding soil. Review the calculated volume before placing it.</p>
            <div className={styles.actions}>
                <ActionButton disabled={!canSave} onClick={() => workflow.soil(1)}>Calculate smoothing</ActionButton>
                <ActionButton disabled={!canSave} onClick={() => workflow.soil(2)}>Calculate gap fill</ActionButton>
                <ActionButton disabled={!canSave} onClick={() => workflow.soil(3)}>Calculate level pad</ActionButton>
                <ActionButton disabled={!canSave || !workflow.feedback.startsWith("Soil plan calculated.")}
                    onClick={() => workflow.soil(0)}>Confirm soil placement</ActionButton>
            </div>
        </Dropdown>}
        {!previewOnly && !site.run && workflow.feedback && <p role="status">{workflow.feedback}</p>}
    </>;
}

// Placemaker-style locks are session preferences, never written to the city.
export function nextMeadowVariation(current: Choices, locked: Partial<Record<Category, boolean>>) {
    const next = { ...current };
    for (const { key } of categoryTabs) {
        if (locked[key]) continue;
        next[key] = (next[key] + 1) % templates.meadow.options[key].length;
        if (next[key]) break;
    }
    return next;
}

export function ConversionEditor({ session, save, cancel }: {
    session: EditorSession;
    save: (choices: Choices) => void;
    cancel: () => void;
}) {
    const [minimized, setMinimized] = useState(false);
    const [category, setCategory] = useState<Category>("layout");
    const [choices, setChoices] = useState(session.initial);
    const template = templates[session.template];
    const [locks, setLocks] = useState<Partial<Record<Category, boolean>>>({});
    const width = Math.min(660, window.innerWidth - 24);
    const editorWindow = useWindowDrag({ x: Math.max(12, Math.min(666, window.innerWidth - width - 12)), y: 112 });
    const minimizeLabel = minimized ? "Restore customization window" : "Minimize customization window";
    return <section ref={editorWindow.ref} className={styles.editor} role="dialog" aria-label="Customize conversion template"
        style={{ left: `${editorWindow.position.x}px`, top: `${editorWindow.position.y}px` }}>
        <div className={styles.editorHeader} onMouseDown={editorWindow.startDrag} onDoubleClick={editorWindow.resetPosition}>
            <div>
                <strong>Customize {template.title}</strong>
                <span className={styles.subtitle}>{session.practice?"Practice only":"Landfill "+session.siteId}</span>
            </div>
            <ActionButton label={minimizeLabel} title={minimizeLabel}
                onMouseDown={event => event.stopPropagation()} onClick={() => setMinimized(value => !value)}>
                {minimized ? "+" : "−"}
            </ActionButton>
        </div>
        {!minimized && <>
            <nav className={styles.editorTabs} aria-label="Customization sections">
                {categoryTabs.map(({ key, title }) =>
                    <ActionButton key={key} tab current={category === key} className={category === key ? styles.activeTab : undefined}
                        tooltip={key === "layout" ? "Set the layout of the conversion." :
                            key === "ground" ? "Choose the site’s ground cover." :
                            key === "access" ? "Choose how people or vehicles enter and move through the site." :
                            key === "perimeter" ? "Choose the planting and setback at the site boundary." : "Choose additions for this template."}
                        onClick={() => setCategory(key)}>{title}{locks[key] ? " •" : ""}</ActionButton>)}
            </nav>
            <div className={styles.editorBody} data-landfill-scroll="">
                <div className={styles.options}>
                    {session.template === "meadow" && <div className={styles.actions}>
                        <ActionButton current={!!locks[category]} tooltip="Keep this section when trying a variation."
                            onClick={() => setLocks(prev => ({ ...prev, [category]: !prev[category] }))}>
                            {locks[category] ? "Unlock" : "Lock"}
                        </ActionButton>
                        <ActionButton tooltip="Restore the default for this section."
                            onClick={() => setChoices(prev => ({ ...prev, [category]: defaults[category] }))}>Reset section</ActionButton>
                        <ActionButton disabled={categoryTabs.every(t => locks[t.key])}
                            tooltip="Cycle through unlocked options. Save only when you like the result."
                            onClick={() => setChoices(prev => nextMeadowVariation(prev, locks))}>Next variation</ActionButton>
                    </div>}
                    {template.options[category].map((option, index) => <button type="button" key={option.title}
                        aria-pressed={choices[category] === index}
                        onClick={() => setChoices(current => ({ ...current, [category]: index }))}>
                        <strong>{option.title}</strong><span>{option.description}</span>
                    </button>)}
                </div>
                <figure className={styles.reference}>
                    {!session.practice && session.template === "meadow" ? <MeadowPreview site={session.site} choices={choices} /> : <>
                    <ConversionDiagram id={session.template} choices={choices} />
                    <figcaption>Layout preview · updates as you edit</figcaption></>}
                    <PlanDetails id={session.template} choices={choices} />
                    {!session.redesign && <ConversionEstimates id={session.template} choices={choices} area={session.area} />}
                </figure>
            </div>
            <footer className={styles.editorFooter}>
                <ActionButton tooltip="Save these options and update the layout preview." onClick={() => save(choices)}>Save</ActionButton>
                <ActionButton tooltip="Close the editor and discard these edits." onClick={cancel}>Cancel</ActionButton>
            </footer>
        </>}
    </section>;
}


