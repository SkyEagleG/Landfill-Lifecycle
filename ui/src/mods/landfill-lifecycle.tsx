import {ParkDesigner,useParkLifecycle} from "./park-designer";
import React, { useEffect, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { bindValue, trigger, useValue } from "cs2/api";
import { setCustomizationLock, useCustomizationLock } from "./landfill-customization-lock";
import { FailureInfo, TooltipProvider, TooltipText } from "./landfill-tooltip";
import { keepOnScreen } from "./landfill-viewport";
import styles from "./landfill-lifecycle.module.scss";
import { LandfillHelp } from "./landfill-help";
import { ActionButton, Dropdown, ProgressGauge } from "./landfill-ui-controls";
import { ConversionEditor, ConversionGallery, conversionTemplateId, convertedLabel, useConversionWorkflow } from "./landfill-conversion";
import { fee, financial, materialPercent } from "./landfill-inputs";
import { useWindowDrag } from "./use-window-drag";
import { LandfillPlanning } from "./landfill-planning";
import { LandfillPreGrade, useCanEmptyLandfill, usePreGradeHold } from "./landfill-pre-grade";
import { LandfillMaintenance, showMaintenanceBinding } from "./landfill-maintenance";
import { LateOutwardStudy, GradingAbort, CappingGradePlan, DevelopmentGradeReset, LandfillPreparation, LandfillRegrading, PreparationCappingSummary, PreparationWorkTimers, gradingDraftBinding, gradingPlanApprovedBinding,
    playerOutwardWorkingBinding, preparationAllowsCoverBinding, PreparedCover } from "./landfill-preparation";
import { ConversionDemolition, ConversionRedesign } from "./landfill-conversion-changes";

function CappingFeedback({ message }: { message: string }) {
    const retryPrompt = "The engineers ran into a problem at the site";
    const retryQuestion = "Would you like to send them back to work?";
    const finalizing = "The engineers are finalizing the cap.";
    const retryPrefix = retryPrompt + " (";
    const retrySuffix = "). " + retryQuestion;
    const finalizingPrefix = finalizing + " (";
    let reason = "";
    let summary = message;

    if (message.startsWith(retryPrefix) && message.endsWith(retrySuffix)) {
        reason = message.slice(retryPrefix.length, -retrySuffix.length);
        summary = retryPrompt + ". " + retryQuestion;
    } else if (message.startsWith(finalizingPrefix) && message.endsWith(").")) {
        reason = message.slice(finalizingPrefix.length, -2);
        summary = finalizing;
    }

    if (reason.includes("temporary editing preview")) {
        summary = message.startsWith(retryPrefix)
            ? "Capping paused while an edit was still visible. Finish or cancel the edit, close the tool, then click Retry."
            : "Waiting for an edit to clear. Finish or cancel the edit and close the tool to continue.";
    }
    if (reason.includes("NetToolSystem")) {
        summary = message.startsWith(retryPrefix)
            ? "Capping paused for the network tool. Finish or cancel the edit, close the tool, then click Retry."
            : "Waiting for the network tool. Finish or cancel the edit and close the tool to continue.";
    }
    return <p className={styles.feedback} role="status">
        {summary}{reason && <>{" "}<FailureInfo reason={reason} /></>}
    </p>;
}
const GROUP = "landfillLifecycle";
const timedPreparationAvailableBinding = bindValue<boolean>(GROUP, "timedPreparationAvailable", false);
const editorEarthworkBinding = bindValue<boolean>(GROUP, "editorEarthwork", false);
const preparationAllowsDevelopmentCoverBinding = bindValue<boolean>(GROUP, "preparationAllowsDevelopmentCover", true);
const openBinding = bindValue<boolean>(GROUP, "isOpen", false);
const searchKeyBinding = bindValue<string>(GROUP, "searchKey", "");
const minimizedBinding = bindValue<boolean>(GROUP, "isMinimized", false);
const landfillBinding = bindValue<boolean>(GROUP, "isLandfill", false);
const liveStorage = bindValue<string>(GROUP, "liveStorage", "");
const abortRed = {backgroundColor:"#ae303c",borderColor:"#ff8991",color:"#fff"};
function StorageLights() {
    const [open,setOpen] = useState(false);
    const [used,total] = useValue(liveStorage).split("/").map(Number);
    const valid = total > 0 && used >= 0;
    const level = !valid ? -1 : used >= total ? 0 : used > 0 ? 1 : 2;
    const colors = ["#ff4343","#ffa12b","#ffffff"];
    const percent = valid ? Math.min(100,100*used/total) : 0;
    const state = ["Full","Partly full","Empty"][level] || "Check eligibility and fullness";
    return <div style={{display:"flex",flexDirection:"column",alignItems:"flex-end",marginTop:"4rem"}}>
        <ActionButton expanded={open} label={"Storage - "+state} tooltip={valid ? "Red means full, orange means partly full and white means empty. Click for capacity." : "Storage unavailable. Click to check eligibility and fullness."}
            appearance={{display:"flex",alignItems:"center",backgroundColor:"#21232a",color:"#fff"}}
            onClick={()=>{ if (!valid) trigger(GROUP,"testCap"); setOpen(!open); }}>
            {colors.map((color,i)=><span key={color} style={{width:"12rem",height:"12rem",borderRadius:"50%",
                marginRight:"5rem",backgroundColor:color,opacity:i===level?1:0.23}}/>)}
            {state}
        </ActionButton>
        {open && <div role="region" aria-label="Landfill capacity" style={{padding:"8rem",backgroundColor:"#28262a",color:"#fff",width:"258rem"}}>
            <div style={{display:"flex",justifyContent:"space-between",alignItems:"center"}}>
                <strong>{valid ? "Capacity "+(level===1 && percent<0.1 ? "<0.1" : Math.floor(percent*10)/10)+"%" : "Capacity"}</strong>
                <ActionButton onClick={()=>setOpen(false)}>Close</ActionButton>
            </div>
            {valid ? <>
                <div style={{display:"flex",padding:"3rem",border:"1rem solid #ddd",margin:"6rem 0"}}>
                    {Array.from({length:10},(_,i)=><div key={i} style={{flexGrow:1,flexBasis:0,height:"18rem",margin:"1rem",backgroundColor:"#515159"}}>
                        <div style={{height:"100%",width:Math.max(0,Math.min(100,percent*10-i*100))+"%",backgroundColor:colors[level]}}/>
                    </div>)}
                </div>
                <div>{[used,total].map(kg=>(kg/1000).toLocaleString(undefined,{maximumFractionDigits:3})).join(" / ")+" t"}</div>
            </> : <div>{state}</div>}
            <div>Red = full, orange = partly full, white = empty</div>
        </div>}
    </div>;
}
const eligibleBinding = bindValue<boolean>(GROUP, "canCap", false);
const eligibilityResultBinding = bindValue<string>(GROUP, "eligibilityResult", "");
const phaseActionResultBinding = bindValue<string>(GROUP, "phaseActionResult", "");
const cappingStatusBinding = bindValue<string>(GROUP, "cappingStatus", "");
const cappingAbortStatusBinding = bindValue<string>(GROUP, "cappingAbortStatus", "");
const cappingCoverProgressBinding = bindValue<string>(GROUP, "cappingCoverProgress", "");
const cappingGaugesBinding = bindValue<string>(GROUP, "cappingGauges", "");
const canPauseCappingBinding = bindValue<boolean>(GROUP, "canPauseCapping", false);
const cappingPausedBinding = bindValue<boolean>(GROUP, "cappingPaused", false);
const backgroundCoverBinding=bindValue<boolean>(GROUP,"backgroundCover",false);
const cappingEstimateBinding = bindValue<string>(GROUP, "cappingEstimate", "[20,48,40,24,36,20]");
const cappingSlotAvailableBinding = bindValue<boolean>(GROUP, "cappingSlotAvailable", false);
const integratedCappingBinding = bindValue<boolean>(GROUP, "integratedCapping", false);
const canRetryCappingBinding = bindValue<boolean>(GROUP, "canRetryCapping", false);
const cappingTerrainReviewBlockedBinding = bindValue<boolean>(GROUP, "cappingTerrainReviewBlocked", false);
const canCloseAreaToolAndRetryBinding = bindValue<boolean>(GROUP, "canCloseAreaToolAndRetry", false);
const canRecoverCappingBinding = bindValue<boolean>(GROUP, "canRecoverCapping", false);
const canAbortCappingBinding = bindValue<boolean>(GROUP, "canAbortCapping", false);
const statusBinding = bindValue<string>(GROUP, "selectedStatus", "No landfill selected");
const phaseBinding = bindValue<string>(GROUP, "selectedPhase", "Operating");
const displayStageBinding = bindValue<string>(GROUP, "displayStage", "Operating");
const idBinding = bindValue<number>(GROUP, "selectedId", -1);
const selectedLandfillKeyBinding = bindValue<string>(GROUP, "selectedLandfillKey", "");
const loadRevisionBinding = bindValue<number>(GROUP, "loadRevision", 0);
const totalBinding = bindValue<number>(GROUP, "total", 0);
const operatingBinding = bindValue<number>(GROUP, "operating", 0);
const cappingBinding = bindValue<number>(GROUP, "capping", 0);
const closedBinding = bindValue<number>(GROUP, "closed", 0);
const preCappingBinding = bindValue<number>(GROUP, "preCapping", 0);
const preConversionBinding = bindValue<number>(GROUP, "preConversion", 0);
const convertingBinding = bindValue<number>(GROUP, "converting", 0);
const convertedBinding = bindValue<number>(GROUP, "converted", 0);
const reserveConvertedBinding = bindValue<number>(GROUP, "reserveConverted", 0);
const meadowConvertedBinding = bindValue<number>(GROUP, "meadowConverted", 0);
const solarConvertedBinding = bindValue<number>(GROUP, "solarConverted", 0);
const inactiveCountBinding = bindValue<number>(GROUP, "inactiveCount", 0);
const fullCountBinding = bindValue<number>(GROUP, "fullCount", 0);
const preGradeCountBinding = bindValue<number>(GROUP, "preGradeCount", 0);
const engineeringCountBinding = bindValue<number>(GROUP, "engineeringCount", 0);
const selectedInactiveBinding = bindValue<number>(GROUP, "selectedInactive", 0);
const registryBinding = bindValue<string>(GROUP, "registry", "[]");
const cappingInputsBinding = bindValue<number>(GROUP, "cappingInputs", 3);
const buildingBinding = bindValue<boolean>(GROUP, "hasSelectedBuilding", false);
const unreadBinding = bindValue<number>(GROUP, "unreadNotifications", 0);
const autoClearBinding = bindValue<boolean>(GROUP, "autoClearNotices", false);
const jumpFeedbackBinding = bindValue<string>(GROUP, "jumpFeedback", "");
const noticesBinding = bindValue<string>(GROUP, "notifications", "[]");
const shortcutBinding = bindValue<string>(GROUP, "tabShortcut", "");
const topLauncherBinding = bindValue<boolean>(GROUP, "showTopLauncher", false);
const unifiedLauncherBinding = bindValue<boolean>(GROUP, "showUnifiedLauncher", false);
const developmentBinding = bindValue<boolean>(GROUP, "showDevelopmentTab", false);
const developmentPropResultBinding = bindValue<string>(GROUP, "developmentPropResult", "");
const launcherBinding = bindValue<boolean>(GROUP, "showLauncher", true);
const selectedCardBinding = bindValue<boolean>(GROUP, "showSelectedCard", true);
const compactBinding = bindValue<boolean>(GROUP, "compactWindow", false);
const showRegistryBinding = bindValue<boolean>(GROUP, "showRegistry", true);
const allowResetBinding = bindValue<boolean>(GROUP, "allowDevReset", true);
const gradingReadyForCappingBinding = bindValue<boolean>(GROUP, "gradingReadyForCapping", false);
const SURFACE_GROUP = "landfillSurfaceTest";
const surfaceStatusBinding = bindValue<string>(SURFACE_GROUP, "status", "Surface test backend not available");
const surfaceBusyBinding = bindValue<boolean>(SURFACE_GROUP, "busy", true);
const tileOverrideBinding = bindValue<boolean>(SURFACE_GROUP, "tileOverride", false);
const networkSiteBinding=bindValue<number>(GROUP,"networkSite",-1);
const networkBinding=bindValue<boolean>(GROUP,"networkEnabled",false);
const parkControlBinding=bindValue<string>(GROUP,"parkControls","");
const parkNoteBinding=bindValue<string>(GROUP,"parkControlNote","");
const areaPlacementOverrideBinding = bindValue<boolean>(SURFACE_GROUP, "areaPlacementOverride", false);
const selectionOverrideBinding = bindValue<boolean>(SURFACE_GROUP, "selectionOverride", false);
const placementConflictBinding = bindValue<string>(SURFACE_GROUP, "placementConflict", "");
const canRemoveConflictsBinding = bindValue<boolean>(SURFACE_GROUP, "canRemoveConflicts", false);
const stageStatusBinding = bindValue<string>(SURFACE_GROUP, "stageStatus", "No staged cover running.");
const materialsBinding = bindValue<string>(SURFACE_GROUP, "materials", "");
const cappingPropDecisionBinding = bindValue<string>(GROUP, "cappingPropDecision", "");
const stageActiveBinding = bindValue<boolean>(SURFACE_GROUP, "stageActive", false);
const selectedStageActiveBinding = bindValue<boolean>(SURFACE_GROUP, "selectedStageActive", false);
const stagePausedBinding = bindValue<boolean>(SURFACE_GROUP, "stagePaused", false);
const canPauseSwapBinding = bindValue<boolean>(SURFACE_GROUP, "canPauseSwap", false);
const canContinueSwapBinding = bindValue<boolean>(SURFACE_GROUP, "canContinueSwap", false);
const canContinueStageStartBinding = bindValue<boolean>(SURFACE_GROUP, "canContinueStageStart", false);
const canUseStandaloneCoverBinding = bindValue<boolean>(SURFACE_GROUP, "canUseStandaloneCover", true);

const fullAlertAppearance = {
    backgroundColor: "#f68f92", color: "#2b0d13", borderColor: "#ffd1d2", boxShadow: "0 0 11px #f75a62",
};
const inactiveAlertAppearance = {
    backgroundColor: "#ffdc55", color: "#332708", borderColor: "#fff2b3", boxShadow: "0 0 8px #e4b334",
};
const splitAlertAppearance = {
    ...inactiveAlertAppearance, backgroundImage: "linear-gradient(90deg, #ffdc55 50%, #f68f92 50%)",
};
const closedOverviewAppearance = { backgroundColor: "#a9dfb0", color: "#162d1b", borderColor: "#d9f3dd" };
const inactiveLandfillText = (count: number) => `${count} inactive landfill${count === 1 ? "" : "s"}`;
const fullLandfillText = (count: number) => `${count} operating landfill${count === 1 ? " is" : "s are"} full`;
const launcherStatusClass = (inactive: number, full: number) => inactive > 0
    ? (full > 0 ? styles.splitLauncher : styles.inactiveLauncher)
    : (full > 0 ? styles.fullLauncher : "");
const launcherStatusText = (inactive: number, full: number) =>
    [inactive > 0 ? inactiveLandfillText(inactive) : "", full > 0 ? fullLandfillText(full) : ""].filter(Boolean).join(". ");
const launcherAppearance = {
    width: 38, height: 38, padding: 0, borderRadius: 19, backgroundColor: "#111111", borderColor: "#777777",
};
function TrashIcon() {
    return <span className={styles.trashIcon} aria-hidden="true">
        <span className={styles.trashHandle} />
        <span className={styles.trashLid} />
        <span className={styles.trashBody} />
    </span>;
}

export type NativeToolButton = React.ComponentType<{
    src: string; tooltip: React.ReactNode; uiTag: string; selected?: boolean;
    className?: string; onSelect: () => void; disabled?: boolean;
}>;
export type NativeLandfillToolbar = { selectedInfoPanel?: string; tabBar?: string };

function LandfillMenuIcon({tip,locked,active=false,split,onClick}: {
    tip:string; locked:boolean; active?:boolean; split:boolean; onClick:()=>void;
}) {
    const [hover, setHover]=useState(false);
    return <TooltipProvider><TooltipText tip={tip}>
        <button type="button" aria-label={tip} aria-pressed={active} disabled={locked}
            onMouseEnter={()=>setHover(true)} onMouseLeave={()=>setHover(false)} onClick={onClick}
            style={{display:"flex",alignItems:"center",justifyContent:"center",padding:0,width:"42px",height:"42px",
                borderRadius:"6px",borderWidth:0,opacity:locked?.55:1,
                backgroundColor:hover?"#83d9ff":"#47bff1",
                backgroundImage:split?"linear-gradient(90deg, #ffdc55 50%, #f68f92 50%)":"none",
                boxShadow:active?"inset 0 0 0 2px #ffffff":"none"}}>
            <svg viewBox="0 0 24 24" width="26" height="26" style={{width:"26px",height:"26px",pointerEvents:"none"}} aria-hidden="true">
                <path fill={split?"#332708":"#ffffff"} d="M9 2h6l1 2h5v3H3V4h5zM5 9h14l-1 12H6zM9 11v8h2v-8zM13 11v8h2v-8z" fillRule="evenodd"/>
            </svg>
        </button>
    </TooltipText></TooltipProvider>;
}

export function TopLandfillLauncher() {
    const visible = useValue(topLauncherBinding);
    const locked = useCustomizationLock();
    const unread = useValue(unreadBinding);
    const open = useValue(openBinding);
    const minimized = useValue(minimizedBinding);
    const inactive = useValue(inactiveCountBinding);
    const full = useValue(fullCountBinding);
    if (!visible) return null;
    const toggle = () => { if (!locked) trigger(GROUP, "toggle"); };
    const status = launcherStatusText(inactive, full);
    const tooltip = status ? `${status}. Open Landfill Lifecycle.` : "Open Landfill Lifecycle";
    return <div className={`${styles.topLauncherSlot} ${launcherStatusClass(inactive, full)}`}>
        <LandfillMenuIcon tip={tooltip} locked={locked} active={open && !minimized} split={inactive>0 && full>0} onClick={toggle}/>
        {unread > 0 && <span className={styles.topLauncherUnread}>{unread}</span>}
    </div>;
}

export function UnifiedLandfillLauncher() {
    const visible = useValue(unifiedLauncherBinding);
    const locked = useCustomizationLock();
    const unread = useValue(unreadBinding);
    const inactive = useValue(inactiveCountBinding);
    const full = useValue(fullCountBinding);
    if (!visible) return null;
    const status = launcherStatusText(inactive, full);
    const tip = ["Open Landfill Lifecycle",status,unread > 0 ? `${unread} unread` : ""].filter(Boolean).join(" - ");
    return <div className={`${styles.topLauncherSlot} ${launcherStatusClass(inactive,full)}`}>
        <LandfillMenuIcon tip={tip} locked={locked} split={inactive>0 && full>0} onClick={()=>{if(!locked) trigger(GROUP,"toggle");}} />
    </div>;
}

function useSelectedLandfillToolbar(visible: boolean, theme?: NativeLandfillToolbar) {
    const [target, setTarget] = useState<HTMLElement | null>(null);
    const [cardPosition, setCardPosition] = useState<{ left: number; top: number }>();
    useEffect(() => {
        if (!visible) { setTarget(null); setCardPosition(undefined); return; }
        const update = () => {
            const panel = theme?.selectedInfoPanel
                ? document.getElementsByClassName(theme.selectedInfoPanel)[0]
                : document.querySelector('[class*="selected-info-panel_"]');
            const row = (theme?.tabBar ? panel?.getElementsByClassName(theme.tabBar)[0] :
                panel?.querySelector('[class*="tab-bar_"]')) as HTMLElement | undefined;
            const bounds = row?.getBoundingClientRect();
            setTarget(bounds && bounds.width > 0 && bounds.height > 0 ? row ?? null : null);
            const panelBounds = panel?.getBoundingClientRect();
            if (!panelBounds || panelBounds.width <= 0 || panelBounds.height <= 0) {
                setCardPosition(undefined);
                return;
            }
            const width = Math.min(290, window.innerWidth - 36);
            const right = panelBounds.right + 10;
            const preferred = right + width <= window.innerWidth - 8 ? right : panelBounds.left - width - 10;
            const next = keepOnScreen(preferred, panelBounds.top, width, 210);
            setCardPosition(previous => previous?.left === next.x && previous.top === next.y
                ? previous : { left: next.x, top: next.y });
        };
        update();
        const poll = setInterval(update, 250);
        return () => clearInterval(poll);
    }, [visible, theme]);
    return { target, cardPosition };
}

const launcherFullAppearance = {
    ...launcherAppearance, backgroundColor: "#c52433", borderColor: "#ffc2c5", boxShadow: "0 0 13px #f0414c",
};

const sectionTips = {
    overview: "See operating, full, inactive, and converted landfills across the city.",
    landfills: "Browse the city's detected landfills and their current stages.",
    management: "Manage the selected landfill through its lifecycle.",
    "landfill planning": "Estimate storage for a new landfill from the city's measured garbage production.",
};
type Section = keyof typeof sectionTips;
type Tab = Section | "notifications" | "maintenance";
const sections = Object.keys(sectionTips) as Section[];

function useChirperPosition(visible: boolean) {
    const [position, setPosition] = useState<{ top: number; left: number }>();
    useEffect(() => {
        if (!visible) return;
        const update = () => {
            const anchor = document.querySelector('[class*="chirperPopupAnchor"]');
            const box = anchor?.getBoundingClientRect();
            const nativeAnchor = box && box.height > 0 && box.width > 0;
            const x = nativeAnchor ? box.left - 35 : window.innerWidth - 45;
            const y = nativeAnchor ? Math.max(box.bottom + 58, window.innerHeight * 0.55) : window.innerHeight * 0.585;
            // Include the maximum three-character badge width in the measured launcher footprint.
            const bounded = keepOnScreen(x - 34, y - 5, 72, 43);
            const next = { top: bounded.y + 5, left: bounded.x + 34 };
            setPosition(previous => previous?.top === next.top && previous.left === next.left ? previous : next);
        };
        update();
        // The native toolbar can be rebuilt or resized when a playset or overlay changes.
        const poll = setInterval(update, 1000);
        window.addEventListener("resize", update);
        return () => { clearInterval(poll); window.removeEventListener("resize", update); };
    }, [visible]);
    return position;
}

type Notice = [number, number, number?, string?];
const engineeringBlockedNotice = 20;
const noticeText: [string, string][] = [
    ["Capping complete", "The landfill is Closed and eligible for Post-closure conversion."],
    ["Material delivery blocked", "Turn on the landfill or restore its road connection to resume conversion deliveries."],
    ["Landfill full", "This landfill has reached storage capacity and can be checked for Pre-capping."],
    ["Pre-capping started", "Site preparation and any required deliveries are underway."],
    ["Pre-capping complete", "The landfill has entered the capping phase."],
    ["Pre-conversion started", "Conversion is waiting for the first material delivery."],
    ["Conversion started", "Preparation is complete. Deliveries or construction are underway."],
    ["Conversion complete", "The selected conversion is ready to review in Management."],
    ["Redevelopment started", "The existing configuration is being removed before the rebuild."],
    ["Redevelopment complete", "The updated conversion options are in place."],
    ["Rezoning requested", "Demolition is waiting for city council approval."],
    ["Rezoning approved", "Approval is complete and demolition has started."],
    ["Demolition complete", "The replacement conversion has started."],
    ["Returned to Closed", "The landfill can be converted again using its saved template."],
    ["Demolition aborted", "The rezoning request was withdrawn and the existing conversion retained."],
    ["Landfill prop decision timed out", "Unapproved placeholders stay. Verified modded waste props are cleared when the first cover is placed."],
    ["Capping paused for a prop decision", "Open the landfill’s Capping tab to choose what to keep. You have two real-time minutes."],
    ["20 seconds left for the landfill prop decision", "Capping is still paused. Open the Capping tab before the default choice takes effect."],
    ["Landfill prop decision timed out", "Missing-prefab placeholders were kept. Capping can continue."],
    ["Landfill prop decision timed out", "Verified modded waste props will be removed when the first cover is placed."],
    ["Engineers could not finalize the build", "Review the site or approved plan, then retry."],
    ["Recommended grading plan ready", "Open Management and review or confirm the saved grading plan."],
];

function parseNotices(raw: string): Notice[] {
    try {
        const value = JSON.parse(raw);
        return Array.isArray(value) ? value : [];
    } catch { return []; }
}

function Notifications({ notices, autoClear, revision }: { notices: Notice[]; autoClear: boolean; revision: number }) {
    const jumpFeedback = useValue(jumpFeedbackBinding);
    return <>
        <h3>Notifications</h3>
        <div className={styles.buttonRow}>
            <ActionButton disabled={notices.length === 0} tooltip="Remove all notices and reset the unread badge."
                onClick={() => trigger(GROUP, "clearNotifications")}>Clear notifications</ActionButton>
            <ActionButton toggle={autoClear} tooltip="Automatically remove each notice after five minutes of simulation time."
                onClick={() => trigger(GROUP, "setNoticeAutoClear", !autoClear)}>
                Auto-clear · {autoClear ? "On" : "Off"}
            </ActionButton>
        </div>
        <p className={styles.note}>Auto-clear removes notices after 5 simulated minutes.</p>
        {notices.length === 0 && <p>No landfill notifications yet.</p>}
        {jumpFeedback && <p className={styles.feedback} role="status">{jumpFeedback}</p>}
        <ul className={styles.noticeList}>
            {notices.map(([id, type, version, detail], index) => {
                const message = noticeText[type];
                if (!message) return null;
                const retry = type === engineeringBlockedNotice && version !== undefined;
                const key = `${revision}/${id}:${version}`;
                return <li key={index} className={type === 1 || type === 2 || retry ? styles.noticeWarning : undefined}>
                    <div className={styles.noticeHeading}>
                        <strong>Landfill {id} · {message[0]}</strong>
                        {version !== undefined && <ActionButton className={styles.noticeJump} label={`Jump to landfill ${id}`}
                            tooltip="Move the camera to the landfill that sent this notice."
                            onClick={() => trigger(GROUP, "jumpToNoticeLandfill", key)}>
                            Jump to landfill
                        </ActionButton>}
                    </div>
                    <p>{detail ? decodeURIComponent(detail) : message[1]}</p>
                    {retry && <ActionButton className={styles.noticeJump} tooltip="Recheck this landfill’s current approved plan or closure."
                        onClick={() => trigger(GROUP, "retryEngineeringNotice", key)}>Retry</ActionButton>}
                </li>;
            })}
        </ul>
    </>;
}
type ManagementStage = "Pre-capping" | "Capping" | "Post-closure" | "Conversion";
const managementStages: ManagementStage[] = ["Pre-capping", "Capping", "Post-closure", "Conversion"];
const coverLayers = [
    { name: "Compacted clay", multiplier: 0.20, unit: "m³", detail: "Compacted clay · 20 cm" },
    { name: "Geomembrane", multiplier: 1, unit: "m²", detail: "HDPE sheet · 3 mm" },
    { name: "Drainage aggregate", multiplier: 0.15, unit: "m³", detail: "Drainage aggregate · 15 cm" },
    { name: "Protective soil", multiplier: 0.25, unit: "m³", detail: "Planting soil · 25 cm" },
    { name: "Established vegetation", multiplier: 1, unit: "m²", detail: "Grass cover area" },
];
const legacyCoverLayers = [coverLayers[0], coverLayers[2], coverLayers[1], coverLayers[3], coverLayers[4]];
type LandfillEntry = { id: number; version?: number; phase: string; template?: number; inactive?: number; preGrade?: boolean; full: boolean | null };
type CappingGauges = { completed: number; delivered: number; total: number; left: number; timer: string; staged: boolean;
    minimum: number; waiting: boolean; ordering: number; materialsOrdered: boolean; legacy: boolean };

function readCappingGauges(raw: string): CappingGauges | undefined {
    try {
        const [completed, delivered, total, left, timer, staged, minimum, waiting, ordering, , materialsOrdered, legacy] = JSON.parse(raw);
        if ([completed, delivered, total, left].every(Number.isFinite) && total > 0 && typeof timer === "string")
            return { completed, delivered, total, left, timer, staged: staged === 1,
                minimum: Number.isFinite(minimum) ? minimum : 0, waiting: waiting === 1,
                ordering: Number.isFinite(ordering) ? ordering : 0,
                materialsOrdered: materialsOrdered === 1, legacy: legacy === 1 };
    } catch { return; }
}

function readCappingEstimate(raw: string): number[] {
    try {
        const times = JSON.parse(raw);
        if (Array.isArray(times) && times.length === 6 && times.every(value => Number.isFinite(value) && value > 0)) return times;
    } catch { /* Wait for the next game publication. */ }
    return [20, 48, 40, 24, 36, 20];
}

function CoverMaterials({ raw, inputs, progress = "", gauges, live = false, paused = false }: {
    raw: string; inputs: number; progress?: string; gauges?: CappingGauges; live?: boolean; paused?: boolean;
}) {
    const percent = materialPercent(inputs);
    if (live && !gauges) return <p>{inputs === 0 ? "No inputs required at this difficulty." : "Material deliveries are pending."}</p>;
    if (!raw) return inputs === 0 ? <p>No inputs required at this difficulty.</p> :
        <p>Calculate materials to estimate cover quantities.</p>;
    let area: number, nativeArea: number;
    let prepared: PreparedCover | undefined;
    try {
        const parsed = JSON.parse(raw);
        area = parsed.area;
        if (!Number.isFinite(area) || area <= 0) return <p>Material estimate unavailable.</p>;
        nativeArea = Number.isFinite(parsed.nativeArea) ? parsed.nativeArea : area;
        const candidate = parsed.preparation as PreparedCover | undefined;
        if (candidate && [candidate.revision, candidate.design, candidate.creditedArea, candidate.orderArea,
            candidate.reworkEstimate].every(Number.isFinite)) prepared = candidate;
    } catch {
        return <p>{raw}</p>;
    }
    const single = gauges ? !gauges.staged : progress.startsWith("single");
    const handoff = !live && prepared && <PreparationCappingSummary quote={prepared}
        topsoilDepth={single ? 0.12 : 0.25} materialFraction={percent / 100} />;
    if (inputs === 0) return <>{handoff}<p>No inputs required at this difficulty.</p></>;
    if (inputs === financial) return <>{handoff}<dl className={styles.detailsList}>
        <dt>{live ? "Capping fee paid" : gauges ? "Capping fee estimate" : "Staged capping fee"}</dt><dd>{fee(nativeArea, single ? 2 : 4)}</dd>
        {!live && !gauges && <><dt>Single-stage capping fee</dt><dd>{fee(nativeArea, 2)}</dd></>}
    </dl></>;

    const layers = single ? [{ name: "Grass cover", multiplier: 0.12, unit: "m³", detail: "Topsoil · 12 cm" }] : gauges?.legacy ? legacyCoverLayers : coverLayers;
    const amount = (value: number) => (Math.round(value * 10) / 10).toLocaleString();
    return <>
        {handoff}
        {live && gauges ? layers.map((layer, index) => {
            const delivered = index < gauges.completed ? 100 : index === gauges.completed ? gauges.delivered : 0;
            const quantity = area * layer.multiplier * (layer.unit === "m³" ? percent / 100 : 1);
            const credited = prepared && (layer.unit === "m³" || layer.name === "Geomembrane")
                ? Math.min(quantity, prepared.creditedArea * layer.multiplier * (layer.unit === "m³" ? percent / 100 : 1)) : 0;
            const onSite = credited + (quantity - credited) * delivered / 100;
            const minimum = credited + (quantity - credited) * gauges.minimum / 100;
            const active = index === gauges.completed;
            const minimumStatus = active && gauges.minimum > 0
                ? gauges.ordering > 0 ? `${Math.ceil(gauges.ordering / 60)} simulated s to minimum${paused ? " · Paused" : ""}`
                    : gauges.waiting ? "Minimum delivered" : delivered < 100 ? "Deliveries continue" : "Delivery complete"
                : undefined;
            return <ProgressGauge key={layer.name} label={layer.name} percent={quantity > 0 ? 100 * onSite / quantity : 100}
                threshold={gauges.minimum > 0 && quantity > 0 && minimum < quantity ? {
                    percent: 100 * minimum / quantity, label: `Minimum · ${amount(minimum)} ${layer.unit}`, status: minimumStatus,
                } : undefined}
                detail={`${amount(onSite)} / ${amount(quantity)} ${layer.unit}`} />;
        }) : <dl className={styles.detailsList}>
            <dt>Projected area</dt><dd>{amount(area)} m²</dd>
            {layers.map(layer => <React.Fragment key={layer.name}>
                <dt><TooltipText tip={layer.detail}>{layer.name}</TooltipText></dt>
                <dd>{amount(area * layer.multiplier * (layer.unit === "m³" ? percent / 100 : 1))} {layer.unit}</dd>
            </React.Fragment>)}
        </dl>}
        {live && progress && progress !== "planned" && progress !== "single-planned" &&
            <p>Current cover · {progress === "single" ? "Grass" : progress}</p>}
    </>;
}

function CappingStageReadouts({ showTimer, paused, materials, inputs, progress }: {
    showTimer: boolean; paused: boolean; materials: string; inputs: number; progress: string;
}) {
    const gauges = readCappingGauges(useValue(cappingGaugesBinding));
    return <>
        {!gauges?.materialsOrdered && <Dropdown label="Estimated materials">
            <CoverMaterials raw={materials} inputs={inputs} progress={progress} gauges={gauges} />
        </Dropdown>}
        {gauges?.materialsOrdered && <Dropdown label="Live material deliveries" defaultOpen>
            <CoverMaterials raw={materials} inputs={inputs} progress={progress} gauges={gauges} live paused={paused} />
        </Dropdown>}
        {showTimer && <Dropdown label="Live application timer" defaultOpen>
                {gauges ? <ProgressGauge label={gauges.timer}
                    percent={100 * (gauges.total - gauges.left) / gauges.total}
                    detail={gauges.waiting ? `Starts at ${gauges.minimum}% delivery${paused ? " · Paused" : ""}` :
                        !gauges.left && gauges.delivered < 100 ? "Waiting for remaining deliveries" :
                        `${Math.ceil(gauges.left / 60)} simulated s left${paused ? " · Paused" : ""}`} /> :
                    <p>Waiting for the next cover stage.</p>}
        </Dropdown>}
    </>;
}

function parseRegistry(raw: string): LandfillEntry[] {
    try {
        const value: unknown = JSON.parse(raw);
        if (!Array.isArray(value)) return [];
        return value.filter((entry): entry is LandfillEntry => entry !== null &&
            typeof entry === "object" && typeof entry.id === "number" &&
            typeof entry.phase === "string" && (typeof entry.full === "boolean" || entry.full === null));
    } catch { return []; }
}
const phaseLabels: Record<string, string> = { Operating: "Operational", PreCapping: "Pre-capping", PreConversion: "Pre-conversion" };
const displayPhase = (phase: string, template?: number) => phase === "Converted"
    ? convertedLabel(conversionTemplateId(template ?? 0)) : phaseLabels[phase] ?? phase;
const preGradeHelp = "Landfills held at capacity in Pre-grade mode";
const registryPhase = (entry: LandfillEntry) => entry.preGrade
    ? entry.phase === "Operating" ? "Pre-grade mode" : `${displayPhase(entry.phase, entry.template)} · Pre-grade mode`
    : displayPhase(entry.phase, entry.template);
const phaseHelp = (phase: string) => phase === "Operating"
    ? "Operational means the landfill has not entered the lifecycle closure process. Its ordinary on/off switch is independent."
    : phase === "PreCapping" || phase === "PreConversion" ? "Waiting for the first simulated material delivery."
    : phase === "Capping" ? "The cover sequence is underway."
    : phase === "Converting" ? "This site is receiving materials or running the conversion timer."
    : phase === "Converted" ? "Completed conversions include built parks on closed landfills."
    : "The landfill is marked Closed. Its ordinary waste services can still run.";
const inactiveText = (flags = 0) => {
    if (flags === 3) return "Inactive · switched off and missing road";
    if (flags & 1) return "Inactive · switched off";
    if (flags & 2) return "Inactive · missing road connection";
    return "";
};

export const LandfillLifecycleUI = ({ ToolButton, selectedToolbar }: {
    ToolButton?: NativeToolButton; selectedToolbar?: NativeLandfillToolbar;
}) => {
    const isOpen = useValue(openBinding);
    const isMinimized = useValue(minimizedBinding);
    const isLandfill = useValue(landfillBinding);
    const canCap = useValue(eligibleBinding);
    const eligibilityResult = useValue(eligibilityResultBinding);
    const selectedStatus = useValue(statusBinding);
    const selectedPhase = useValue(phaseBinding);
    const displayStage = useValue(displayStageBinding);
    const selectedId = useValue(idBinding);
    const selectedLandfillKey = useValue(selectedLandfillKeyBinding);
    const searchKey = useValue(searchKeyBinding);
    const backgroundSearch = !!searchKey && !selectedLandfillKey;
    const loadRevision = useValue(loadRevisionBinding);
    const total = useValue(totalBinding);
    const operating = useValue(operatingBinding);
    const capping = useValue(cappingBinding);
    const closed = useValue(closedBinding);
    const preCapping = useValue(preCappingBinding);
    const preConversion = useValue(preConversionBinding);
    const converting = useValue(convertingBinding);
    const converted = useValue(convertedBinding);
    const reserveConverted = useValue(reserveConvertedBinding);
    const meadowConverted = useValue(meadowConvertedBinding);
    const solarConverted = useValue(solarConvertedBinding);
    const inactiveCount = useValue(inactiveCountBinding);
    const fullCount = useValue(fullCountBinding);
    const preGradeCount = useValue(preGradeCountBinding);
    const engineeringCount = useValue(engineeringCountBinding);
    const inactiveAlert = inactiveCount > 0 ? inactiveLandfillText(inactiveCount) : "";
    const launcherAlert = inactiveCount > 0 ? (fullCount > 0 ? splitAlertAppearance : inactiveAlertAppearance)
        : fullCount > 0 ? fullAlertAppearance : undefined;
    const overviewAlert = launcherAlert ?? (closed > 0 ? closedOverviewAppearance : undefined);
    const launcherAlerts = launcherStatusText(inactiveCount, fullCount);
    const selectedInactive = inactiveText(useValue(selectedInactiveBinding));
    const registryJson = useValue(registryBinding);
    const showLauncher = useValue(launcherBinding);
    const hasSelectedBuilding = useValue(buildingBinding);
    const unread = useValue(unreadBinding);
    const notices = parseNotices(useValue(noticesBinding));
    const autoClearNotices = useValue(autoClearBinding);
    const shortcut = useValue(shortcutBinding);
    const launcherPosition = useChirperPosition(showLauncher);
    const showSelectedCard = useValue(selectedCardBinding);
    const compactWindow = useValue(compactBinding);
    const showRegistry = useValue(showRegistryBinding);
    const allowDevReset = useValue(allowResetBinding);
    const surfaceStatus = useValue(surfaceStatusBinding);
    const surfaceBusy = useValue(surfaceBusyBinding);
    const tileOverride = useValue(tileOverrideBinding);
    const networkSite=useValue(networkSiteBinding),network=useValue(networkBinding),parkControls=useValue(parkControlBinding),parkMessage=useValue(parkNoteBinding);
    const [undoKey,setUndoKey]=useState("");
    useEffect(()=>setUndoKey(""),[selectedLandfillKey,parkControls]);
    const areaPlacementOverride = useValue(areaPlacementOverrideBinding);
    const selectionOverride = useValue(selectionOverrideBinding);
    const placementConflict = useValue(placementConflictBinding);
    const canRemoveConflicts = useValue(canRemoveConflictsBinding);
    const stageStatus = useValue(stageStatusBinding);
    const materials = useValue(materialsBinding);
    const cappingPropDecision = useValue(cappingPropDecisionBinding);
    const [propSeconds, missingProps, moddedProps] = cappingPropDecision
        ? cappingPropDecision.slice(1, -1).split(",").map(Number) : [0, 0, 0];
    const stageActive = useValue(stageActiveBinding);
    const selectedStageActive = useValue(selectedStageActiveBinding);
    const stagePaused = useValue(stagePausedBinding);
    const canPauseSwap = useValue(canPauseSwapBinding);
    const canContinueSwap = useValue(canContinueSwapBinding);
    const canContinueStageStart = useValue(canContinueStageStartBinding);
    const canUseStandaloneCover = useValue(canUseStandaloneCoverBinding);
    const cappingStatus = useValue(cappingStatusBinding);
    const cappingAbortStatus = useValue(cappingAbortStatusBinding);
    const cappingCoverProgress = useValue(cappingCoverProgressBinding);
    const canPauseCapping = useValue(canPauseCappingBinding);
    const cappingPaused = useValue(cappingPausedBinding);
    const cappingInputs = useValue(cappingInputsBinding);
    const cappingEstimate = readCappingEstimate(useValue(cappingEstimateBinding));
    const legacyCapping = readCappingGauges(useValue(cappingGaugesBinding))?.legacy;
    const backgroundCover=useValue(backgroundCoverBinding);
    const normalSeconds=cappingEstimate.reduce((sum,time)=>sum+time,0);
    const cappingSlotAvailable = useValue(cappingSlotAvailableBinding);
    const integratedCapping = useValue(integratedCappingBinding);
    const canAbortCapping = useValue(canAbortCappingBinding);
    const canRetryCapping = useValue(canRetryCappingBinding);
    const cappingTerrainReviewBlocked = useValue(cappingTerrainReviewBlockedBinding);
    const canCloseAreaToolAndRetry = useValue(canCloseAreaToolAndRetryBinding);
    const canRecoverCapping = useValue(canRecoverCappingBinding);
    const [cardMode, setCardMode] = useState<"closed" | "open" | "minimized">("closed");
    const heldForGrading = usePreGradeHold();
    const { target: cardToolbar, cardPosition } = useSelectedLandfillToolbar((showSelectedCard || heldForGrading) && isLandfill, selectedToolbar);
    const nativePanel = cardToolbar?.closest(selectedToolbar?.selectedInfoPanel ? "." + selectedToolbar.selectedInfoPanel : '[class*="selected-info-panel_"]');
    const showMaintenance = useValue(showMaintenanceBinding);
    const canEmptyLandfill = useCanEmptyLandfill() && isLandfill;
    const showDevelopment = useValue(developmentBinding);
    const showMaintenanceTab = showMaintenance || showDevelopment || isLandfill;
    const developmentPropResult = useValue(developmentPropResultBinding);
    useEffect(() => setCardMode("closed"), [selectedLandfillKey, isLandfill]);
    const [tab, setTab] = useState<Tab>("overview");
    const [preparationHost, setPreparationHost] = useState<HTMLDivElement | null>(null);
    useEffect(() => {
        if (tab === "maintenance" && !showMaintenanceTab) setTab("overview");
    }, [tab, showMaintenanceTab]);
    const [managementStage, setManagementStage] = useState<ManagementStage>("Pre-capping");
    const gradingInProgress = useValue(playerOutwardWorkingBinding);
    const lastPhaseAction = useValue(phaseActionResultBinding);
    // Start responses are snapshots. The live capping binding owns order progress.
    const phaseActionResult = lastPhaseAction.startsWith("Ordering materials for ") ? "" : lastPhaseAction;
    const [expandedIds, setExpandedIds] = useState<number[]>([]);
    const managementWindow = useWindowDrag({
        x: Math.max(16, Math.floor(window.innerWidth * 0.12)),
        y: Math.max(22, Math.floor(window.innerHeight * 0.14)),
    });
    const conversion = useConversionWorkflow(selectedLandfillKey, selectedId, loadRevision);
    const [parkOpen,setParkOpen]=useState(false);
    useEffect(()=>setParkOpen(false),[selectedLandfillKey,loadRevision,selectedPhase,!!conversion.site.run]);
    const conversionOpen = parkOpen || conversion.editor !== null;
    useLayoutEffect(() => { setCustomizationLock(conversionOpen); }, [conversionOpen]);
    useLayoutEffect(() => () => setCustomizationLock(false), []);
    const parkState=useParkLifecycle(selectedLandfillKey);
    const completedPark=!!(parkState?.complete||parkState?.rebuilding);
    const convertedAvailable = completedPark||conversion.site.run?.step === 4;
    const conversionReady = conversion.site.ready;
    const previousSelection = useRef({ key: "", phase: "", ready: false, converted: false });
    const selectedStageLabel = displayStage === "Converted" ? convertedLabel(conversion.site.plan?.template)
        : displayPhase(displayStage);
    const selectedSummary = [selectedPhase === "Operating" ? selectedStatus : "", selectedStageLabel, selectedInactive]
        .filter(Boolean).join(" · ");

    useLayoutEffect(() => {
        const previous = previousSelection.current;
        previousSelection.current = { key: selectedLandfillKey, phase: selectedPhase, ready: conversionReady, converted: convertedAvailable };
        if (gradingInProgress) {
            setManagementStage("Pre-capping");
            return;
        }
        if (previous.converted && !convertedAvailable && selectedPhase === "Closed") {setManagementStage("Post-closure");return;}
        if (convertedAvailable && !previous.converted) {
            setManagementStage("Conversion");
            return;
        }
        // The selected site's saved conversion can arrive one binding update after the selection key.
        if (previous.key === selectedLandfillKey && previous.phase === selectedPhase && (previous.ready || !conversionReady)) return;
        setManagementStage(convertedAvailable ? "Conversion" : selectedPhase === "Closed" ? "Post-closure"
            : selectedPhase === "Capping" ? "Capping" : "Pre-capping");
    }, [selectedLandfillKey, selectedPhase, conversionReady, convertedAvailable, gradingInProgress]);

    const testEligibility = () => trigger(GROUP, "testCap");
    const toggleEntry = (id: number) => setExpandedIds(old => old.includes(id) ? old.filter(x => x !== id) : [...old, id]);
    const registry = tab === "landfills" && isOpen && !isMinimized && showRegistry ? parseRegistry(registryJson) : [];
    const preparationAllowsCover = useValue(preparationAllowsCoverBinding);
    const gradingReadyForCapping = useValue(gradingReadyForCappingBinding);
    const timedPreparationAvailable = useValue(timedPreparationAvailableBinding);
    const editorEarthwork = useValue(editorEarthworkBinding);
    const gradingPlanApproved = useValue(gradingPlanApprovedBinding);
    const gradingDraft = useValue(gradingDraftBinding);
    const [confirmedGradingKey, setConfirmedGradingKey] = useState("");
    const [materialEstimatesSite, setMaterialEstimatesSite] = useState<string>();
    const materialSite = `${loadRevision}/${selectedLandfillKey}`;
    const canPlanPreCapping = !gradingInProgress && (canCap || (editorEarthwork && isLandfill && selectedPhase === "Operating"));
    const canConfirmGrading = canPlanPreCapping && !gradingReadyForCapping && gradingPlanApproved && gradingDraft.length > 0;
    const gradingKey = canConfirmGrading ? JSON.stringify([loadRevision, selectedLandfillKey, gradingDraft]) : "";
    const gradingConfirmed = !!gradingKey && gradingKey === confirmedGradingKey;
    useEffect(() => {
        setConfirmedGradingKey(previous => previous === gradingKey ? previous : "");
    }, [gradingKey]);
    const gradingArrow = (ready: boolean) => <div aria-hidden="true" style={{ display: "flex", justifyContent: "center", padding: "3px 0" }}>
        <svg style={{width: "32px", height: "23px"}} viewBox="0 0 32 23">
            <path d="M10 1.5 H22 V10 H30 L16 21.5 L2 10 H10 Z" stroke="#fff" strokeWidth="1.7"
                strokeLinejoin="round" fill={ready ? "#a5edac" : "none"} />
        </svg>
    </div>;
    const confirmGrading = gradingReadyForCapping ? <div>Grading complete. Continue to Capping to keep these slopes.</div> : <ActionButton checked={gradingConfirmed} className={styles.gradingConfirmation}
        disabled={!canConfirmGrading}
        tooltip={gradingConfirmed ? "Click to withdraw confirmation before starting work." : canConfirmGrading ? "Select and lock this plan to enable Begin Pre-capping." : "Save a complete grading plan first."}
        onClick={() => {
            setConfirmedGradingKey(gradingConfirmed ? "" : gradingKey);
            trigger(GROUP, "confirmRecommendedGrade", selectedLandfillKey, !gradingConfirmed);
        }}>
        <span className={styles.gradingPlanCheck} data-approved={gradingConfirmed} aria-hidden="true">
            {gradingConfirmed && <svg viewBox="0 0 16 16"><path d="M3 8 L6 11 L13 4" /></svg>}
        </span>
        {gradingConfirmed ? "Grading plan selected" : "Select grading plan"}
    </ActionButton>;
    const preparationAllowsDevelopmentCover = useValue(preparationAllowsDevelopmentCoverBinding);
    const developmentCoverDisabled = !canCap || !cappingSlotAvailable || !preparationAllowsDevelopmentCover;
    // Abort preserves a built grade. Only new work needs the draft checkbox and timed preparation.
    const preCappingDisabled = !canPlanPreCapping || !cappingSlotAvailable ||
        (gradingReadyForCapping ? !canCap || !gradingPlanApproved || !preparationAllowsCover :
            !gradingConfirmed || (!preparationAllowsCover && !timedPreparationAvailable));
    
    const beginAppearance = preCappingDisabled ? undefined :
        { backgroundColor: "#17654f", borderColor: "#85d7af", color: "#ffffff" };
    const [collapsePlan, setCollapsePlan] = useState(0);

    const beginWork = () => {
        if (preCappingDisabled) return;

        setCollapsePlan(n => n + 1);
        trigger(GROUP, "startStagedCapping");
    };
    const capRequirement = !canPlanPreCapping ? "Select a full operating landfill." :
        !cappingSlotAvailable ? "Finish the current cover operation first." :
        gradingReadyForCapping && !canCap ? "Check eligibility before continuing to Capping." :
        gradingReadyForCapping && !gradingPlanApproved ? "The completed grade has no verified plan. Check the recorded grade before continuing." :
        gradingReadyForCapping ? "Wait for the completed grade to clear the Capping checks." :
        !gradingPlanApproved ? "Choose and save a grading plan first." :
        !gradingConfirmed ? "Select the saved grading plan first." :
        !preparationAllowsCover ? "Finish the recorded preparation project first." : "Finish the current cover operation first.";
    const stageAvailable = (stage: ManagementStage) => stage === "Pre-capping" ||
        (isLandfill && (stage === "Conversion" ? convertedAvailable
            : selectedPhase === "Closed" || (stage === "Capping" && selectedPhase === "Capping" && !gradingInProgress)));
    const lastShortcut = useRef("");
    useLayoutEffect(() => {
        if (conversionOpen || shortcut === lastShortcut.current) return;
        lastShortcut.current = shortcut;
        const target = shortcut.split("|")[1];
        if (target === "notifications" || sections.includes(target as Section)) setTab(target as Tab);
        const stage = managementStages.find(item => item === target);
        if (stage && stageAvailable(stage)) {
            setManagementStage(stage);
            setTab("management");
        }
    }, [shortcut, conversionOpen, isLandfill, selectedPhase, convertedAvailable, gradingInProgress]);

    useEffect(() => {
        if (tab === "notifications" && isOpen && !isMinimized && !conversionOpen && unread > 0)
            trigger(GROUP, "readNotifications");
    }, [tab, isOpen, isMinimized, conversionOpen, unread]);

    const shownStage = stageAvailable(managementStage) ? managementStage : selectedPhase === "Closed" && isLandfill
        ? "Post-closure" : "Pre-capping";
    const workflowTips: Record<ManagementStage, string> = {
        "Pre-capping": "Review materials, timing, and conversion previews before starting capping.",
        Capping: "Track site preparation, grading, cover deliveries, and capping.",
        "Post-closure": "Choose a conversion template or manage demolition after closure.",
        Conversion: "Review and redesign the completed conversion using its current template.",
    };
    const calculateMaterials = () => {
        setMaterialEstimatesSite(materialSite);
        trigger(SURFACE_GROUP, "estimateMaterials");
    };
    const keepTrying = canContinueSwap && <ActionButton tooltip="Allow another 15 simulated seconds to find a clear tool window."
        onClick={() => trigger(SURFACE_GROUP, "continueSwap")}>Retry</ActionButton>;
    const cappingRecovery = <>
        {canRetryCapping && <ActionButton tooltip={cappingTerrainReviewBlocked
            ? "Check the approved grading heights again after restoring the affected ground."
            : "Try the blocked stage again using the normal game validation."}
            onClick={() => trigger(GROUP, "retryCapping")}>{cappingTerrainReviewBlocked ? "Retry terrain check" : "Retry"}</ActionButton>}
        {canCloseAreaToolAndRetry && <ActionButton tooltip="Close the idle Area Tool and retry. An active edit must be finished or cancelled first."
            onClick={() => trigger(GROUP, "closeAreaToolAndRetry")}>Close Area Tool and retry</ActionButton>}
        {canRecoverCapping && <ActionButton tooltip={cappingTerrainReviewBlocked
            ? "End this run so you can review the terrain and grading plan."
            : "End this failed run, safely remove its verified cover, and allow you to start again."}
            onClick={() => trigger(GROUP, "recoverCapping")}>Return to Operating</ActionButton>}
    </>;
    const openCard = () => setCardMode("open");
    const cappingIcon = ToolButton && cardToolbar ? <ToolButton
        src="Media/Game/Icons/WasteRecycling.svg" uiTag="LandfillLifecycle.Capping"
        className={styles.nativeSelectedIcon} tooltip="Open capping controls for this landfill."
        selected={cardMode === "open"} disabled={conversionOpen} onSelect={openCard} /> :
        <ActionButton className={styles.selectedControlsToggle} label="Open landfill capping controls"
            tooltip="Open capping controls for this landfill." disabled={conversionOpen} onClick={openCard}>
            <TrashIcon />
        </ActionButton>;
    const swapControls = <>
        <ActionButton disabled={!canPauseSwap} title="Pause or resume the sand countdown"
            onClick={() => trigger(SURFACE_GROUP, "toggleSwapPause")}>{stagePaused ? "Resume swap" : "Pause swap"}</ActionButton>
        {keepTrying}
    </>;

    return <div className={styles.root}>
        <TooltipProvider>
        {showLauncher && <div className={styles.launcher} style={launcherPosition ? { ...launcherPosition, right: "auto" } : undefined}>
            <ActionButton appearance={inactiveAlert ? { ...launcherAppearance, ...launcherAlert }
                : fullCount > 0 ? launcherFullAppearance : launcherAppearance}
                className={inactiveAlert ? styles.darkLauncherIcon : undefined}
                label={`Landfill Lifecycle${inactiveAlert ? `, ${inactiveAlert}` : ""}${unread > 0 ? `, ${unread} unread notifications` : ""}`}
                tooltip={launcherAlerts ? `${launcherAlerts}. Open Landfill Lifecycle.`
                    : "Open or close Landfill Lifecycle. Default shortcut Alt+C."}
                disabled={conversionOpen} onClick={() => trigger(GROUP, "toggle")}>
                <TrashIcon />
            </ActionButton>
            {unread > 0 && <span className={styles.launcherUnread} aria-hidden="true">{unread}</span>}
        </div>}
        {(isOpen || conversionOpen) && <section ref={managementWindow.ref} className={`${styles.window} ${compactWindow ? styles.compact : ""}`}
            aria-label="Landfill management" style={{ display:parkOpen?"none":undefined, left: `${managementWindow.position.x}px`, top: `${managementWindow.position.y}px` }}>
            <div className={styles.header} onMouseDown={managementWindow.startDrag} onDoubleClick={managementWindow.resetPosition}>
                <span className={styles.heading}><span>Landfill Lifecycle</span>
                    {!compactWindow && <small className={styles.headingDetail}><span>V0.6 Beta</span><span>Early Access</span></small>}
                </span>
                <div className={styles.controls}>
                    <LandfillHelp disabled={conversionOpen} />
                    {!compactWindow && <span style={{alignSelf:"center", fontSize:"12px", color:"#ffe0c8", whiteSpace:"nowrap"}}>Full Width Panel</span>}
                    <ActionButton title={isMinimized ? "Restore" : "Minimize"} disabled={conversionOpen} onMouseDown={event => event.stopPropagation()}
                        onClick={() => trigger(GROUP, isMinimized ? "restore" : "minimize")}>{isMinimized ? "+" : "-"}</ActionButton>
                    <ActionButton title="Close" disabled={conversionOpen} onMouseDown={event => event.stopPropagation()}
                        onClick={() => trigger(GROUP, "close")}>X</ActionButton>
                </div>
            </div>
            {compactWindow && <div className={styles.sizeRow} onMouseDown={managementWindow.startDrag} onDoubleClick={managementWindow.resetPosition}>
                <span>V0.6 Beta Early Access</span><span>Reduced Width Panel</span>
            </div>}
            {(!isMinimized || conversionOpen) && <fieldset disabled={conversionOpen} className={styles.windowContent}>
                <div className={isLandfill ? styles.landfillSelectedAlert : styles.noLandfillAlert} role="status">
                    {isLandfill ? `Landfill ${selectedId} selected` : "No landfill selected"}
                </div>
                <nav className={styles.tabs} aria-label="Landfill management sections">
                    {sections.map(item =>
                        <ActionButton key={item}
                            className={`${styles.tab} ${tab === item ? styles.activeTab : ""}`}
                            appearance={item === "overview" ? overviewAlert : undefined}
                            tab current={tab === item}
                            tooltip={item === "overview" && launcherAlerts ? `${launcherAlerts}. ${sectionTips[item]}` : sectionTips[item]}
                            onClick={() => setTab(item)}>
                            {item === "landfill planning" ? "Landfill Planning" : item.charAt(0).toUpperCase() + item.slice(1)}
                        </ActionButton>)}
                    <ActionButton className={`${styles.notificationTab} ${tab === "notifications" ? styles.activeTab : ""}`}
                        appearance={notices.length > 0 || unread > 0 ? fullAlertAppearance : undefined}
                        tab label="Notifications" tooltip={unread > 0 ? `Review ${unread} unread landfill notifications.` : "Review landfill notices and warnings."}
                        current={tab === "notifications"} onClick={() => setTab("notifications")}>!</ActionButton>
                    {showMaintenanceTab && <ActionButton tab current={tab === "maintenance"}
                        className={`${styles.tab} ${tab === "maintenance" ? styles.activeTab : ""}`}
                        tooltip={canEmptyLandfill ? "Review the option to empty the selected landfill." : showMaintenance
                            ? "Check the mod and landfill visuals or prepare the city for mod removal." : "Open Development controls."}
                        onClick={() => setTab("maintenance")}>Maintenance</ActionButton>}
                </nav>
                <div className={styles.body} data-landfill-scroll="">
                    {tab === "overview" && <>
                        <h3>What lifecycle are your landfills in?</h3>
                        <div className={styles.counts}>
                            <TooltipText tip="Detected long-term storage landfills">Landfills <b>{total}</b></TooltipText>
                            <TooltipText tip={phaseHelp("Operating")}>Operational <b>{operating}</b></TooltipText>
                            {engineeringCount > 0 && <TooltipText className={styles.fullAlert} tip="Open Landfills to review and retry stalled work.">Engineering issues <b>{engineeringCount}</b></TooltipText>}
                            {preGradeCount > 0 && <TooltipText className={styles.preGradeTile} tip={preGradeHelp}>Pre-grade mode <b>{preGradeCount}</b></TooltipText>}
                            <TooltipText tip={phaseHelp("PreCapping")}>Pre-capping <b>{preCapping}</b></TooltipText>
                            <TooltipText tip={phaseHelp("Capping")}>Capping <b>{capping}</b></TooltipText>
                            <TooltipText className={closed > 0 ? styles.closedTile : undefined}
                                tip={phaseHelp("Closed")}>Closed <b>{closed}</b></TooltipText>
                            <TooltipText tip={phaseHelp("PreConversion")}>Pre-conversion <b>{preConversion}</b></TooltipText>
                            <TooltipText tip={phaseHelp("Converting")}>Converting <b>{converting}</b></TooltipText>
                            <div className={styles.convertedTile}>
                                <TooltipText className={styles.convertedRow} tip={phaseHelp("Converted")}>
                                    Converted <b>{converted}</b>
                                </TooltipText>
                                <div className={styles.convertedRow}><span>Meadow Park</span><b>{meadowConverted}</b></div>
                                {reserveConverted > 0 && <div className={styles.convertedRow}><span>Nature Reserve</span><b>{reserveConverted}</b></div>}
                                {solarConverted > 0 && <div className={styles.convertedRow}><span>Solar Park</span><b>{solarConverted}</b></div>}
                            </div>
                            <TooltipText className={inactiveAlert ? styles.inactiveTile : undefined}
                                tip="Switched off or missing a required road connection">Inactive <b>{inactiveCount}</b></TooltipText>
                            <TooltipText className={fullCount > 0 ? styles.fullAlert : undefined} tip="Operating landfills at or above storage capacity">Full <b>{fullCount}</b></TooltipText>
                        </div>
                        <p className={styles.note}>Full counts operating landfills. Inactive can overlap any stage.</p>
                    </>}
                    {tab === "landfills" && <>
                        <h3>Landfills</h3>
                        {!showRegistry && <p>The registry is disabled in mod settings.</p>}
                        {showRegistry && registry.length === 0 && <p>No landfills detected yet.</p>}
                        {showRegistry && engineeringCount > 0 && <>
                            <h3>Engineering issues ({engineeringCount})</h3>
                            {registry.filter(entry => entry.phase === "EngineeringIssues").map(entry =>
                                <div key={entry.id} className={styles.registryEntry}>
                                    <div className={styles.registryRow}>
                                        <ActionButton tooltip="Go to this landfill to review stalled work."
                                            onClick={() => trigger(GROUP, "jumpToRegistryLandfill", `${loadRevision}/${entry.id}:${entry.version}`)}>Landfill {entry.id}</ActionButton>
                                        <ActionButton tooltip="Retry the interrupted operation for this landfill."
                                            onClick={() => trigger(GROUP, "retryEngineeringNotice", `${loadRevision}/${entry.id}:${entry.version}`)}>Retry</ActionButton>
                                    </div>
                                </div>)}
                            {registry.some(entry => entry.phase !== "EngineeringIssues") && <h3>Other landfills</h3>}
                        </>}
                        {registry.filter(entry => entry.phase !== "EngineeringIssues").map(entry => <div className={styles.registryEntry} key={entry.id}>
                            <div className={styles.registryRow}>
                                <ActionButton className={styles.registryToggle} tooltip={entry.preGrade ? preGradeHelp : phaseHelp(entry.phase)}
                                    expanded={expandedIds.includes(entry.id)} onClick={() => toggleEntry(entry.id)}>
                                    {expandedIds.includes(entry.id) ? "Hide" : "Show"} landfill {entry.id}
                                    <span className={styles.phase}>
                                        {registryPhase(entry)}
                                        {entry.inactive ? " · Inactive" : ""}{!entry.preGrade && entry.phase === "Operating" && entry.full ? " · Full" : ""}
                                    </span>
                                </ActionButton>
                                {entry.version !== undefined && <ActionButton className={styles.registryJump} label={`Go to landfill ${entry.id}`}
                                    tooltip="Move the game camera to this landfill."
                                    onClick={() => trigger(GROUP, "jumpToRegistryLandfill", `${loadRevision}/${entry.id}:${entry.version}`)}>
                                    Go to landfill
                                </ActionButton>}
                            </div>
                            {expandedIds.includes(entry.id) && <div className={styles.registryBody}>
                                {entry.preGrade && <p>Storage held at capacity for grading.</p>}
                                {!entry.preGrade && entry.phase === "Operating" && <p>Storage: {entry.full === null ? "Unavailable" : entry.full ? "Full" : "Not full"}</p>}
                                <p><TooltipText tip={entry.preGrade ? preGradeHelp : phaseHelp(entry.phase)}>Lifecycle: {registryPhase(entry)}</TooltipText></p>
                                {entry.inactive ? <p>{inactiveText(entry.inactive)}</p> : null}
                                <p className={styles.note}>Select this landfill in-game, then use the Management tab.</p>
                            </div>}
                        </div>)}
                        {showRegistry && total > registry.length && <p className={styles.note}>Showing {registry.length} of {total} landfills.</p>}
                    </>}
                    {tab === "landfill planning" && <LandfillPlanning />}
                    {tab === "notifications" && <Notifications notices={notices} autoClear={autoClearNotices} revision={loadRevision} />}
                    {tab === "maintenance" && showMaintenanceTab && <LandfillMaintenance
                        showMaintenance={showMaintenance}
                        experiment={<>
                            {isLandfill&&<><ActionButton toggle={network} tooltip="Allow new paths and networks to cross this landfill’s storage area or cover. Other conflicts still apply. Resets on load or when park construction starts." onClick={()=>trigger(GROUP,"parkAction",selectedLandfillKey,"network")}>{network?"Turn off landfill network override":"Allow networks on this landfill"}</ActionButton>
                            <p className={styles.note}>{network?"Active for this landfill. Choose a network tool, then return here to turn it off.":"Only landfill overlap can be waived. Buildings, existing networks and slope limits still apply."}</p>
                            {parkMessage&&<p className={styles.note}>{parkMessage}</p>}</>}
                            {!network&&networkSite>=0&&<ActionButton tooltip="Stop allowing new networks through the previously selected landfill. Existing paths stay in place." onClick={()=>trigger(GROUP,"parkAction","","networkOff")}>{"Network override active on landfill "+networkSite+" — Turn off"}</ActionButton>}
                            {!isLandfill&&networkSite<0&&<p className={styles.note}>Select a landfill to allow networks across its storage area.</p>}
                            {showMaintenance && allowDevReset && <ActionButton disabled={!isLandfill || selectedPhase !== "Operating"} toggle={areaPlacementOverride}
                                tooltip="While editing this landfill area, allow extensions beyond the distance and tile limits, into water, or over standalone surfaces. Shape, storage, and other conflicts still apply."
                                onClick={() => trigger(SURFACE_GROUP, "toggleAreaPlacementOverride")}>
                                Landfill boundary editing override {areaPlacementOverride ? "On" : "Off"}
                            </ActionButton>}
                            {isLandfill && <LandfillPreGrade key={selectedLandfillKey} siteKey={selectedLandfillKey} panel="experiment" />}
                        </>}
                        development={showDevelopment ? <>
                        <h3>Development controls</h3>
                        {isLandfill&&<>{undoKey===selectedLandfillKey&&undoKey?<><p className={styles.note}>Pause the city and undo this park? The capped landfill stays closed. Verified park items are removed and the fence is restored. City costs are not refunded.</p>
                        <ActionButton onClick={()=>{setUndoKey("");trigger(GROUP,"parkAction",selectedLandfillKey,"undo");}}>Confirm undo conversion</ActionButton>
                        <ActionButton onClick={()=>setUndoKey("")}>Keep conversion</ActionButton></>:<ActionButton disabled={!parkControls||parkControls==="cleanup"} tooltip="Cancel queued construction, recover an interrupted attempt, or remove this completed park. Disconnect any external paths first." onClick={()=>setUndoKey(selectedLandfillKey)}>Undo park conversion</ActionButton>}
                        <p className={styles.note}>{parkMessage||(!parkControls?"No park construction recorded for this site.":parkControls==="cleanup"?"Restoring the site. Do not save.":"Keep a pre-conversion save for recovery.")}</p></>}
                        {!isLandfill && <p className={styles.note}>Select a landfill to see its Development and recovery controls.</p>}
                        {(canRetryCapping || canRecoverCapping) && <div className={styles.buttonRow}>{cappingRecovery}</div>}
                        {!canRecoverCapping && <ActionButton tooltip="Restore the selected landfill to Operating and remove its verified test cover."
                            disabled={!isLandfill}
                            onClick={() => trigger(GROUP, "resetState")}>Reset capping</ActionButton>}
                        {allowDevReset ? <>
                            {isLandfill && <DevelopmentGradeReset closed={selectedPhase==="Closed"} key={selectedLandfillKey} siteKey={selectedLandfillKey} />}
                            <ActionButton disabled={!isLandfill}
                                onClick={() => trigger(SURFACE_GROUP, "toggleTileOverride")}>
                                Tile limit override {tileOverride ? "On" : "Off"}
                            </ActionButton>
                            <ActionButton disabled={!isLandfill} toggle={selectionOverride}
                                tooltip="Allow capping and closure with an idle editing tool selected. Active edits, previews, and validation still block placement."
                                onClick={() => trigger(SURFACE_GROUP, "toggleSelectionOverride")}>
                                Default tool override {selectionOverride ? "On" : "Off"}
                            </ActionButton>
                            <div className={styles.buttonRow}>
                                <ActionButton disabled={!isLandfill || selectedPhase !== "Operating" || canCap || surfaceBusy}
                                    tooltip="Fill the selected operating landfill and refresh its native terrain. Use a disposable save."
                                    onClick={() => trigger(GROUP, "fillLandfillForDevelopment")}>Fill landfill to capacity</ActionButton>
                                {selectedPhase === "Operating" && <ActionButton disabled={developmentCoverDisabled}
                                    tooltip="Run the first cover stage with grass, then close the landfill. Existing props stay in place."
                                    onClick={() => trigger(GROUP, "startSingleCoverTest")}>Begin single grass cover</ActionButton>}
                                <ActionButton disabled={!isLandfill || surfaceBusy || !canUseStandaloneCover} tooltip="Place a test grass cover without starting capping."
                                    onClick={() => trigger(SURFACE_GROUP, "generate")}>Generate test grass</ActionButton>
                                <ActionButton disabled={!isLandfill || surfaceBusy || !canUseStandaloneCover} tooltip="Remove the verified test cover."
                                    onClick={() => trigger(SURFACE_GROUP, "remove")}>Remove test cover</ActionButton>
                                {canContinueStageStart && !integratedCapping
                                    ? <ActionButton onClick={() => trigger(SURFACE_GROUP, "continueStageStart")}>Retry staged start</ActionButton>
                                    : <ActionButton disabled={developmentCoverDisabled || selectedPhase !== "Operating"}
                                        tooltip="Run all five standard cover stages while keeping existing props."
                                        onClick={() => trigger(GROUP, "startStagedCoverTest")}>Begin multi-stage cover test</ActionButton>}
                                <ActionButton disabled={!isLandfill || surfaceBusy} tooltip="Write live storage and processing values to the mod log."
                                    onClick={() => trigger(SURFACE_GROUP, "inventory")}>Read inventory</ActionButton>
                                {conversion.site.run?.step === 4 &&
                                    <ActionButton tooltip="Return this site to Closed immediately and retain its saved template."
                                        disabled={!!conversion.site.change?.kind}
                                        onClick={conversion.resetConversion}>Reset conversion</ActionButton>}
                                {!integratedCapping && selectedPhase === "Capping" &&
                                    <ActionButton onClick={() => trigger(GROUP, "markClosed")}>Mark closed (test)</ActionButton>}
                            </div>
                            <h3>Landfill props</h3>
                            <div className={styles.buttonRow}>
                                <ActionButton disabled={!isLandfill || surfaceBusy}
                                    tooltip="Remove the verified stock waste props and block new ones on this lot."
                                    onClick={() => trigger(GROUP, "developmentProps", 1)}>Remove stock props</ActionButton>
                                <ActionButton disabled={!isLandfill || surfaceBusy}
                                    tooltip="Let the native generator place stock props again as the lot fills."
                                    onClick={() => trigger(GROUP, "developmentProps", 2)}>Allow stock props to return</ActionButton>
                                <ActionButton disabled={!isLandfill || surfaceBusy}
                                    tooltip="Hide verified missing-prefab props. The Show button can restore their appearance."
                                    onClick={() => trigger(GROUP, "developmentProps", 3)}>Hide missing placeholders</ActionButton>
                                <ActionButton disabled={!isLandfill || surfaceBusy}
                                    tooltip="Show the placeholders hidden by this Development control on the selected lot."
                                    onClick={() => trigger(GROUP, "developmentProps", 4)}>Show missing placeholders</ActionButton>
                            </div>
                            {developmentPropResult && <p className={styles.feedback} role="status">{developmentPropResult}</p>}
                            <CappingFeedback message={surfaceStatus} />
                        </> : <p>Enable development state reset in Options to use these test controls.</p>}
                        </> : undefined} />}
                    {tab === "management" && <>
                        <div className={styles.selection}>
                            <div>
                                <strong>{isLandfill ? `Landfill ${selectedId}` : hasSelectedBuilding ? "Building selected" : ""}</strong>
                                {isLandfill && <div><TooltipText tip={phaseHelp(displayStage)}>{selectedSummary}</TooltipText></div>}
                            </div>
                            {isLandfill && <ActionButton tooltip="Move the game camera to the selected landfill."
                                onClick={() => trigger(GROUP, "jumpToLandfill")}>Go to landfill</ActionButton>}
                        </div>
                        <nav className={styles.managementTabs} aria-label="Landfill management">
                            {managementStages.map((stage, index) => <ActionButton key={stage} label={stage === "Conversion" ? "Post-conversion" : stage}
                                className={`${styles.workflowTab} ${shownStage === stage ? styles.activeWorkflowTab : ""}`}
                                tab current={shownStage === stage} locked={!stageAvailable(stage)}
                                tooltip={stageAvailable(stage) ? workflowTips[stage] :
                                    stage === "Conversion" ? "This tab opens after the selected landfill finishes converting."
                                    : stage === "Post-closure" ? "This tab opens after the landfill is marked Closed."
                                    : isLandfill ? "This tab opens once capping begins." : "Select a landfill and begin capping to unlock this tab."}
                                onClick={() => { if (stageAvailable(stage)) setManagementStage(stage); }}>
                                {index + 1}. {stage === "Conversion" ? "Post-conversion" : stage}
                            </ActionButton>)}
                        </nav>
                        {isLandfill && <StorageLights key={selectedLandfillKey + shownStage}/>}
                        {isLandfill && (shownStage === "Capping" || shownStage === "Pre-capping") &&
                            <>
                            {shownStage==="Capping" && selectedPhase!=="Closed" &&
                              <ActionButton tooltip="Keep tools open while covers wait. Close the tool yourself to resume." onClick={()=>trigger(GROUP,"toggleBackgroundCover")}>
                                {backgroundCover?"[X]":"[ ]"} Wait for open tools in the background
                              </ActionButton>}
                            <p style={{color:"#ffcf86"}}>{backgroundCover?
                              "Capping may take significantly longer. Each cover waits up to 2 real minutes for you to close open tools, then offers Retry.":
                              "Idle network tools may close when covers are placed. Finish any active edit so work can continue."}</p>
                            {backgroundCover && shownStage==="Capping" && <p><span style={{textDecoration:"line-through"}}>{normalSeconds} s</span>{" / "}  {normalSeconds*10}{" simulated s"} estimated (10x allowance for open tools)</p>}
                            </>}
                        {shownStage !== "Capping" && phaseActionResult && <p className={styles.feedback} role="status">{phaseActionResult}</p>}
                        {shownStage !== "Capping" && isLandfill && !placementConflict && surfaceStatus &&
                            !(shownStage === "Pre-capping" && (surfaceStatus.startsWith("Surface test idle.") || surfaceStatus.endsWith(" committed."))) &&
                            <CappingFeedback message={surfaceStatus} />}
                        {selectedStageActive && !integratedCapping && shownStage !== "Capping" && <>
                            <div className={styles.buttonRow}>{swapControls}</div>
                            <p className={styles.feedback} role="status">{stageStatus}</p>
                        </>}
                        {shownStage === "Pre-capping" && <>
                            {!gradingInProgress && selectedPhase === "Operating" && <>
                            <div className={styles.buttonRow}>
                                <ActionButton tooltip="Check whether the selected landfill is full and operating. This does not start work."
                                    disabled={!hasSelectedBuilding && !isLandfill} onClick={testEligibility}>Check eligibility</ActionButton>
                            </div>
                            {eligibilityResult && <p className={styles.feedback} role="status">{eligibilityResult}</p>}
                            </>}
                            {gradingInProgress && <div className={styles.buttonRow}>
                                <GradingAbort />
                            </div>}
                            {isLandfill && <PreparationWorkTimers />}
                            {isLandfill && !canPlanPreCapping && (gradingInProgress || selectedPhase === "Capping" || selectedPhase === "Closed") &&
                                <CappingGradePlan key={"grade-plan-" + selectedLandfillKey} />}
                            {isLandfill && !gradingInProgress && <LandfillPreGrade key={`pre-grade-${selectedLandfillKey}`} siteKey={selectedLandfillKey} />}
                            {canPlanPreCapping && (gradingReadyForCapping ? <>
                                <CappingGradePlan key={"completed-" + selectedLandfillKey} />
                                <p className={styles.feedback}>The existing grade is still in place. To get a new recommendation, enable Allow regrading in settings and reset the grade first.</p>
                            </> : <div ref={setPreparationHost} />)}
                            {isLandfill && <LandfillRegrading key={`regrading-${selectedLandfillKey}`} siteKey={selectedLandfillKey} />}
                            {canPlanPreCapping && <>
                                {!gradingReadyForCapping && gradingArrow(canConfirmGrading)}
                                {confirmGrading}
                                {gradingArrow(gradingReadyForCapping || gradingConfirmed)}
                            </>}
                            {!gradingInProgress && <div className={styles.buttonRow}>
                                <ActionButton className={styles.beginWork} appearance={beginAppearance} tooltip={preCappingDisabled ? capRequirement : gradingReadyForCapping ? "Start Capping using the completed grade."
                                    : timedPreparationAvailable ? "Validate the saved edge choices and start timed preparation."
                                    : cappingInputs === financial ? "Start staged capping and charge the estimated one-time fee."
                                    : "Start applying the cover layers."}
                                    disabled={preCappingDisabled} onClick={beginWork}>
                                    {gradingReadyForCapping ? "Continue to Capping" : "Begin pre-capping"}
                                </ActionButton>
                                <ActionButton className={styles.calculateCover} tooltip="Estimate the topsoil and sand needed for the landfill's current area."
                                    disabled={!isLandfill} onClick={calculateMaterials}>Calculate materials</ActionButton>
                            </div>}
                            
                            {selectedPhase === "Operating" && cappingStatus && <CappingFeedback message={cappingStatus} />}
                            {!integratedCapping && materialEstimatesSite === materialSite && <CoverMaterials raw={materials} inputs={cappingInputs} />}
                            
                        </>}
                        {shownStage === "Capping" && <>
                            {selectedPhase==="Closed" && isLandfill && <LateOutwardStudy key={selectedLandfillKey} siteKey={selectedLandfillKey}/>}
                            <div className={styles.buttonRow}>
                                {gradingInProgress ? <GradingAbort /> : integratedCapping ? <>
                                    {selectedPhase==="Capping" && <ActionButton tooltip={cappingPaused ? "Resume the capping countdown and abort window." : "Hold the capping countdown and the abort window."}
                                        appearance={{display:"flex",alignItems:"center"}}
                                        disabled={!canPauseCapping} onClick={() => trigger(GROUP, "pauseCapping")}>
                                        <span style={cappingPaused ? {width:0,height:0,borderTop:"6rem solid transparent",borderBottom:"6rem solid transparent",borderLeft:"10rem solid white",marginRight:"6rem"} :
                                            {height:"11rem",width:"9rem",borderLeft:"3rem solid white",borderRight:"3rem solid white",marginRight:"6rem"}}/>
                                        {cappingPaused ? "Resume capping" : "Pause capping"}
                                    </ActionButton>}
                                </> : swapControls}
                                {cappingRecovery}
                                {integratedCapping && selectedPhase === "Capping" && !cappingPropDecision && <ActionButton
                                    tooltip="Cancel capping and remove its verified cover while the abort window is open."
                                    appearance={canAbortCapping ? abortRed : undefined} disabled={!canAbortCapping} onClick={() => trigger(GROUP, "abortCapping")}>Abort capping</ActionButton>}
                            </div>
                            {cappingAbortStatus && <p className={styles.note}>{cappingAbortStatus}</p>}
                            {phaseActionResult && <p className={styles.feedback} role="status">{phaseActionResult}</p>}
                            {placementConflict ? <>
                                <p className={styles.feedback} role="status">{placementConflict}</p>
                                <div className={styles.buttonRow}>
                                    <ActionButton disabled={!canRemoveConflicts}
                                        onClick={() => trigger(SURFACE_GROUP, "choosePlacementConflict", 1)}>Remove conflicting surfaces and retry</ActionButton>
                                    <ActionButton onClick={() => trigger(SURFACE_GROUP, "choosePlacementConflict", 2)}>Cancel capping</ActionButton>
                                    <ActionButton onClick={() => trigger(SURFACE_GROUP, "choosePlacementConflict", 3)}>I’ll clear the surfaces myself</ActionButton>
                                </div>
                            </> : !integratedCapping && surfaceStatus && surfaceStatus !== cappingStatus &&
                                <CappingFeedback message={surfaceStatus} />}
                            {cappingStatus && <CappingFeedback message={cappingStatus} />}
                            {cappingPropDecision && <div className={styles.registryBody} aria-label="Landfill prop decision">
                                <p>{missingProps > 0 && `${missingProps} missing-prefab placeholders. `}
                                    {moddedProps > 0 && `${moddedProps} verified modded landfill props.`}</p>
                                <p>At timeout, missing placeholders stay and verified modded waste props are removed when cover is placed.</p>
                                {missingProps > 0 && <p>Enable <strong>Remove missing landfill placeholders</strong> in Options to remove them automatically on future jobs.</p>}
                                <ProgressGauge label="Time to decide" percent={100 * propSeconds / 120}
                                    detail={`${propSeconds} real seconds left`} />
                                <div className={styles.buttonRow}>
                                    <ActionButton onClick={() => trigger(GROUP, "chooseCappingProps", 1)}>Remove listed props and continue</ActionButton>
                                    <ActionButton onClick={() => trigger(GROUP, "chooseCappingProps", 2)}>Keep listed props and continue</ActionButton>
                                    {missingProps > 0 && moddedProps > 0 && <ActionButton
                                        onClick={() => trigger(GROUP, "chooseCappingProps", 4)}>Keep placeholders and remove modded props</ActionButton>}
                                    <ActionButton appearance={canAbortCapping ? abortRed : undefined} disabled={!canAbortCapping}
                                        onClick={() => trigger(GROUP, "chooseCappingProps", 3)}>Abort capping</ActionButton>
                                </div>
                            </div>}
                            {selectedPhase!=="Closed" && !cappingStatus && !gradingInProgress && <p>{selectedStageActive ? stageStatus : "No active capping countdown."}</p>}
                            <CappingStageReadouts showTimer={selectedPhase!=="Closed" && !cappingPropDecision && !gradingInProgress} paused={cappingPaused} materials={materials}
                                inputs={cappingInputs} progress={cappingCoverProgress} />
                            <Dropdown label="Capping schedule" tooltip="See the simulation time for each capping stage.">
                                <dl className={styles.detailsList}>
                                    <dt>Total scheduled time</dt><dd>{backgroundCover?<><span style={{textDecoration:"line-through"}}>{normalSeconds} s</span>{" / "} {normalSeconds*10}{" simulated s"} (10x estimate)</>:normalSeconds+" simulated s"}</dd>
                                    {(legacyCapping ? legacyCoverLayers : coverLayers).map((layer, index) => <React.Fragment key={layer.name}>
                                        <dt>{index + 1}. {layer.name}</dt><dd>{cappingEstimate[index]} simulated s</dd>
                                    </React.Fragment>)}
                                    <dt>Final closure check</dt><dd>{cappingEstimate[5]} simulated s</dd>
                                </dl>
                                <p className={styles.note}>Site size affects application time. At standard timing, the minimum delivery arrives 15 simulated seconds after each order. Later deliveries continue during application.</p>
                            </Dropdown>
                        </>}
                        {shownStage === "Post-closure" && <>
                            {!conversion.site.run ? <ParkDesigner key={selectedLandfillKey} site={selectedLandfillKey} open={parkOpen} show={setParkOpen}/> : <ConversionGallery key={selectedLandfillKey} workflow={conversion} ready={selectedLandfillKey !== "" && !conversionOpen} />}
                            {conversion.site.run?.step === 4 && <ConversionDemolition key={selectedLandfillKey} workflow={conversion} />}
                        </>}
                        {shownStage === "Conversion" && (completedPark?<ParkDesigner key={selectedLandfillKey+(parkState?.rebuilding?"-rebuilding":"-revision")} site={selectedLandfillKey} open={parkOpen} show={setParkOpen} post/>:<ConversionRedesign key={selectedLandfillKey} workflow={conversion} />)}

                    </>}
                </div>
            </fieldset>}
        </section>}
        {conversion.editor && <ConversionEditor session={conversion.editor} save={conversion.save} cancel={conversion.cancel} />}
        {heldForGrading && isLandfill && nativePanel && createPortal(
            <div style={{position:"absolute",bottom:"4rem",right:"46rem",zIndex:2}}>
                <TooltipText tip="Pre-grade mode on">
                    <svg role="img" aria-label="Pre-grade mode on" width="26" height="26" viewBox="0 0 32 32">
                        <path fill="#ffa12b" d="M8 10h16l-2 17H10z M6 6h20v3H6z M12 3h8v3h-8z"/>
                        <path stroke="#603813" strokeWidth="2" d="M13 13v10 M18 13v10"/>
                        <circle cx="16" cy="16" r="14" fill="none" stroke="#ff3939" strokeWidth="3"/>
                        <path d="M6 6L26 26" stroke="#ff3939" strokeWidth="3"/>
                    </svg>
                </TooltipText>
            </div>,nativePanel)}
        {showSelectedCard && isLandfill && <>
            {cardToolbar && createPortal(cappingIcon, cardToolbar)}
            {cardMode !== "closed" && <div className={styles.selectedControls}
                style={cardPosition ? { ...cardPosition, bottom: "auto" } : undefined}>
                <aside className={styles.selectedCard} aria-label="Selected landfill"
                    style={cardPosition ? { maxHeight: window.innerHeight - cardPosition.top - 12 } : undefined}>
                    <div className={styles.selectedCardHeader}>
                        <strong>Landfill ${selectedId}</strong>
                        <div className={styles.selectedCardButtons}>
                            <ActionButton label={cardMode === "minimized" ? "Restore landfill controls" : "Minimize landfill controls"}
                                tooltip={cardMode === "minimized" ? "Restore the capping controls." : "Minimize the capping controls."}
                                disabled={conversionOpen}
                                onClick={() => setCardMode(cardMode === "minimized" ? "open" : "minimized")}>
                                {cardMode === "minimized" ? "+" : "−"}
                            </ActionButton>
                            <ActionButton label="Close landfill controls" tooltip="Close this panel. Reopen it with the capping icon."
                                disabled={conversionOpen} onClick={() => setCardMode("closed")}>×</ActionButton>
                        </div>
                    </div>
                    {cardMode === "open" && <fieldset disabled={conversionOpen} className={styles.windowContent}>
                        <p><TooltipText tip={phaseHelp(displayStage)}>{selectedSummary}</TooltipText></p>
                        <ActionButton tooltip="Run the read-only eligibility check." onClick={testEligibility}>Check eligibility</ActionButton>
                        <ActionButton tooltip="Open Management for this landfill."
                            onClick={() => { setCardMode("closed"); setTab("management"); trigger(GROUP, "open"); }}>Management</ActionButton>
                        {(!isOpen || isMinimized || tab !== "management" || shownStage !== "Pre-capping") && <PreparationWorkTimers />}
                        {selectedPhase === "Operating" && !gradingInProgress && <>{canPlanPreCapping && confirmGrading}<ActionButton className={styles.beginWork} appearance={beginAppearance} disabled={preCappingDisabled}
                            tooltip={preCappingDisabled ? capRequirement : gradingReadyForCapping ? "Start Capping using the completed grade."
                                : timedPreparationAvailable ? "Validate the saved edge choices and start timed preparation." : "Start the staged cover sequence."}
                            onClick={beginWork}>
                            {gradingReadyForCapping ? "Continue to Capping" : "Begin pre-capping"}
                        </ActionButton></>}
                        {selectedPhase === "Capping" && <>
                            <ActionButton appearance={canAbortCapping ? abortRed : undefined} disabled={!canAbortCapping}
                                tooltip="Cancel capping and safely remove its cover during the abort window."
                                onClick={() => trigger(GROUP, "abortCapping")}>Abort capping</ActionButton>
                            {cappingRecovery}
                        </>}
                        {cappingStatus && <CappingFeedback message={cappingStatus} />}
                        {phaseActionResult && <p className={styles.feedback} role="status">{phaseActionResult}</p>}
                        {eligibilityResult && <p className={styles.feedback} role="status">Last check · {eligibilityResult}</p>}
                    </fieldset>}
                </aside>
            </div>}
        </>}
        {(backgroundSearch || (canPlanPreCapping && !gradingReadyForCapping)) && <LandfillPreparation key={`preparation-${selectedLandfillKey || searchKey}`}
            siteKey={selectedLandfillKey || searchKey} confirmed={gradingConfirmed} collapsePlan={collapsePlan} host={backgroundSearch ? null : preparationHost} conversion={conversion} />}
        <div className={styles.overlayHost} data-landfill-overlay="" />
        </TooltipProvider>
    </div>;
};
