import React, { createContext, useContext, useEffect, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { getViewport, keepOnScreen } from "./landfill-viewport";
import { useTooltip } from "./landfill-tooltip";
import styles from "./landfill-lifecycle.module.scss";

type ActionButtonProps = {
    children: React.ReactNode;
    onClick: () => void;
    disabled?: boolean;
    title?: string;
    tooltip?: string;
    label?: string;
    className?: string;
    current?: boolean;
    expanded?: boolean;
    toggle?: boolean;
    checked?: boolean;
    tab?: boolean;
    locked?: boolean;
    ariaDisabled?: boolean;
    onLockedClick?: () => void;
    appearance?: React.CSSProperties;
    onMouseDown?: (event: React.MouseEvent<HTMLButtonElement>) => void;
};

const disabledButtonStyle = { backgroundColor: "#303030", borderColor: "#646464", color: "#bdbdbd" };
const pressedButtonStyle = { backgroundColor: "#f7bd8f", borderColor: "#fff1dc", color: "#311c17" };
const hoveredButtonStyle = { backgroundColor: "#b16b4e", borderColor: "#f3b08a", color: "#ffffff" };

export function ActionButton({
    children, onClick, disabled, title, tooltip, label, className, current, expanded, toggle, checked, tab, locked, ariaDisabled, onLockedClick, appearance, onMouseDown,
}: ActionButtonProps) {
    const tips = useTooltip();
    const caption=(node:React.ReactNode):string=>typeof node==="string"||typeof node==="number"?String(node):
        Array.isArray(node)?node.map(caption).join(" "):React.isValidElement<{children?:React.ReactNode}>(node)?caption(node.props.children):"";
    const name=label || caption(children).trim();
    const text = tooltip || title || (name ? (expanded!==undefined?(expanded?"Collapse ":"Expand "):toggle!==undefined?(toggle?"Selected · ":"Select "):"")+name : "View details");
    const [pressed, setPressed] = useState(false);
    const [hovered, setHovered] = useState(false);
    const timer = useRef<ReturnType<typeof setTimeout>>();
    const button = useRef<HTMLButtonElement>(null);
    useEffect(() => {
        const anchor = button.current;
        return () => {
            clearTimeout(timer.current);
            if (anchor) tips?.hide(anchor);
        };
    }, [tips]);

    const pulse = () => {
        setPressed(true);
        clearTimeout(timer.current);
        timer.current = setTimeout(() => setPressed(false), 220);
    };
    const highlight = disabled || locked ? disabledButtonStyle : pressed ? pressedButtonStyle : hovered ? hoveredButtonStyle : undefined;
    return <button ref={button} type="button" disabled={disabled} title={disabled || ariaDisabled ? text : undefined}
        role={checked === undefined ? undefined : "checkbox"} aria-checked={checked}
        style={appearance ? { ...highlight, ...appearance } : highlight}
        aria-current={current ? "step" : undefined} aria-disabled={ariaDisabled || locked && !onLockedClick || undefined}
        aria-description={disabled || onLockedClick ? text : undefined} aria-expanded={expanded} aria-label={label} aria-pressed={toggle}
        onMouseEnter={event => {
            setHovered(true);
            if (text) tips?.show(event.currentTarget, text);
        }}
        onMouseLeave={event => {
            setHovered(false);
            tips?.hide(event.currentTarget);
        }}
        onFocus={event => { if (onLockedClick && text) tips?.show(event.currentTarget, text); }}
        onBlur={event => { if (onLockedClick) tips?.hide(event.currentTarget); }}
        onMouseDown={event => {
            onMouseDown?.(event);
            if (!tab) tips?.hide();
        }}
        onClick={event => {
            if (disabled) return;
            if (tab && text) tips?.show(event.currentTarget, text, true);
            else tips?.hide();
            if (locked) {
                onLockedClick?.();
                return;
            }
            pulse();
            onClick();
        }}
        className={`${styles.actionButton} ${className || ""} ${pressed ? styles.clicked : ""}`}>
        {children}
    </button>;
}

const DropdownDepth = createContext(0);

export function Dropdown({ label, tooltip, children, defaultOpen = false, open: controlledOpen, onOpenChange, disabled = false }: {
    label: string; tooltip?: string; children: React.ReactNode; defaultOpen?: boolean; open?: boolean; onOpenChange?: (open: boolean) => void; disabled?: boolean;
}) {
    const depth = useContext(DropdownDepth);
    const [localOpen, setLocalOpen] = useState(defaultOpen);
    const open = controlledOpen ?? localOpen;
    return <div className={styles.dropdown}>
        <ActionButton className={`${styles.dropdownToggle} ${depth > 0 ? styles.nestedDropdownToggle : ""}`} tooltip={tooltip || `${open ? "Hide" : "Show"} ${label.toLowerCase()}.`} expanded={open} disabled={disabled} onClick={() => {
            setLocalOpen(!open);
            onOpenChange?.(!open);
        }}>
            {label}<span aria-hidden>{open ? "−" : "+"}</span>
        </ActionButton>
        {open && <div className={styles.dropdownBody}>
            <DropdownDepth.Provider value={depth + 1}>{children}</DropdownDepth.Provider>
        </div>}
    </div>;
}

export function ConfirmationBox({ className, children, onCancel }: {
    className: string; children: React.ReactNode; onCancel: () => void;
}) {
    const panel = useRef<HTMLDivElement>(null);
    const tooltip = useTooltip();
    useLayoutEffect(() => {
        const box = panel.current;
        if (!box) return;
        const previousFocus = document.activeElement as HTMLElement | null;
        tooltip?.hide();
        const place = () => {
            const viewport = getViewport();
            const width = Math.max(0, Math.min(460, viewport.width - 24));
            box.style.width = `${width}px`;
            box.style.maxHeight = `${Math.max(0, viewport.height - 24)}px`;
            const height = box.getBoundingClientRect().height;
            const { x, y } = keepOnScreen((viewport.width - width) / 2, (viewport.height - height) / 2, width, height, 12);
            box.style.left = `${x}px`;
            box.style.top = `${y}px`;
        };
        place();
        box.focus();
        const frame = requestAnimationFrame(place);
        window.addEventListener("resize", place);
        return () => {
            cancelAnimationFrame(frame);
            window.removeEventListener("resize", place);
            if (previousFocus && document.documentElement.contains(previousFocus)) previousFocus.focus();
        };
    }, [tooltip]);
    return createPortal(<div className={styles.confirmationOverlay} onMouseDown={event => event.stopPropagation()}>
        <div ref={panel} className={`${className} ${styles.confirmationDialog}`} role="dialog" aria-modal="true"
            aria-label="Confirm action" tabIndex={-1} onKeyDown={event => {
                if (event.key === "Escape") { event.stopPropagation(); onCancel(); }
            }}>
            {children}
        </div>
    </div>, document.querySelector("[data-landfill-overlay]") ?? document.body);
}

export function PlatSurveyProgress({ progress }: { progress: number }) {
    const label = progress >= 98 ? "Preparing survey results" :
        progress >= 94 ? "Sampling corner terrain" :
        progress >= 90 ? "Sampling edge terrain" : "Mapping nearby features";
    return <ProgressGauge label={label} percent={progress} detail={`${progress}%`} />;
}

export function ProgressGauge({ label, percent, detail, threshold }: {
    label: string; percent?: number; detail: string; threshold?: { percent: number; label: string; status?: string };
}) {
    const width = percent === undefined ? undefined : Math.max(0, Math.min(100, percent));
    const thresholdWidth = threshold ? `${Math.max(0, Math.min(100, threshold.percent))}%` : undefined;
    return <div className={styles.gauge}>
        <div className={styles.gaugeLabel}><span>{label}</span><strong>{detail}</strong></div>
        <div className={styles.gaugeTrack} role="progressbar" aria-label={label}
            aria-valuemin={0} aria-valuemax={100} aria-valuenow={width === undefined ? undefined : Math.round(width)}
            aria-valuetext={threshold ? [detail, threshold.label, threshold.status].filter(Boolean).join(". ") : detail}>
            <div className={width === undefined ? styles.gaugeWorking : styles.gaugeFill}
                style={width === undefined ? undefined : { width: `${width}%` }} />
            {threshold && <span className={styles.gaugeThreshold}
                style={{ width: thresholdWidth }} aria-hidden="true" />}
        </div>
        {threshold && <div className={styles.gaugeThresholdCaption}>
            <small className={styles.gaugeMinimumLabel} style={{ width: thresholdWidth }}>{threshold.label}</small>
            {threshold.status && <small className={styles.gaugeThresholdStatus}>{threshold.status}</small>}
        </div>}
    </div>;
}


