import React, { useCallback, useEffect, useMemo, useState } from "react";
import { createPortal } from "react-dom";
import { bindValue, trigger, useValue } from "cs2/api";
import { ActionButton, ConfirmationBox, Dropdown, PlatSurveyProgress, ProgressGauge } from "./landfill-ui-controls";
import type { Workflow } from "./landfill-conversion";
import { LandfillGradingDraft, lateOutwardSections, LateBankVisual, SavedGradingSchematic } from "./landfill-grading-draft";
import type { CornerFinish } from "./landfill-exterior-corner";
import { shoulderJoins } from "./landfill-exterior-corner";
import { decodeChoices, encodeChoices, getEdges, gradeLabel, readAdditionalSubsections, readGradeTerrain, sectionLabel } from "./landfill-grading-draft-model";
import type { GradeProfile, GradingProfiles, SurveyPoint } from "./landfill-grading-draft-model";
import { readPlatSurvey } from "./landfill-plat-survey";
import styles from "./landfill-lifecycle.module.scss";

const group = "landfillLifecycle";
const dataBinding = bindValue<string>(group, "preparationData", "");
const confirmedRecommendationBinding = bindValue<boolean>(group, "confirmedRecommendation", false);
const recommendationReviewBinding = bindValue<string>(group, "recommendationReview", "");
let nextRecommendationReview = 0;
export const gradingDraftBinding = bindValue<string>(group, "gradingDraft", "");
const cornerFinishBinding = bindValue<string>(group, "gradingCornerFinish", "");
const playerOutwardTopsoilBinding = bindValue<string>(group, "playerOutwardTopsoil", "");
export const playerOutwardWorkingBinding = bindValue<boolean>(group, "playerOutwardWorking", false);
const workTimersBinding = bindValue<string>(group, "preparationWorkTimers", "");
const boundaryBinding = bindValue<string>(group,"boundaryPrompt","");
const regradePanelBinding = bindValue<string>(group, "regradePanel", "");
const regradeFeedbackBinding = bindValue<string>(group, "regradeFeedback", "");
const councilBlockerBinding = bindValue<string>(group, "councilBlocker", "");
const developmentGradeResetBlockerBinding = bindValue<string>(group, "developmentGradeResetBlocker", "");
const developmentGradeResetProgressBinding = bindValue<number>(group, "developmentGradeResetProgress", 0);
const gradingProfilesBinding = bindValue<string>(group, "gradingProfiles", "");
const gradingTerrainBinding = bindValue<string>(group, "gradingTerrain", "");
const livePlatSurveyBinding = bindValue<string>(group, "livePlatSurvey", "");
const physicalGradingPreviewBinding = bindValue<boolean>(group, "physicalGradingPreview", false);
const editorEarthworkBinding = bindValue<boolean>(group, "editorEarthwork", false);
const feedbackBinding = bindValue<string>(group, "preparationFeedback", "");
const platFeaturesBinding = bindValue<string>(group, "platFeatures", "");
const platProgressBinding = bindValue<number>(group, "platSurveyProgress", 0);
const farmReviewBinding = bindValue<string>(group, "farmReview", "");
const platFeedbackBinding = bindValue<string>(group, "platSurveyFeedback", "");
const draftSaveStatusBinding = bindValue<string>(group, "draftSaveStatus", "");
let nextDraftSave = 0;
export const preparationAllowsCoverBinding = bindValue<boolean>(group, "preparationAllowsCover", true);
export const gradingPlanApprovedBinding = bindValue<boolean>(group, "gradingPlanApproved", false);
const names = ["Keep existing grade", "Inward blend", "Inner-rim blend"];
const layers = [
    { name: "Compacted clay", depth: 0.20 },
    { name: "Geomembrane", depth: 1, sheet: true },
    { name: "Drainage aggregate", depth: 0.15 },
    { name: "Protective soil", depth: 0.25 },
];
type Project = {
    phase: number; design: number; proposed: number; token: number; queued: boolean;
    area: number; waste: number; capacity: number;
    moved: number; remaining: number; rework: number; cost: number; reworkCost: number; continuingCost: number;
    acceptedRework: number; coverArea: number; stockArea: number; orderArea: number;
    outline: SurveyPoint[]; cells: SurveyPoint[];
    interiorAvailable?: boolean; rimAvailable?: boolean;
};

function readProject(raw: string): Project | undefined {
    try {
        const project = JSON.parse(raw) as Project;
        if (project.outline.length >= 3 && project.cells.length === 3) return project;
    } catch { return; }
}

function StageMap({ project, design }: { project: Project; design: number }) {
    const mapped = design > 0 ? [...project.outline, project.cells[0], project.cells[design]] : project.outline;
    const xs = mapped.map(p => p[0]);
    const zs = mapped.map(p => p[1]);
    const minX = Math.min(...xs), maxX = Math.max(...xs);
    const minZ = Math.min(...zs), maxZ = Math.max(...zs);
    const span = Math.max(maxX - minX, maxZ - minZ);
    const pad = Math.max(18, span * .065);
    const radius = span * .014;
    return <svg className={styles.preparationMap}
        viewBox={`0 0 ${maxX - minX + pad * 2} ${maxZ - minZ + pad * 2}`} preserveAspectRatio="xMidYMid meet"
        role="img" aria-label={design ? "Recorded landfill outline with a cut marker and a receiving marker" : "Recorded landfill outline"}>
        <g transform={`translate(${pad - minX} ${maxZ + pad})`}>
            <polygon points={project.outline.map(([x, z]) => `${x},${-z}`).join(" ")} className={styles.preparationOutline} />
            {design > 0 && <>
                <line x1={project.cells[0][0]} y1={-project.cells[0][1]} x2={project.cells[design][0]}
                    y2={-project.cells[design][1]} className={styles.preparationTransfer} />
                <circle cx={project.cells[0][0]} cy={-project.cells[0][1]} r={radius} className={styles.preparationCut} />
                <circle cx={project.cells[design][0]} cy={-project.cells[design][1]} r={radius} className={styles.preparationFill} />
            </>}
        </g>
    </svg>;
}

function format(value: number, decimals: number): string {
    const [whole, fraction] = value.toFixed(decimals).split(".");
    const grouped = whole.replace(/\B(?=(\d{3})+(?!\d))/g, ",");
    return fraction === undefined ? grouped : `${grouped}.${fraction}`;
}
const volume = (n: number) => format(n, 3);
const amount = (n: number) => format(n, 2);

function PreparationReading({ label, children }: { label: string; children: React.ReactNode }) {
    return <div className={styles.preparationReading}>
        <dt>{label}</dt><dd>{children}</dd>
    </div>;
}

export type PreparedCover = { revision: number; design: number; creditedArea: number; orderArea: number; reworkEstimate: number;
    inwardRatio?: number; mounds?: number; gradingTopsoil?: { total: number; locations: [number, number][] } };

export function PreparationCappingSummary({ quote, topsoilDepth, materialFraction }: {
    quote: PreparedCover; topsoilDepth: number; materialFraction: number;
}) {
    const grade = quote.inwardRatio && quote.mounds
        ? `1:${quote.inwardRatio} inward grade · ${quote.mounds} mound${quote.mounds === 1 ? "" : "s"}`
        : names[quote.design];
    const coverSoil = quote.orderArea * topsoilDepth * materialFraction;
    return <dl className={styles.preparationReadings}>
        <PreparationReading label="Recorded preparation">{quote.gradingTopsoil ? `Revision ${quote.revision}` : `${grade} | rev. ${quote.revision}`}</PreparationReading>
        <PreparationReading label="Capping topsoil credited">{volume(quote.creditedArea * topsoilDepth * materialFraction)} m³</PreparationReading>
        <PreparationReading label="Capping topsoil to order">{volume(coverSoil)} m³</PreparationReading>
        {!!quote.gradingTopsoil && <>
            <PreparationReading label="Imported grading topsoil">{volume(quote.gradingTopsoil.total)} m³</PreparationReading>
            <PreparationReading label="Project topsoil estimate">{volume(coverSoil + quote.gradingTopsoil.total)} m³</PreparationReading>
            {quote.gradingTopsoil.locations.map(([location, amount]) =>
                <PreparationReading key={location} label={`${location > 0 ? "Edge" : "Corner"} ${Math.abs(location)} topsoil`}>
                    {volume(amount)} m³
                </PreparationReading>)}
        </>}
        <PreparationReading label="Accepted rework estimate">{amount(quote.reworkEstimate)}</PreparationReading>
    </dl>;
}

export function LandfillPreparation({ siteKey, host, conversion, confirmed, collapsePlan }: {
    collapsePlan: number;
    confirmed: boolean;
    siteKey: string; host: HTMLElement | null; conversion?: Workflow;
}) {
    const raw = useValue(dataBinding);
    const project = useMemo(() => readProject(raw), [raw]);
    const [draftOpen, setDraftOpen] = useState(false);
    const [collapsedAt, setCollapsedAt] = useState(collapsePlan);
    const [planOpen, setPlanOpen] = useState<boolean>();
    const planPhase = project?.queued ? "queued" : !project || project.phase === 0 ? "surveyed" : "active";
    useEffect(() => { setPlanOpen(undefined); setCollapsedAt(collapsePlan); }, [siteKey, planPhase]);
    const closeDraft = useCallback(() => setDraftOpen(false), []);
    const [defaultMode, setDefaultMode] = useState<"survey" | "review" | "calculate">();
    const [reviewId, setReviewId] = useState(0);
    const confirmedRecommendation = useValue(confirmedRecommendationBinding);
    const [extendedSearch, setExtendedSearch] = useState(false);
    const [offerLonger, setOfferLonger] = useState(false);
    useEffect(() => { setExtendedSearch(false); setOfferLonger(false); }, [siteKey]);
    const [reviewAck, reviewResult] = useValue(recommendationReviewBinding).split(",");
    const [defaultFeedback, setDefaultFeedback] = useState("");

    const [defaultStatus, setDefaultStatus] = useState<{
        ruledOut: number; error: string; retry: (() => void) | undefined; saving: boolean; lastRejected: string;
    }>({ ruledOut: 0, error: "", retry: undefined, saving: false, lastRejected: "" });
    const [stopRequested, setStopRequested] = useState(false);
    const closeDefault = useCallback(() => {
        setStopRequested(false);
        setDefaultMode(undefined);
        trigger(group, "setRecommendationSearchActive", siteKey, false);
    }, [siteKey]);
    useEffect(() => {
        if (stopRequested && !defaultStatus.saving) closeDefault();
    }, [stopRequested, defaultStatus.saving, closeDefault]);
    useEffect(() => {
        if (defaultMode !== "calculate" || !defaultStatus.error || defaultStatus.saving) return;
        setDefaultFeedback(defaultStatus.error + " Search stopped. You can retry or choose a plan manually.");
        closeDefault();
    }, [defaultMode, defaultStatus.error, defaultStatus.saving, closeDefault]);
    useEffect(() => () => trigger(group, "setRecommendationSearchActive", siteKey, false), [siteKey]);
    useEffect(() => { if (!host) closeDraft(); }, [host, closeDraft]);
    const feedback = useValue(feedbackBinding);
    const savedDraft = useValue(gradingDraftBinding);
    const rawFinish = useValue(cornerFinishBinding);
    const savedFinish = useMemo<CornerFinish[]>(() => {
        if (!rawFinish) return [];
        try {
            const values = JSON.parse(rawFinish);
            return Array.isArray(values) ? values : [];
        } catch { return []; }
    }, [rawFinish]);
    const {profiles,platSurvey,liveSurvey,draftSurvey,editorSurvey,editorMap}=useGradingSurvey(project);
    const progress = useValue(platProgressBinding);
    const farmOffer = useValue(farmReviewBinding);
    const [farmConfirm, setFarmConfirm] = useState("");
    useEffect(() => setFarmConfirm(""), [siteKey, farmOffer, progress]);
    const physicalPreview = useValue(physicalGradingPreviewBinding);
    const editorEarthwork = useValue(editorEarthworkBinding);
    const gradingPlanApproved = useValue(gradingPlanApprovedBinding);
    const playerOutwardTopsoil = useValue(playerOutwardTopsoilBinding);
    const playerOutwardWorking = useValue(playerOutwardWorkingBinding);
    const regradeState = useValue(regradePanelBinding);
    const regrading = /^\[[1-4],/.test(regradeState);
    const surveyFeedback = useValue(platFeedbackBinding);
    const conductSurvey = () => {
        setDefaultFeedback("");
        trigger(group, "conductPlatSurvey", siteKey);
    };
    const draftSaveStatus = useValue(draftSaveStatusBinding);
    const editable = project && (project.phase === 0 || project.phase === 2) && !project.queued;
    const hasQuote = project && project.token > 0;
    const design = hasQuote ? project.proposed : project?.design ?? 0;
    useEffect(() => {
        if (defaultMode !== "survey" || progress > 0) return;
        const settle = window.setTimeout(() => {
            if (!editorSurvey || !editorMap || !savedDraft.split(":")[0] || liveSurvey || surveyFeedback.startsWith("Plat survey stopped.")) {
                setDefaultFeedback(surveyFeedback.startsWith("Plat survey stopped.") ? surveyFeedback :
                    "The current landfill boundary could not be surveyed. Review the survey result before using a default.");
                closeDefault();
            } else setDefaultMode("calculate");
        }, 450);
        return () => window.clearTimeout(settle);
    }, [defaultMode, progress, editorSurvey, editorMap, savedDraft, liveSurvey, surveyFeedback, closeDefault]);

    useEffect(() => {
        if (defaultMode !== "review" || !reviewId || +reviewAck !== reviewId || progress > 0) return;
        if (reviewResult === "unchanged") {
            setMapRevision(n => n + 1);
            setDefaultFeedback("Site unchanged. Recommended plan selected.");
            closeDefault();
        } else if (reviewResult === "changed") {
            if (liveSurvey || !editorSurvey || !editorMap) {
                setDefaultFeedback("The landfill boundary changed. Review the new plat survey before choosing a grading plan.");
                closeDefault();
            } else {
                setDefaultFeedback("The site or grading rules changed. Checking a new recommendation.");
                setDefaultMode("calculate");
            }
        } else if (reviewResult === "failed") {
            setDefaultFeedback(surveyFeedback || "The current constraints could not be checked. Retry the survey to review the confirmed plan.");
            closeDefault();
        }
    }, [defaultMode, reviewId, reviewAck, reviewResult, progress, savedDraft, liveSurvey, editorSurvey, editorMap, surveyFeedback, closeDefault]);

    const canSearch = !confirmed && progress === 0 && !playerOutwardWorking && !regrading && !defaultMode && (!project || project.phase === 0);
    const largeSite = (project?.area ?? 0) >= 100000 || (project?.outline.length ?? 0) >= 12 || (editorMap?.features.length ?? 0) >= 900;
    const longSearch = largeSite && extendedSearch;
    const startRecommendation = (forceLong = false) => {
        setOfferLonger(false);
        setSkipFeedback("");
        closeDraft();
        setDefaultFeedback("");
        setDefaultStatus({ ruledOut: 0, error: "", retry: undefined, saving: false, lastRejected: "" });
        trigger(group, "setRecommendationSearchActive", siteKey, true);
        if (confirmedRecommendation && !longSearch && !forceLong) {
            const id = ++nextRecommendationReview;
            setReviewId(id);
            setDefaultMode("review");
            trigger(group, "reviewConfirmedRecommendation", siteKey, id);
        } else {
            // A displayed map can survive rollback after the native terrain
            // samples have been cleared. Only reviewed plans may reuse it.
            setDefaultMode("survey");
            conductSurvey();
        }
    };
    const reportRecommendation = (message: string, ready?: boolean) => {
        setDefaultFeedback(message);
        if (ready) setMapRevision(n => n + 1);
    };

    const gradingEditor = (automatic: boolean) => project && editorSurvey && <LandfillGradingDraft
                key={automatic ? "recommended" : liveSurvey ? "live-boundary" : savedDraft.split(":")[0]}
                automaticDefault={automatic} extendedSearch={automatic && longSearch} onSearchLimit={() => setOfferLonger(true)}
                reportDefault={reportRecommendation} reportDefaultStatus={setDefaultStatus}
                startRecommendation={!automatic && canSearch ? startRecommendation : undefined}
                saved={liveSurvey ? "" : savedDraft} readOnlyPreview={!!liveSurvey} physicalPreview={physicalPreview}
                editorEarthwork={editorEarthwork} cancel={automatic ? closeDefault : closeDraft}
                reviewFarm={automatic || liveSurvey ? undefined : id => {
                    trigger(group, "reviewShoulderFarm", siteKey, id);
                    closeDraft();
                }}
                features={editorMap?.features} surveyedBounds={editorMap?.bounds} frontageEdges={editorMap?.frontageEdges}
                conversion={conversion} conversionArea={liveSurvey?.area ?? project.area}
                surveyProgress={progress} conductSurvey={conductSurvey} surveyFeedback={surveyFeedback || feedback}
                previewSite={siteKey} saveStatus={draftSaveStatus} saveFeedback={feedback}
                save={draft => { const id = ++nextDraftSave; trigger(group, "saveGradingDraft", siteKey, draft, id); return id; }}
                survey={editorSurvey} />;

    const [mapRevision, setMapRevision] = useState(0);
    useEffect(() => {
        if (+draftSaveStatus.split(",")[1] === 100) setMapRevision(n => n + 1);
    }, [draftSaveStatus]);
    const [skipStep, setSkipStep] = useState<"confirm" | "survey" | "save">();
    const [skipFeedback, setSkipFeedback] = useState("");
    useEffect(() => { setSkipFeedback(""); }, [siteKey, savedDraft.split(":")[0]]);
    const [skipId, setSkipId] = useState(0);
    const keepCurrent = () => {
        const signature = savedDraft.split(":")[0];
        if (!signature || liveSurvey || !project || project.outline.length < 3 || project.phase !== 0) {
            setSkipStep(undefined);
            setSkipFeedback("A current boundary is required. Conduct a plat survey and retry.");
            return;
        }
        const id = ++nextDraftSave;
        setSkipId(id);
        setSkipStep("save");

        trigger(group, "saveGradingDraft", siteKey, encodeChoices(signature, {}, project.outline.length), id);
    };
    useEffect(() => {
        if (skipStep !== "survey" || progress > 0) return;
        const timer = window.setTimeout(() => {
            if (surveyFeedback.startsWith("Plat survey stopped.")) setSkipStep(undefined);
            else keepCurrent();
        }, 450);
        return () => window.clearTimeout(timer);
    }, [skipStep, progress, savedDraft, liveSurvey, surveyFeedback, siteKey]);
    useEffect(() => {
        if (skipStep !== "save") return;
        const [id, value] = draftSaveStatus.split(",").map(Number);
        if (id === skipId && (value === 100 || value < 0)) {
            setSkipStep(undefined);
            setSkipFeedback(value === 100 ? "Existing slopes retained. Confirm this plan below to enable Begin pre-capping." : "Could not save the existing grade. Review the site message and retry.");
            return;
        }
        const timer = window.setTimeout(() => {
            setSkipStep(undefined);
            setSkipFeedback("Saving took too long. Check the saved plan before retrying.");
        }, 16000);
        return () => window.clearTimeout(timer);
    }, [draftSaveStatus, skipId, skipStep]);
    const restored = feedback.startsWith("Interrupted grading work was restored");
    const controls = <Dropdown label="Grading plan" tooltip="Choose a recommendation or design each edge yourself."
        open={collapsedAt === collapsePlan && (planOpen ?? planPhase === "surveyed")}
        onOpenChange={open => { setCollapsedAt(collapsePlan); setPlanOpen(open); }}>
        {confirmed && !playerOutwardWorking && <p className={styles.note}>You can still view the confirmed diagram below. Uncheck Grading plan selected to edit the plan or open the obstacle map.</p>}
        <ActionButton disabled={!canSearch || !!skipStep} onClick={() => { setSkipFeedback(""); setSkipStep("confirm"); }}>
            <span style={{color: confirmed ? "#bdbdbd" : "#72ccff"}}>Skip grading for this landfill and leave slopes as is</span>
        </ActionButton>
        {!confirmed && skipStep === "confirm" && <div role="alert" className={styles.feedback}>
            <p>Keep the existing slopes? This replaces your grading draft. Once capped, this choice is generally irreversible and may limit future conversions.</p>
            <ActionButton appearance={{backgroundColor:"#ae303c",borderColor:"#ff8991",color:"#ffffff"}} onClick={() => setSkipStep(undefined)}>No, cancel</ActionButton>
            <ActionButton appearance={{backgroundColor:"#1464a6",borderColor:"#85ccff",color:"#ffffff"}} onClick={() => {
                setDefaultFeedback("");
                if (!project || !savedDraft.split(":")[0] || liveSurvey) {
                    setSkipStep("survey");
                    conductSurvey();
                } else keepCurrent();
            }}>Yes, skip grading and keep existing slopes</ActionButton>
        </div>}
        {skipStep === "save" && <p role="status">Saving existing slopes...</p>}
        {!skipStep && skipFeedback && <p className={styles.feedback} role="status">{skipFeedback}</p>}
        <ActionButton disabled={confirmed || progress > 0 || playerOutwardWorking || regrading || !!defaultMode || !!skipStep} tooltip="Refresh a changed landfill outline and map nearby constraints."
            onClick={conductSurvey}>
            {progress > 0 ? "Surveying..." : surveyFeedback.startsWith("Plat survey stopped.") ? "Retry plat survey" : "1. Conduct plat survey"}
        </ActionButton>
        {progress > 0 && !defaultMode && <PlatSurveyProgress progress={progress} />}
        {!confirmed && !!farmOffer && !progress && !defaultMode && !playerOutwardWorking && !regrading &&
            <div role="alert">
                <p>{farmOffer.startsWith("shoulder") ? "Agriculture Surface 01 obstructs the proposed slope" :
                    "Agriculture Surface 01 overlaps this landfill"} ({farmOffer}).</p>
                {!farmConfirm ? <ActionButton onClick={() => setFarmConfirm(farmOffer)}>Review agriculture removal</ActionButton> :
                    <>
                        <p>This permanently removes the entire listed decoration, including any part outside the landfill. Abort cannot restore it.</p>
                        <ActionButton onClick={() => setFarmConfirm("")}>Cancel</ActionButton>
                        <ActionButton disabled={farmConfirm !== farmOffer} onClick={() => {
                            trigger(group, "clearFarmReview", siteKey, farmConfirm);
                            setFarmConfirm("");

                            setDefaultFeedback("");
                        }}>Remove listed agriculture surfaces</ActionButton>
                    </>}
            </div>}
        {progress === 0 && surveyFeedback && surveyFeedback !== defaultFeedback && <p className={styles.feedback} role="status">{surveyFeedback}</p>}
        <ActionButton disabled={!canSearch || !!skipStep}
            tooltip="Check outward grades first, followed by hybrid, inward, and the existing grade."
            onClick={() => startRecommendation()}>
            {defaultMode ? "2. Recommended plan" : longSearch ? "2. Run extended search" : confirmedRecommendation ? "2. Recheck recommendation" : "2. Use recommended plan (optional)"}
        </ActionButton>
        {largeSite && !confirmed && <ActionButton checked={longSearch} disabled={!canSearch || !!skipStep}
            label="Use extended search"
            tooltip="After the initial plan, allow up to 75 seconds to check more edges and curves. Unused time goes to unfinished checks. You can cancel the search."
            onClick={() => {setExtendedSearch(!longSearch); setOfferLonger(false);}}>
            <span style={{display:"inline-block",width:"1em",height:"1em",border:"2px solid currentColor",marginRight:"6px",lineHeight:"0.8em"}}>{longSearch?"X":""}</span>
            Use extended search
            <span aria-hidden="true" style={{display:"inline-block", marginLeft:"7px", width:"1.35em", height:"1.35em", lineHeight:"1.15em", textAlign:"center", border:"1px solid currentColor", borderRadius:"50%", fontWeight:"bold"}}>i</span>
        </ActionButton>}
        {offerLonger && largeSite && canSearch && !skipStep && <section role="alert">
            <p className={styles.note}>Time ran out before all options were checked on this large site. Try a longer search?</p>
            <ActionButton onClick={() => {setExtendedSearch(true); startRecommendation(true);}}>Yes, search longer</ActionButton>
            <ActionButton onClick={() => setOfferLonger(false)}>No, keep current choices</ActionButton>
        </section>}
        {defaultMode && <section aria-label="Recommended grading plan search">
            {defaultStatus.error ? <p className={styles.feedback} role="status">{defaultStatus.error}</p> :
                <ProgressGauge label={defaultMode === "review" ? "Checking for changed site constraints" : "Checking recommended grading plans"}
                    detail={defaultMode === "review" ? "Reviewing…" : "Searching…"} />}
            {defaultMode === "review" ? <p className={styles.note}>The saved plan will be reused if the site still matches.</p> : <>
                <p className={styles.note} role="status">{defaultStatus.ruledOut.toLocaleString()} {defaultStatus.ruledOut === 1 ? "option" : "options"} ruled out.</p>
                <p className={styles.note}>You can close the menu and deselect this landfill. Selecting another landfill stops the search. We’ll notify you when a plan is ready.</p>
            </>}
            {defaultStatus.lastRejected && <Dropdown label="Why the last option was ruled out">
                <p>{defaultStatus.lastRejected}</p>
            </Dropdown>}
            {defaultStatus.retry && <ActionButton onClick={defaultStatus.retry}>Retry grading check</ActionButton>}
            <ActionButton disabled={stopRequested} onClick={() => defaultStatus.saving ? setStopRequested(true) : closeDefault()}>
                {stopRequested ? "Stopping after this check…" : "Cancel recommendation search"}
            </ActionButton>
        </section>}
        {!defaultMode && defaultFeedback && !(confirmed && defaultFeedback === "Recommended plan selected.") && <p className={styles.feedback} role="status">
            {defaultFeedback}
            {defaultStatus.ruledOut > 0 && ` ${defaultStatus.ruledOut.toLocaleString()} ${defaultStatus.ruledOut === 1 ? "option" : "options"} ruled out.`}
        </p>}
        {!defaultMode && defaultStatus.error && canSearch && <ActionButton onClick={startRecommendation}>Retry grading check</ActionButton>}
        {project && <>
            <ActionButton disabled={confirmed || playerOutwardWorking || regrading || !!defaultMode || !!skipStep} tooltip={gradingPlanApproved ? "Review the saved slopes and waste destinations." :
                    "Choose slopes and waste destinations, then save the plan."}
                appearance={gradingPlanApproved && !confirmed && !defaultMode && !skipStep && !playerOutwardWorking && !regrading &&
                    (defaultFeedback.endsWith("Recommended plan selected.") || skipFeedback.startsWith("Existing slopes retained.") || confirmedRecommendation)
                    ? {backgroundColor:"#60450d",color:"#fff1ac",borderColor:"#ffda57",boxShadow:"0 0 8rem #ffbf33"} : undefined}
                onClick={() => { setDefaultFeedback(""); setSkipFeedback(""); setDraftOpen(true); }}>
                {gradingPlanApproved ? "3. Review or customize plan" : "3. Choose grading plan"}
            </ActionButton>
            {draftOpen && gradingEditor(false)}
            {!liveSurvey && savedDraft.split(":")[1] && gradingPlanApproved && !confirmed && !playerOutwardWorking && !regrading && !defaultMode &&
                <p role="status" className={styles.feedback} style={{backgroundColor: "#20543d", color: "#ffffff", fontWeight: "bold", fontSize: "1.1em", textAlign: "center"}}>
                    Scroll down to select and lock your grading plan
                </p>}
            {!liveSurvey && savedDraft.split(":")[1] && <Dropdown key={siteKey + "/" + mapRevision + "/" + savedDraft + "/" + confirmed}
                label={confirmed ? "Selected grading plan and map (confirmed)" : "Selected grading plan and map"} defaultOpen={!confirmed}>
                <CurrentGradingPlanSummary saved={savedDraft} edgeCount={project.outline.length} />
                <SavedGradingSchematic survey={draftSurvey!} saved={savedDraft} features={platSurvey?.features}
                    finish={savedFinish} caption="Selected plan diagram" fallback={<StageMap project={project} design={0} />} />
                <Dropdown label="Edge and corner details">
                    <SavedPlanChoices saved={savedDraft} outline={project.outline} />
                    <ShoulderNotice finish={savedFinish} outline={project.outline} />
                </Dropdown>
                {!!playerOutwardTopsoil && <p className={styles.feedback}>
                    Imported grading topsoil {volume((JSON.parse(playerOutwardTopsoil) as { total: number }).total)} cubic m.
                </p>}
                {playerOutwardWorking && <ActionButton onClick={() => trigger(group, "abortCapping")}>Abort outward preparation</ActionButton>}
            </Dropdown>}
            <Dropdown label="Site and work history">
              <dl className={styles.preparationReadings}>
                <PreparationReading label="Landfill area">{amount(project.area)} m²</PreparationReading>
                <PreparationReading label="Landfill area nodes">{project.outline.length}</PreparationReading>
                <PreparationReading label="Recorded storage">{format(project.waste, 0)} / {format(project.capacity, 0)}</PreparationReading>
                {project.phase > 0 && <PreparationReading label="Active design">{names[project.design]}</PreparationReading>}
                <PreparationReading label="Waste relocated">{volume(project.moved)} m3</PreparationReading>
                {project.acceptedRework > 0 && <PreparationReading label="Accepted rework estimate">{amount(project.acceptedRework)}</PreparationReading>}
              </dl>
            </Dropdown>
            {editable && project.phase === 2 && <Dropdown label="Revise recorded design" defaultOpen>
                <div className={styles.buttonRow}>
                    {names.map((name, index) => {
                        const unavailable = index === 1 ? project.interiorAvailable === false :
                            index === 2 && project.rimAvailable === false;
                        return <ActionButton key={name} tab current={design === index} disabled={unavailable}
                            tooltip={unavailable ? "The survey found no clear receiving spot for this blend." : undefined}
                            onClick={() => trigger(group, "quotePreparation", siteKey, index)}>{name}</ActionButton>;
                    })}
                </div>
            </Dropdown>}
            {hasQuote && <Dropdown label="Preparation costs and remaining work"><dl className={styles.preparationReadings}>
                <PreparationReading label="Cover surface estimate">{volume(project.coverArea)} m2</PreparationReading>
                <PreparationReading label="Remaining waste to move">{volume(project.remaining)} m3</PreparationReading>
                <PreparationReading label="Waste to rehandle">{volume(project.rework)} m3</PreparationReading>
                <PreparationReading label="Rework cost estimate">{amount(project.reworkCost)}</PreparationReading>
                <PreparationReading label="Total work estimate">{amount(project.cost)}</PreparationReading>
                {project.phase === 2 && <PreparationReading label="Continuing current design">{amount(project.continuingCost)}</PreparationReading>}
                {(project.phase > 0 || project.stockArea > 0) && layers.map(layer => <PreparationReading key={layer.name} label={`${layer.name} to order`}>
                    {volume(layer.depth * project.orderArea)} {layer.sheet ? "m²" : "m³"}
                    <span className={styles.preparationCredit}>
                        {volume(Math.min(project.stockArea, project.coverArea) * layer.depth)} credited
                    </span>
                </PreparationReading>)}
            </dl></Dropdown>}
            <div className={styles.buttonRow}>
                {editable && hasQuote && project.phase !== 0 && <ActionButton onClick={() => trigger(group, "acceptPreparation", siteKey, project.token)}>
                    {design === 0 ? "Confirm restoration quote" : "Confirm revision"}
                </ActionButton>}
                {(project.phase === 1 || project.phase === 3) && !project.queued &&
                    <ActionButton onClick={() => trigger(group, "pausePreparation", siteKey)}>Pause and revise</ActionButton>}
                {project.phase === 2 && <ActionButton onClick={() => trigger(group, "resumePreparation", siteKey)}>
                    Resume recorded design
                </ActionButton>}
            </div>
            {project.phase === 3 && <p className={styles.note}>Preparation is ready for cover.</p>}
            {project.phase === 4 && <p className={styles.note}>Design committed at the first cover operation.</p>}
        </>}
        {!defaultMode && feedback && feedback !== surveyFeedback && feedback !== defaultFeedback &&
            !(restored && (defaultMode || defaultFeedback || confirmed || surveyFeedback)) &&
            <p className={styles.feedback} role="status">{feedback}</p>}
    </Dropdown>;

    return <>
        {host && createPortal(controls, host)}
        {defaultMode === "calculate" && gradingEditor(true)}
    </>;
}

function CurrentGradingPlanSummary({ saved, edgeCount }: { saved: string; edgeCount: number }) {
    const encoded = saved.split(":")[1];
    if (!encoded || !edgeCount) return <p className={styles.note}>Conduct a plat survey to see a recommendation.</p>;

    const choices = Object.values(decodeChoices(encoded, edgeCount));
    const sections = [...choices, ...readAdditionalSubsections(saved).map(({ grade }) => grade)];
    const treatments = { outward: "Outward", hybrid: "Hybrid", inward: "Inward", wall: "Retaining wall" } as const;
    const summaries = (Object.keys(treatments) as Array<keyof typeof treatments>).flatMap(treatment => {
        const selected = sections.filter(grade => grade.treatment === treatment);
        if (!selected.length) return [];
        const ratios = [...new Set(selected.flatMap(({ ratio }) => ratio ? [ratio] : []))].sort((a, b) => a - b);
        return [`${treatments[treatment]}: ${selected.length}${ratios.length ? ` (${ratios.map(ratio => `1:${ratio}`).join(", ")})` : ""}`];
    });
    return <p className={styles.note}>{summaries.length
        ? summaries.join(" - ") : "Keep existing grade on all edges."}</p>;
}

function ShoulderNotice({ finish, outline }: { finish?: CornerFinish[]; outline: readonly (readonly number[])[] }) {
    const count = outline.length;
    if (!finish?.length || !count) return null;
    const joins = finish.filter(piece => !piece.edgeShoulder);
    const seams = shoulderJoins(finish, outline);
    const edges = Array.from(new Set(finish.filter(piece => piece.edgeShoulder).map(piece => piece.node)));
    const gaps = edges.filter(edge => edges.includes((edge + 1) % count) && !seams.has((edge + 1) % count) && !joins.some(j => j.node === (edge + 1) % count))
        .map(edge => `${edge + 1} and ${(edge + 1) % count + 1}`);
    return <div style={{ whiteSpace: "normal" }}>
        {joins.map(j => <p key={j.node}>Corner {j.node + 1} - Edges {(j.node + count - 1) % count + 1} and {j.node + 1} - {j.status === "as-is" ? "Original ground" :
            (j.status === "full" ? "Full" : "Partial") + (j.material === "waste" ? " waste shoulder" : " soil shoulder")}</p>)}
        {Array.from(seams, ([node, seam]) => <p key={`seam-${node}`}>Corner {node + 1} - Edges {(node + count - 1) % count + 1} and {node + 1} share a {seam.material} shoulder and continuous fence.</p>)}
        {gaps.length > 0 && <p>At separate subsection ends the fence returns to the boundary.</p>}
        {gaps.map(pair => <p key={pair}>Edges {pair} stop short of their shared corner. The original ground stays in place.</p>)}</div>;
}

function SavedPlanChoices({ saved, outline }: { saved: string; outline: SurveyPoint[] }) {
    const treatments = { keep: "Keep existing grade", inward: "Slope inward", outward: "Slope outward",
        hybrid: "Hybrid slope", wall: "Retaining wall" };
    const edges = getEdges(outline.map(([x, z]) => [x, z]));
    const primary = Object.entries(decodeChoices(saved.split(":")[1], edges.length))
        .filter(([, choice]) => choice.treatment !== "keep").map(([edge, grade]) => ({ edge: Number(edge), grade, subsection: false }));
    const additional = readAdditionalSubsections(saved).map(({ edge, grade }) => ({ edge, grade, subsection: true }));
    if (!primary.length && !additional.length) return <p className={styles.note}>Keep existing grade on all edges.</p>;
    return <dl className={styles.preparationReadings}>
        {[...primary, ...additional].map(({ edge, grade, subsection }, index) =>
            <PreparationReading key={`${edge}:${index}`} label={edges[edge]?.curve?.first===edge && grade.treatment==="inward"
                ? `Edges ${edge+1}-${edges[edge].curve!.last+1} (curve)` : `Edge ${edge + 1}${subsection || grade.section ? " subsection" : ""}`}>
                {treatments[grade.treatment]}{grade.ratio ? ` - ${gradeLabel(grade.ratio)}` : ""}
                {grade.section && edges[edge] ? ` - ${sectionLabel(edges[edge], grade.section)}` : ""}
                {grade.inwardLayout === "uniform" ? " - Uniform spread layer" : grade.inwardLayout === "oblongPad" ? " - Oblong flat pad (1:6)" : grade.inwardLayout === "widePad" ? " - Wide flat pad (1:6)" : typeof grade.inwardLayout==="number" ? " - "+grade.inwardLayout+" mounds ("+(grade.spacing??"auto")+")" : grade.inwardLayout === "plateau" ? " - Central mound with 12 m flat pad" : ""}
            </PreparationReading>)}
    </dl>;
}

export function expandsBoundary(saved: string) {
    const encoded = saved.split(":")[1];
    if (!encoded) return false;
    const count = encoded.split("|")[0].split(",").length / 3;
    const choices = Object.values(decodeChoices(encoded, count));
    return [...choices, ...readAdditionalSubsections(saved).map(section => section.grade)]
        .some(choice => choice.treatment === "outward" || choice.treatment === "hybrid");
}

import lateStyles from "./landfill-grading-draft.module.scss";
import {curveRuns} from "./landfill-curve-runs";
const lateClock=bindValue<string>(group,"lateTimer","");
const lateProbeBinding=bindValue<string>(group,"lateProbe","");
const lateChoices=bindValue<string>(group,"lateBankChoices","");
const lateResult=bindValue<string>(group,"lateBankResult","");
function useGradingSurvey(project:ReturnType<typeof readProject>) {
    const rawProfiles = useValue(gradingProfilesBinding);
    const rawTerrain = useValue(gradingTerrainBinding);
    const profiles = useMemo<GradingProfiles | undefined>(() => {
        try {
            const values = JSON.parse(rawProfiles) as GradeProfile[];
            if (Array.isArray(values)) return Object.assign(
                values.filter(row => Array.isArray(row) && row.length === 5 && row.every(Number.isFinite)),
                { terrain: readGradeTerrain(rawTerrain) });
        } catch { return undefined; }
    }, [rawProfiles, rawTerrain]);
    const rawFeatures = useValue(platFeaturesBinding);
    const platSurvey = useMemo(() => readPlatSurvey(rawFeatures), [rawFeatures]);
    const rawLiveSurvey = useValue(livePlatSurveyBinding);
    const liveSurvey = useMemo(() => {
        if (!rawLiveSurvey) return;
        try {
            const data = JSON.parse(rawLiveSurvey) as {
                area: number; outline: SurveyPoint[]; profiles: GradeProfile[]; terrain: unknown; map: unknown;
            };
            if (!Array.isArray(data.outline) || data.outline.length < 3 || !Array.isArray(data.profiles)) return;
            const map = readPlatSurvey(JSON.stringify(data.map));
            if (!map) return;
            return { area: data.area, outline: data.outline, profiles: Object.assign(data.profiles, {
                terrain: readGradeTerrain(JSON.stringify(data.terrain))
            }), map };
        } catch { return; }
    }, [rawLiveSurvey]);
    const draftSurvey = useMemo(() => project && { outline: project.outline, cells: project.cells, profiles,
        completedReceiver: project.phase >= 3 && project.moved > 0 ? project.cells[project.design] : undefined }, [project, profiles]);
    const editorSurvey = liveSurvey && draftSurvey ? {
        ...draftSurvey, outline: liveSurvey.outline, profiles: liveSurvey.profiles, completedReceiver: undefined
    } : draftSurvey;
    const editorMap = liveSurvey?.map ?? platSurvey;
    return {profiles,platSurvey,liveSurvey,draftSurvey,editorSurvey,editorMap};
} 
export function LateOutwardStudy({siteKey}:{siteKey:string}) {
    const [open,setOpen]=useState(false);
    const saved=useValue(gradingDraftBinding);
    const raw=useValue(dataBinding);
    const project=useMemo(()=>readProject(raw),[raw]);
    const paused=useValue(parkPausedBinding);
    const progress=useValue(platProgressBinding);
    const message=useValue(platFeedbackBinding);
    const {editorSurvey,editorMap}=useGradingSurvey(project);
    const response=useValue(lateResult);
    const [edge,select]=useState(-1);
    const [ratio,setRatio]=useState(0);
    const options=useValue(lateChoices);
    const clock=useValue(lateClock),probe=useValue(lateProbeBinding);
    const [checked,setChecked]=useState<Record<number,string>>({});
    const [pending,setPending]=useState(-1);
    const done=response.includes("|Completed.");
    useEffect(()=>{setChecked({});setPending(-1)},[siteKey,open,progress,clock!=="",saved]);
    useEffect(()=>{
        if(!open||!paused||progress||clock||!editorMap||!editorSurvey||done)return;
        if(pending>=0){
            const tag=siteKey+"|"+(pending+1)+"|";
            if(probe.startsWith(tag)){
                setChecked(prev=>({...prev,[pending]:probe.slice(tag.length)}));setPending(-1);
            }
            return;
        }
        const curves=curveRuns(active);
        const next=active.find(b=>!curves.has(b.index)&&["keep","outward"].includes(types[b.index]?.treatment??"keep")&&checked[b.index]===undefined);
        if(!next)return;
        const timer=setTimeout(()=>{
            const i=next.index;
            const ranges=lateOutwardSections(editorSurvey,editorMap.features,saved,i);
            const spans=Object.keys(ranges).flatMap(r=>ranges[+r].map(([a,b])=>[r,a,b].join(","))).join(";");
            setPending(i);trigger(group,"lateBank",siteKey+"#"+spans,-i-1,0);
        },140);
        return ()=>clearTimeout(timer);
    },[open,paused,progress,clock,siteKey,editorMap,editorSurvey,saved,checked,pending,probe,done]);
    const active=editorSurvey&&saved.includes(":")?getEdges(editorSurvey.outline.map(([x,z])=>[x,z])):[];
    const types=decodeChoices(saved.split("~")[0].split(":")[1]||"",editorSurvey?.outline.length??0);
    const firstEdge=active.find(b=>!curveRuns(active).has(b.index)&&["keep","outward"].includes(types[b.index]?.treatment??"keep"))?.index??-1;
    const current=edge<0?firstEdge:edge;
    const spans=useMemo(()=>open&&paused&&!progress&&editorSurvey&&editorMap&&current>=0
        ?lateOutwardSections(editorSurvey,editorMap.features,saved,current):{} as ReturnType<typeof lateOutwardSections>,
        [open,paused,progress,editorSurvey,editorMap,saved,current]);
    const screen=Object.keys(spans).flatMap(r=>spans[+r].map(([a,b])=>[r,a,b].join(","))).join(";");
    const bankKey=siteKey+"#"+screen;
    useEffect(()=>{
        setRatio(0);request(false);
        if(open&&paused&&!clock&&!progress&&current>=0&&!curveRuns(active).has(current)&&["keep","outward"].includes(types[current]?.treatment??"keep"))trigger(group,"lateBank",bankKey,current+1,0);
    },[open,paused,progress,current,bankKey]);
    const [requested,request]=useState(false);
    const [picked,pick]=useState<{key:string,edge:number,slope:number,quote:string}|null>(null);
    const running=clock.startsWith(siteKey+"|");
    const [,jobEdge,jobSlope,stage,elapsed,hz,schedule,delivered,loose,grassDelivery,grassArea,placedSoil]=clock.split("|");
    const durations=(schedule||"").split(",").map(Number);
    const names=["Site approval","Remove selected fence","Extend dirt surface","Acquire soil","Apply soil and grade Edge "+jobEdge,"Install tall wood fence","Order grass","Apply grass"];
    const confirmed=picked&&picked.quote===response&&!clock?picked:null;
    if(!project||!saved.includes(":"))return null;
    const banks=active;
    const curves=curveRuns(banks);
    const plan=types;
    const type=(i:number)=>plan[i]?.treatment??"keep";
    const eligible=(i:number)=>!curves.has(i)&&["keep","outward"].includes(type(i));
    const id=edge<0?banks.find(b=>eligible(b.index))?.index??-1:edge;
    const base=siteKey+"|"+(id+1)+"|";
    const available=!eligible(id)?"Version locked. Only individual As-is and Outward edges can change.":options.startsWith(base)&&paused&&!progress?options.slice(base.length):"";
    const fitted=available.startsWith("OPTIONS|")?available.split("|")[1].split(",").map(Number):[];
    const prefix=base+ratio+"|";
    const result=requested&&response.startsWith(prefix)?response.slice(prefix.length):"";
    const ready=result.startsWith("READY|")&&paused&&!progress&&fitted.includes(ratio);
    const run=()=>{request(true);trigger(group,"lateBank",bankKey,id+1,ratio);};
    return <Dropdown label="Late outward regrading">
        {running?<div>
            <p>{"Edge "+jobEdge+" - Outward 1:"+jobSlope}</p>
            {paused&&<p>Resume the simulation to continue work.</p>}
            {names.map((label,i)=>{
                const total=durations[i],left=i<+stage?0:i>+stage?total:Math.max(0,total-(+elapsed/+hz));
                return <div key={i}>{(i===4||i===7)&&<GradingDelivery
                    label={i===4?"Loose soil delivery":"Grass delivery"} unit={i===4?"cu m":"sq m"}
                    quantity={i===4?+loose:+grassArea} delivered={i===4?+delivered:+grassDelivery}
                    ordering={+stage===i-1?Math.max(0,durations[i-1]-+elapsed/+hz):0}
                    active={+stage===i-1||+stage===i} paused={paused}/>}
                    <ProgressGauge label={label} percent={100*(1-left/total)}
                  detail={(i===4?Math.floor(+placedSoil*(1-left/total))+" / "+placedSoil+" compacted cu m - ":"")+(i<+stage?"Complete":i>+stage?"Waiting - "+total+" s":Math.ceil(left)+" s remaining")}/></div>;
            })}
        </div>:clock?<p>Regrading another landfill.</p>:<>
        {confirmed?<div><strong>Selected outward slope</strong><p>{confirmed.quote.split("|").pop()}</p>
          <p>Fencing comes down. New ground gets dirt while the existing cap stays green. Grading is permanent. Tall wood fencing returns before grass. Resume simulation after confirming. Reloading interrupts work.</p>
          <ActionButton disabled={!paused||!!progress} appearance={{backgroundColor:"#df8e2e",color:"#191919"}} onClick={()=>{trigger(group,"lateBank",confirmed.key,confirmed.edge,-confirmed.slope);pick(null)}}>Confirm and start regrading</ActionButton>
          {!paused&&<p>Pause to confirm.</p>}</div>:response.startsWith(siteKey+"|")&&!open&&!response.includes("|READY|")&&<p>{response.split("|").pop()}</p>}
        <p>Pause and survey the closed site. Change one As-is or Outward edge at a time.</p>
        <ActionButton onClick={()=>{select(confirmed?confirmed.edge-1:-1);setRatio(0);request(false);setOpen(true)}}>Review outward slopes</ActionButton></>}
        {open&&createPortal(<div className={lateStyles.overlay} onMouseDown={e=>e.stopPropagation()}>
        <section role="dialog" aria-modal="true" className={lateStyles.dialog} style={{width:"1110px",height:"auto",padding:"18px",whiteSpace:"normal"}}>
            <header className={lateStyles.header}><h2>Late outward regrading</h2><ActionButton onClick={()=>setOpen(false)}>Close</ActionButton></header>
            <p>Soil only. The fence comes down temporarily. Only the new extension gets dirt. After grading, tall wood fencing goes up and grass returns last. Gray edges show why they cannot change.</p>
            <div style={{display:"flex"}}>
            <div data-landfill-scroll="" style={{width:"290px",height:"445px",overflowY:"auto",display:"flex",flexDirection:"column"}}>
            {banks.filter(b=>!curves.has(b.index)||curves.get(b.index)?.first===b.index).map(b=>{
                const i=b.index,c=curves.get(i);
                const status=i===id&&available?available:checked[i];
                const gray=!eligible(i)||!!status&&!status.startsWith("OPTIONS|");
                return <div key={i} style={{flexShrink:0}}><ActionButton appearance={gray?{backgroundColor:"#46474c",color:"#ddd",borderColor:id===i?"#ffc77f":"#65666b"}:undefined} toggle={id===i} onClick={()=>{select(i);request(false)}}>
                  {c?"Edges "+(i+1)+"–"+(c.last+1):"Edge "+(i+1)} · {type(i)==="keep"?"As-is":type(i)}{eligible(i)?"":" · Version locked (V5.13)"}
                </ActionButton></div>})}</div>
            <LateBankVisual survey={editorSurvey!} features={editorMap?.features} surveyedBounds={editorMap?.bounds} index={id} ratio={eligible(id)?ratio:0} sections={spans[ratio]} onPick={i=>{if(i!==id){select(curves.get(i)?.first??i);request(false)}}}/>
            <div style={{display:"flex",flexDirection:"column",width:"185px",height:"495px",overflowY:"auto"}}><ActionButton disabled={!!clock||!paused||!!progress} onClick={()=>{request(false);trigger(group,"conductPlatSurvey",siteKey)}}>Survey closed site</ActionButton>
              <strong>Target slope</strong>
              {!fitted.length?<p>{available||"Survey required."}</p>:<p>Shallower only</p>}
              {[2,3,4,5,6,7,8,9,10].filter(r=>fitted.includes(r)).map(r=><ActionButton key={r} toggle={ratio===r} appearance={ratio===r?{backgroundColor:"#246355"}:undefined} onClick={()=>{setRatio(r);request(true);trigger(group,"lateBank",bankKey,id+1,r)}}>1:{r}</ActionButton>)}
              <div style={{display:"flex",justifyContent:"center",padding:"3px 0",flexShrink:0}}>
                <svg style={{width:"32px",height:"23px"}} viewBox="0 0 32 23"><path d="M10 1.5 H22 V10 H30 L16 21.5 L2 10 H10 Z" stroke="#fff" strokeWidth="1.7" strokeLinejoin="round" fill={ready?"#a5edac":"none"}/></svg>
              </div>
              <ActionButton disabled={!ready} appearance={ready?{backgroundColor:"#246355"}:{backgroundColor:"#48494b",color:"#aaa"}} onClick={()=>{if(ready){pick({key:bankKey,edge:id+1,slope:ratio,quote:response});setOpen(false)}}}>Save selection</ActionButton></div>
            </div>
            {!paused?<p>Pause the simulation before surveying or applying fill.</p>:<p>{progress?"Surveying… "+progress+"%":message}</p>}
            {clock?<p style={{color:"#ffdc97"}}>{clock}</p>:result&&<p>{result.replace("READY|","")}</p>}
            {result.startsWith("Completed.")&&<ActionButton onClick={()=>{request(false);setRatio(0);trigger(group,"lateBank",bankKey,id+1,0)}}>Refresh slopes</ActionButton>}
            {ready&&<p>Return to Capping to confirm and start this work.</p>}
            <div className={lateStyles.footerActions}>
            {ratio>0&&!ready&&<ActionButton disabled={!paused||!!progress} onClick={()=>run()}>Recheck Edge {id+1}</ActionButton>}
            </div>
        </section></div>,document.querySelector("[data-landfill-overlay]")??document.body)}
    </Dropdown>;
}
export function CappingGradePlan() {
    const saved = useValue(gradingDraftBinding);
    const rawProject = useValue(dataBinding);
    const grade = readProject(rawProject);
    const rawFinish = useValue(cornerFinishBinding);
    let finish: CornerFinish[] | undefined;
    try {
        const published = rawFinish ? JSON.parse(rawFinish) : undefined;
        if (Array.isArray(published)) finish = published;
    } catch { /* Wait for a complete publication. */ }
    if (!grade || !saved.split(":")[1]) return null;
    return <Dropdown label="Selected grading plan" defaultOpen>
        <Dropdown label="Edge and corner details">
            <SavedPlanChoices saved={saved} outline={grade.outline} />
            <ShoulderNotice finish={finish} outline={grade.outline} />
        </Dropdown>
        <SavedGradingSchematic survey={{ outline: grade.outline, cells: grade.cells }}
            saved={saved} finish={finish} caption="Recorded plan diagram" fallback={<StageMap project={grade} design={grade.design} />} />
    </Dropdown>;
}

function GradingDelivery({label,quantity,delivered,ordering,active,paused,unit="cu m"}:{
    label:string;quantity:number;delivered:number;ordering:number;active:boolean;paused:boolean;unit?:string
}){
    const amount=(n:number)=>(Math.round(n*10)/10).toLocaleString();
    const status=!active?undefined:ordering>0?
        Math.ceil(ordering)+" simulated s to minimum"+(paused?" · Paused":""):
        delivered<100?"Deliveries continue":"Delivery complete";
    return <ProgressGauge label={label} percent={delivered}
        threshold={{percent:50,label:"Minimum - "+amount(quantity/2)+" "+unit,status}}
        detail={amount(quantity*delivered/100)+" / "+amount(quantity)+" "+unit}/>;
}

export function GradingAbort() {
    const raw = useValue(workTimersBinding);
    const [phase,left,total,,,,,index,operations] = raw ? JSON.parse(raw) : [];
    if (phase === 5 || phase === 6) return null;
    if (phase === 8 || phase === 4) return <p className={styles.note}>Grading complete. The grading Abort window has closed.</p>;
    const seconds = Math.ceil((left + Math.max(0,(operations?.length ?? 1)-index-1)*total)/60);
    return <ActionButton appearance={{backgroundColor:"#aa3039",color:"white"}}
        tooltip="Abort before the final grade is verified. Cleared plants and decorations cannot be restored."
        onClick={()=>trigger(group,"abortCapping")}>
        {phase===3 ? "Abort grading · "+(seconds>0 ? seconds+" simulated s left" : "Final verification") : "Abort preparation"}
    </ActionButton>;
}

export function PreparationWorkTimers() {
    const soilQuote = useValue(playerOutwardTopsoilBinding);
    const paused = useValue(parkPausedBinding);
    const prompt = useValue(boundaryBinding);
    const raw = useValue(workTimersBinding);
    const saved = useValue(gradingDraftBinding);
    const project = readProject(useValue(dataBinding));
    if(prompt) {
        const [id, removable, plants, ...rows] = prompt.split("|");
        const names = rows.filter(name => name.trim().length > 0);
        const cancel = () => trigger(group,"answerBoundary",-Number(id));
        return <ConfirmationBox className={styles.preGradeConfirmation} onCancel={cancel}>
            <strong>{removable==="1" ? "Begin Pre-capping?" : "Resolve these conflicts before Pre-capping"}</strong>
            <p>Standalone trees and shrubs in the work area: {plants}</p>
            {names.length > 0 ? <strong>{removable==="1" ? "Entire surfaces to remove" : "Features to review"}</strong> :
                removable==="1" && <p>No separate surfaces need removal.</p>}
            {names.map((name,index)=><p key={index}>{name}</p>)}
            {removable==="1" ? <p>The landfill fence will be replaced. Clearing is permanent, including any part of a listed surface outside the site. Abort cannot restore removed landscaping or surfaces.</p> :
                <p>Protected features stay in place. Cancel, adjust the grade or clear the conflict manually, then survey again.</p>}
            <ActionButton appearance={{backgroundColor:"#ae303c",borderColor:"#ff8991",color:"#ffffff"}} onClick={cancel}>Cancel</ActionButton>
            {removable==="1" && <ActionButton appearance={{backgroundColor:"#ff9e35",borderColor:"#ffce89",color:"#291806"}}
                onClick={()=>trigger(group,"answerBoundary",Number(id))}>Confirm and begin Pre-capping</ActionButton>}
        </ConfirmationBox>;
    }
    if (!raw || !project) return null;

    const [phase, left, total, wasteDone, waste, dirtDone, dirt, gradeIndex, operations, patchDone = 0, patchCount = 0, delivery = 0, application = 0] = JSON.parse(raw) as
        [number, number, number, number, number, number, number, number, number[], number?, number?, number?, number?];
    const soil: {total:number,locations:[number,number][]} = soilQuote ? JSON.parse(soilQuote) : {total:0,locations:[]};
    const byLocation = new Map(soil.locations);
    if (phase < 0) return null;
    if (phase === 5) return <div className={styles.buttonRow}>
        <ActionButton tooltip="Restore the original terrain so this landfill can retry Pre-capping."
            onClick={() => trigger(group, "abortCapping")}>Retry grading rollback</ActionButton>
    </div>;
    if (phase === 6) return <ProgressGauge label="Checking and restoring terrain"
        percent={patchCount > 0 ? 100 * patchDone / patchCount : undefined} detail={`${patchDone} of ${patchCount} checks complete`} />;
    const edgeChoices = decodeChoices(saved.split(":")[1], project.outline.length);
    const banks = getEdges(project.outline.map(([x,z])=>[x,z]));
    const gradeEdges = Object.entries(edgeChoices).filter(([, grade]) =>
        grade.treatment === "inward" || grade.treatment === "outward" || grade.treatment === "hybrid");
    const fenceRequired = waste + dirt > 0;
    const opened = phase === 2 || phase === 3 || phase === 4 || phase === 8;
    const timeLeft = `${Math.ceil(left / 60)} simulated s left`;
    const progress = total > 0 ? 100 * (total - left) / total : 0;
    const surface = (done: number, count: number) => count === 0 ? "No extension required" :
        done >= count ? `Complete · ${count} of ${count}` : phase < 2 ? `Queued · ${count} to place` : `${done} of ${count} placed`;

    return <>
        {phase === 0 && paused && <p role="status" className={styles.feedback}>
            {left >= total ? "Grading work will begin when you resume the simulation." : "Resume the simulation to continue preparation."}
        </p>}
        {gradeEdges.length > 0 && phase !== 4 && <p role="status" className={styles.feedback}>
            The simulation may pause temporarily during grading while the game updates and checks the terrain.
        </p>}
        {gradeEdges.length > 0 && <Dropdown label="Edge and corner grading timers" defaultOpen={phase !== 4}>
            {soil.total>0&&<p>Estimated grading soil · {volume(soil.total)} cu m. Delivery and application are simulated.</p>}
            {(operations?.length ? operations : gradeEdges.map(([edge]) => Number(edge) + 1)).map((location, index) => {
                const n = project.outline.length;
                let label = location < 0 ? `Corner ${-location} (Edges ${-location === 1 ? n : -location - 1} and ${-location})` : location === 0 ? "Saved terrain pass" : `Edge ${location}`;
                const bend=banks[location-1]?.curve;
                if(bend && bend.first===location-1 && edgeChoices[location-1]?.treatment==="inward")
                    label=`Edges ${location}-${bend.last+1} (curve)`;
                if (location > 0 && n >= 3 && edgeChoices[location - 1]?.treatment === "outward") {
                    const ends = [location === 1 ? n : location - 1, location === n ? 1 : location + 1]
                        .filter(k => ["keep", "wall"].includes(edgeChoices[k - 1]?.treatment));
                    if (ends.length) label += " including isolated end treatment at Edge " + ends.join(" and Edge ");
                }
                const complete = phase === 4 || phase === 8 || !!operations?.length && index < gradeIndex;
                const active = phase === 3 && index === gradeIndex;
                const checking = active && patchCount > 0;
                const amount=location===0?soil.total:byLocation.get(location)??0;
                if(amount>0 && application>0){
                    const received=complete?100:active?delivery:0;
                    const applied=complete?1:active?Math.max(0,1-left/application):0;
                    const units=(ratio:number)=>volume(amount*ratio)+" / "+volume(amount)+" cu m";
                    return <div key={location}>
                        <GradingDelivery label={label+" · Soil delivery"} quantity={amount}
                            delivered={received} ordering={Math.max(0,left-application)/60} active={active} paused={paused}/>
                        <ProgressGauge label="Soil application" percent={100*applied}
                            detail={units(applied)+" · "+(complete?"Verified":!active?"Queued":left>application?
                            "Waiting for minimum":left?timeLeft:"Verifying terrain")}/>
                        {checking&&<ProgressGauge label="Verifying terrain" percent={100*patchDone/patchCount}
                            detail={patchDone+" of "+patchCount+" patches"}/>}
                    </div>;
                }
                return <ProgressGauge key={location} label={label} percent={complete ? 100 : checking ? 100 * patchDone / patchCount : active ? progress : 0}
                    detail={complete ? "Verified" : checking ? `${patchDone} of ${patchCount} terrain patches verified` :
                        active ? (left ? timeLeft : "Verifying terrain") : "Queued"} />;
            })}
        </Dropdown>}
        <Dropdown label="Pre-grade preparation timers" defaultOpen={phase !== 4}>
            <ProgressGauge label="Obtain site modification approval"
                percent={phase > 0 ? 100 : progress}
                detail={phase === 0 ? timeLeft : phase === 1 ? "Waiting for engineering validation" : "Complete"} />
            <ProgressGauge label="Open stock fence sections" percent={opened && fenceRequired ? 100 : phase === 7 ? progress : 0}
                detail={!fenceRequired ? "No fence changes required" : opened ? "Complete" : phase === 7 ? timeLeft : "Queued"} />
            <ProgressGauge label="Install replacement fence" percent={phase === 4 && fenceRequired ? 100 : phase === 8 ? progress : 0}
                detail={!fenceRequired ? "No fence changes required" : phase === 4 ? "Complete" : phase === 8 ? timeLeft : "Queued"} />
            <ProgressGauge label="Extend landfill surface" percent={waste > 0 ? 100 * wasteDone / waste : 0} detail={surface(wasteDone, waste)} />
            <ProgressGauge label="Extend dirt boundary" percent={dirt > 0 ? 100 * dirtDone / dirt : 0} detail={surface(dirtDone, dirt)} />
        </Dropdown>
    </>;
}

export function LandfillRegrading({ siteKey }: { siteKey: string }) {
    const raw = useValue(regradePanelBinding);
    const blocker = useValue(councilBlockerBinding);
    const feedback = useValue(regradeFeedbackBinding);
    const [confirm, setConfirm] = useState<number>();
    if (!raw) return null;
    const [active, left, total, original, current, uncap, stage, remaining, abort, planners, engineers, ...durations] = JSON.parse(raw) as number[];
    if(active===4){
        const delivered=Math.max(0,Math.min(1,2*(1-left/total)));
        return <Dropdown label="Restore original grade" defaultOpen>
            <ProgressGauge label="Mobilize equipment and arrange earthmoving" percent={100*delivered}
                detail={Math.floor(stage*delivered).toLocaleString()+" / "+stage.toLocaleString()+" m3 of handling capacity"}/>
            <ProgressGauge label="Restore site and verify original terrain" percent={Math.max(0,100*(1-2*left/total))}
                detail={left>total/2?"Queued":left>0?Math.ceil(left/60)+" simulated s left":"Surveying and checking terrain"}/>
            <p>Estimated rework cost { (stage*4).toLocaleString() }. Material handling and costs are estimates.</p>
            {left>0 && <ActionButton onClick={()=>trigger(group,"regradeAction",siteKey,2)}>Cancel restoration</ActionButton>}
        </Dropdown>;
    }
    if (active === 3) {
        const time = (ticks:number) => {
            const s=Math.ceil(ticks/60);
            return Math.floor(s/60)+":"+String(s%60).padStart(2,"0");
        };
        const fired = planners+" city planner"+(planners===1?"":"s")+" and "+engineers+" engineer"+(engineers===1?"":"s")+" fired";
        const labels = ["Obtaining city council approval", planners>=0 ? fired : "City evaluating original site failures",
            "Commissioning engineering uncapping study", "Obtaining demolition and uncapping materials", "Obtaining final city council approval"];
        return <Dropdown key="reset-progress" label="Reset grade design" defaultOpen>
            {abort>0 && <ActionButton onClick={()=>trigger(group,"regradeAction",siteKey,2)}>Abort reset · {time(abort)} left</ActionButton>}
            {labels.map((label,i)=><ProgressGauge key={i} label={label}
                percent={stage>i?100:stage<i?0:100*(1-remaining/durations[i])}
                detail={stage>i?"Complete":stage<i?"Queued · "+time(durations[i]):time(remaining)+" left"}/>)}
            {stage>=5 && <ProgressGauge label={stage<7?"Removing cover":"Restoring the recorded site"}
                percent={stage<7?0:100*(1-left/total)} detail={stage<7?"Verifying cover":left>0?time(left)+" left":"Checking the site"}/>}
            <p className={styles.note}>Simulation time · Staff changes and material orders are simulated.</p>
        </Dropdown>;
    }
    const choices = uncap ? [{ id: 3, label: "Remove cover and restore original grade", enabled: !!original,
        explanation: "After final approval, remove the cap and restore the original recorded grade and perimeter." }]
        : [
            { id: 0, label: "Start from original recorded grade", enabled: !!original,
                explanation: "Return ground changed by the mod to its recorded starting heights. Prior exterior work from this grade is removed and the stock fence is restored." },
            { id: 1, label: "Start from current recorded grade", enabled: !!current,
                explanation: "Keep the recorded terrain and restart the grading survey from that surface. Approve a fresh plan before Pre-capping." },
        ];
    const selected = choices.find(choice => choice.id === confirm && choice.enabled);
    const restore = !active && !uncap && <>
        <ActionButton disabled={!!blocker} tooltip={blocker || "Schedule a costly return to the first recorded terrain."}
            onClick={()=>setConfirm(4)}>Abandon project and restore original grade</ActionButton>
        {confirm===4 && <ConfirmationBox className={styles.preGradeConfirmation} onCancel={()=>setConfirm(undefined)}>
            <strong>Abandon this project?</strong>
            <p>Restoration is costly. Crews must move material back, remove exterior work and rebuild the original perimeter. Clearing cannot be undone. The current plan will be lost.</p>
            <ActionButton onClick={()=>setConfirm(undefined)}>Keep project</ActionButton>
            <ActionButton onClick={()=>{setConfirm(undefined);trigger(group,"regradeAction",siteKey,4);}}>Start timed restoration</ActionButton>
        </ConfirmationBox>}
    </>;
    if(!active && !total)return <>{restore}{blocker && <p>{blocker}</p>}{feedback && <p>{feedback}</p>}</>;
    return <>{restore}<Dropdown label="Reset grade design">
        {!active && blocker && <p className={styles.feedback} role="status">{blocker}</p>}
        {active ? <>
            <ProgressGauge label={active === 1 ? "Restore original grade" : "Prepare current grade"} percent={100 * (1 - left / total)}
                detail={left > 0 ? `${Math.ceil(left / 60)} simulated s left` : "Checking the recorded site"} />
            <ActionButton onClick={() => trigger(group, "regradeAction", siteKey, 2)}>Cancel regrading</ActionButton>
        </> : <>
            <div className={styles.buttonRow}>{choices.map(choice => <ActionButton key={choice.id}
                disabled={!choice.enabled} tooltip={blocker || (choice.id === 1 && !!original && !current
                    ? "Restore the original grade first to replace existing exterior work." : choice.explanation)}
                onClick={() => setConfirm(choice.id)}>{choice.label}</ActionButton>)}</div>
            {selected && <ConfirmationBox className={styles.preGradeConfirmation} onCancel={() => setConfirm(undefined)}>
                <p><strong>This reset is highly unrealistic and irreversible after final approval.</strong></p>
                <p>{selected.explanation}</p>
                <p>City council approval may take considerable time. You can abort during review, until final approval.</p>
                <ActionButton onClick={() => setConfirm(undefined)}>Cancel</ActionButton>
                <ActionButton onClick={() => {
                    trigger(group, "regradeAction", siteKey, selected.id);
                    setConfirm(undefined);
                }}>Request city council approval</ActionButton>
            </ConfirmationBox>}
        </>}
        {feedback && <p className={styles.feedback} role="status">{feedback}</p>}
    </Dropdown></>;
}


const gradeHeights=bindValue<string>(group,"gradeHeights","");
let heightRequest=0;
function GradeHeightWindow({siteKey}:{siteKey:string}){
    const data=useValue(gradeHeights);
    const [id,setId]=useState(0);
    const [lines,setLines]=useState(false);
    useEffect(()=>setId(0),[siteKey]);
    function open(fill=false){const request=(fill?-1:1)*++heightRequest;setId(request);trigger(group,"readGradeHeights",siteKey,request);}
    const chart=useMemo(()=>{
        if(!id || !data)return null;
        const [response,revision,scale,offset,...cells]:number[]=JSON.parse(data);
        if(response!==id)return null;
        if(!cells.length)return <p>{id<0?"Run Fill low spots after Capping to record this map.":"No completed grading record for this landfill."}</p>;
        const values=new Map<number,number>();
        let min=Infinity,max=-Infinity,left=Infinity,right=-Infinity,top=Infinity,bottom=-Infinity;
        for(let i=0;i<cells.length;i+=3){
            const x=cells[i],y=cells[i+1],z=cells[i+2]/scale-offset;
            values.set(y*65536+x,z);
            min=Math.min(min,z);max=Math.max(max,z);left=Math.min(left,x);right=Math.max(right,x);top=Math.min(top,y);bottom=Math.max(bottom,y);
        }
        const step=Math.max(1,Math.ceil((max-min)/16));
        const paths=Array(32).fill("");
        const colors=paths.map((_,i)=>"rgb("+[255-8*i,255-3*i,255-6*i].join(",")+")");
        const boundary=(a:number,b:number,c:number,d:number,z:number,u:number,v:number)=>{
            const p=[[a,b,z],[c,b,u],[c,d,v]];
            for(let h=(Math.floor(Math.min(z,u,v)/step)+1)*step;h<=Math.max(z,u,v);h+=step){
                let n=0;
                for(let k=0;k<3;k++){
                    const f=p[k],t=p[(k+1)%3];
                    if((f[2]<h)===(t[2]<h))continue;
                    const r=(h-f[2])/(t[2]-f[2]);
                    paths[0]+=(n++?"L":"M")+(f[0]+r*(t[0]-f[0])).toFixed(2)+" "+(f[1]+r*(t[1]-f[1])).toFixed(2);
                }
            }
        };
        const bandOf=(z:number)=>lines?1:Math.round(31*(z-min)/Math.max(.001,max-min));
        values.forEach((z,key)=>{
            const x=key%65536-left,y=Math.floor(key/65536)-top;
            const band=bandOf(z);
            // One rectangle per continuous row of equal shade. Contours still
            // use every original sample, including gaps around protected areas.
            if(!x||!values.has(key-1)||bandOf(values.get(key-1)!)!==band){
                let span=1;
                while(x+span<=right-left&&values.has(key+span)&&bandOf(values.get(key+span)!)===band)span++;
                paths[band]+="M"+(x-.5)+" "+(y-.5)+"h"+span+"v1h-"+span+"Z";
            }
            if(!lines)return;
            const u=values.get(key+1),v=values.get(key+65537),w=values.get(key+65536);
            if(v!==undefined && u!==undefined)boundary(x,y,x+1,y+1,z,u,v);
            if(v!==undefined && w!==undefined)boundary(x+1,y+1,x,y,v,w,z);
        });
        const width=right-left+3,height=bottom-top+3;
        return <>
            <p>Grade {revision} · Recorded terrain · {min.toFixed(2)} m low to {max.toFixed(2)} m high</p>
            <svg style={{width:"100%",height:"52vh",backgroundColor:"#172830"}} viewBox={"-1 -1 "+width+" "+height}>
                {lines?<><path d={paths[1]} fill="#eff6ee"/><path d={paths[0]} fill="none" stroke="#17644c" strokeWidth={Math.max(width,height)/560}/></>:
                    paths.map((d,i)=>d && <path key={i} fill={colors[i]} stroke={colors[i]} strokeWidth={.04} d={d}/>)}
            </svg>
            {lines?<p>Contour interval {step} m · Closer lines indicate steeper ground.</p>:<div style={{display:"flex",alignItems:"center"}}>Low {colors.map((color,i)=><div key={i} style={{backgroundColor:color,width:"2.5%",height:"14rem"}}/>)} High</div>}
        </>;
    },[id,data,lines]);
    return <><ActionButton onClick={()=>{setLines(false);open();}}>Completed grade heightmap</ActionButton>
        <ActionButton onClick={()=>{setLines(false);open(true);}}>Fill Low heightmap</ActionButton>
        {!!id && createPortal(<div className={styles.overlay} onMouseDown={e=>e.stopPropagation()} style={{zIndex:10001,display:"flex",alignItems:"center",justifyContent:"center",position:"fixed",top:0,left:0,width:"100vw",height:"100vh",pointerEvents:"auto",backgroundColor:"rgba(0,0,0,.5)"}}>
            <div style={{width:"68vw",padding:"20rem",backgroundColor:"#302826",color:"white",fontSize:"16rem"}}>
                <div style={{display:"flex",justifyContent:"space-between",alignItems:"center"}}>{id<0?"Fill Low heightmap":"Completed grade heightmap"}<ActionButton onClick={()=>setId(0)}>Close</ActionButton></div>
                <div style={{display:"flex"}}><ActionButton disabled={!lines} onClick={()=>setLines(false)}>White to green</ActionButton><ActionButton disabled={lines} onClick={()=>setLines(true)}>Contour lines</ActionButton></div>
                {chart || <p>Reading recorded heights...</p>}
            </div>
        </div>,document.body)}</>;
}

const parkPausedBinding=bindValue<boolean>(group,"parkPaused",false);
const parkTestBinding=bindValue<string>(group,"parkTest","");
const parkTools=[
    ["Naturalize mound bases","Add a gently curved skirt at the base of recorded waste mounds. Preserve their summits."],
    ["Fill low spots · protect pads","Add soil up to the lower common level. Leave detected flat mound tops exposed."],
    ["Fill low spots · allow higher grade","Use a higher common level where it fits. This can bury existing flat pads."],
    ["Create rolling hills","Add up to three rounded, asymmetric hills away from recorded waste mounds."],
    ["Reset Parks soil","Remove all Parks fill back to the recorded cap. Keep the original grading and waste mounds."],
    ["Follow crests on As-is and retaining walls","Run the fence up the slope to the crest and back down. Graded slopes stay on the exterior. Keep the current wood style and access gaps."],
    ["Restore exterior fence route","Return moved spans to the closed landfill boundary. Keep the current style."],
    ["Low wooden fence","Change the closed perimeter to low residential wood where the game provides that style."],
    ["Tall wooden fence","Return to tall wood without changing the route."],
    ["Add fences above steep banks","Keep existing fences. Add matching sections at exposed crests with a 1:3 or steeper bank and at least 1 m of drop. Inspect gaps after placement."],
    ["Remove added crest sections","Keep the main perimeter or crest route and remove only the supplemental fence sections."]
];
export function DevelopmentGradeReset({ siteKey, closed }: { siteKey: string; closed:boolean }) {
    const [parks,setParks]=useState(false);
    const [tool,setTool]=useState(0);
    const report=useValue(parkTestBinding);
    const paused=useValue(parkPausedBinding);
    useEffect(()=>setTool(0),[siteKey]);
    const [repair,setRepair]=useState(false);
    useEffect(()=>setRepair(false),[siteKey]);
    const blocker = useValue(developmentGradeResetBlockerBinding);
    const progress = useValue(developmentGradeResetProgressBinding);
    const feedback = useValue(regradeFeedbackBinding);
    const [confirm, setConfirm] = useState(false);
    return <>
        <ActionButton expanded={parks} tooltip="Inspect the original grade and test soil-only conversion changes after closure." onClick={()=>{setTool(0);setParks(!parks);}}>Parks tools {parks?"−":"+"}</ActionButton>
        {parks && <>
            <GradeHeightWindow key={siteKey} siteKey={siteKey}/>
            {!closed && <p>Finish Capping and pause the simulation to use the soil and fence tools.</p>}
            {closed && !paused && <p role="status">Pause the city to enable soil changes.</p>}
            {parkTools.map(([name,tip],i)=><ActionButton key={name} disabled={!closed || !paused} tooltip={closed ? tip : "Finish Capping first. " + tip} onClick={()=>setTool(i+1)}>{name}</ActionButton>)}
            {closed && tool>0 && <ConfirmationBox className={styles.preGradeConfirmation} onCancel={()=>setTool(0)}>
                <p>{parkTools[tool-1][1]}</p>
                <p>{tool>=10?"Main fence route stays in place.":tool>5?"Changes the main fence.":"Changes the terrain and Parks record."}</p>
                <p>Use a disposable save.</p>
                <ActionButton onClick={()=>setTool(0)}>Cancel</ActionButton>
                <ActionButton disabled={!paused} onClick={()=>{trigger(group,"parkFill",siteKey,tool);setTool(0);}}>{tool>5?"Apply fence change":tool===5?"Reset Parks soil":"Apply soil fill"}</ActionButton>
            </ConfirmationBox>}
            {!report.includes("Pause the city") && report.startsWith(siteKey+"|") && <p role="status">{report.slice(siteKey.length+1)}</p>}
        </>}
        <ActionButton tooltip="Pause a closed site to redistribute existing cuts near isolated ends. Preserves waste volume and excludes recorded mounds." onClick={()=>setRepair(true)}>Smooth closed Hybrid or Inward bank</ActionButton>
        {repair && <ConfirmationBox className={styles.preGradeConfirmation} onCancel={()=>setRepair(false)}>
            <p>Pause first. This reshapes existing cut ends on the closed site and updates the Parks record. Keep a separate save before applying.</p>
            <ActionButton onClick={()=>setRepair(false)}>Cancel</ActionButton>
            <ActionButton onClick={()=>{setRepair(false);trigger(group,"repairHybridBank",siteKey);}}>Smooth bank</ActionButton>
        </ConfirmationBox>}
        <ActionButton disabled={!!blocker || progress > 0} tooltip={blocker || "Restore the first recorded terrain for this landfill after checking the site."}
            onClick={() => setConfirm(true)}>{progress > 0 ? "Resetting grade design…" : "Reset grade design"}</ActionButton>
        {!!blocker && progress === 0 && <p className={styles.feedback} role="status">{blocker}</p>}
        {progress > 0 && <ProgressGauge label={progress >= 95 ? "Applying original grade" : "Checking the reset footprint"}
            percent={progress} detail={`${progress}%`} />}
        {confirm && <ConfirmationBox className={styles.preGradeConfirmation} onCancel={() => setConfirm(false)}>
            <p>Restore the original grade and fence, remove added surfaces and clear approval. This works at any fill level and leaves the waste amount unchanged.</p>
            <ActionButton onClick={() => setConfirm(false)}>Cancel</ActionButton>
            <ActionButton disabled={!!blocker} tooltip={blocker || undefined} onClick={() => {
                trigger(group, "resetGradeDesign", siteKey);
                setConfirm(false);
            }}>Restore original grade</ActionButton>
        </ConfirmationBox>}
        {feedback && <p className={styles.feedback} role="status">{feedback}</p>}
    </>;
}
