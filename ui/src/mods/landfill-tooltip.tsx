import React, { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { getViewport, keepOnScreen } from "./landfill-viewport";
import styles from "./landfill-lifecycle.module.scss";

type Tip = { anchor: HTMLElement; text: string };
type TooltipActions = {
    show: (anchor: HTMLElement, text: string, clicked?: boolean) => void;
    hide: (anchor?: HTMLElement) => void;
};

const TooltipContext = createContext<TooltipActions | null>(null);
const tooltipId = "landfill-lifecycle-tooltip";
export const useTooltip = () => useContext(TooltipContext);

export function TooltipProvider({ children }: { children: React.ReactNode }) {
    const [active, setActive] = useState<Tip | null>(null);
    const current = useRef<HTMLElement | null>(null);
    const openTimer = useRef<ReturnType<typeof setTimeout>>();
    const closeTimer = useRef<ReturnType<typeof setTimeout>>();
    const element = useRef<HTMLDivElement>(null);

    const hide = useCallback((anchor?: HTMLElement) => {
        if (anchor && current.current !== anchor) return;
        clearTimeout(openTimer.current);
        clearTimeout(closeTimer.current);
        current.current = null;
        setActive(null);
    }, []);
    const show = useCallback((anchor: HTMLElement, text: string, clicked = false) => {
        hide();
        current.current = anchor;
        const display = () => {
            if (current.current !== anchor || !document.documentElement.contains(anchor)) return;
            setActive({ anchor, text });
            if (clicked) closeTimer.current = setTimeout(() => hide(anchor), 2000);
        };
        if (clicked) display();
        else openTimer.current = setTimeout(display, 320);
    }, [hide]);
    const actions = useMemo(() => ({ show, hide }), [show, hide]);

    useEffect(() => {
        const dismiss = () => hide();
        const key = (event: KeyboardEvent) => { if (event.key === "Escape") hide(); };
        window.addEventListener("blur", dismiss);
        window.addEventListener("scroll", dismiss, true);
        window.addEventListener("keydown", key);
        return () => {
            clearTimeout(openTimer.current);
            clearTimeout(closeTimer.current);
            window.removeEventListener("blur", dismiss);
            window.removeEventListener("scroll", dismiss, true);
            window.removeEventListener("keydown", key);
        };
    }, [hide]);

    useLayoutEffect(() => {
        if (!active) return;
        const place = () => {
            const box = element.current;
            if (!box || !document.documentElement.contains(active.anchor)) {
                hide(active.anchor);
                return;
            }
            const anchor = active.anchor.getBoundingClientRect();
            const viewport = getViewport();
            const width = Math.max(0, Math.min(248, viewport.width - 16));
            // An explicit width keeps wrapping stable when the tooltip is moved away from the right edge.
            box.style.width = width + "px";
            box.style.maxHeight = Math.max(0, viewport.height - 16) + "px";
            const height = box.getBoundingClientRect().height;
            const preferredTop = anchor.bottom + 8 + height <= viewport.height - 8
                ? anchor.bottom + 8 : anchor.top - height - 8;
            const preferredLeft = anchor.left < viewport.width / 2 ? anchor.left : anchor.right - width;
            const { x, y } = keepOnScreen(preferredLeft, preferredTop, width, height);
            box.style.left = x + "px";
            box.style.top = y + "px";
            box.style.visibility = "visible";
        };
        place();
        const frame = requestAnimationFrame(place);
        active.anchor.setAttribute("aria-describedby", tooltipId);
        window.addEventListener("resize", place);
        return () => {
            cancelAnimationFrame(frame);
            active.anchor.removeAttribute("aria-describedby");
            window.removeEventListener("resize", place);
        };
    }, [active, hide]);

    return <TooltipContext.Provider value={actions}>
        {children}
        {active && <div className={styles.tooltip} ref={element} role="tooltip" id={tooltipId}
            style={{ position: "absolute", top: 0, left: 0, visibility: "hidden", pointerEvents: "none" }}>
            {active.text}
        </div>}
    </TooltipContext.Provider>;
}

export function TooltipText({ tip, children, className }: { tip: string; children: React.ReactNode; className?: string }) {
    const actions = useTooltip();
    const ref = useRef<HTMLSpanElement>(null);
    useEffect(() => {
        const anchor = ref.current;
        return () => { if (anchor) actions?.hide(anchor); };
    }, [actions]);
    return <span ref={ref} className={className}
        onMouseEnter={event => actions?.show(event.currentTarget, tip)}
        onMouseLeave={event => actions?.hide(event.currentTarget)}
        onMouseDown={event => actions?.hide(event.currentTarget)}>
        {children}
    </span>;
}

export function FailureInfo({ reason, label = `Failure reason: ${reason}` }: { reason: string; label?: string }) {
    const tips = useTooltip();
    const anchor = useRef<HTMLButtonElement>(null);
    useEffect(() => {
        const button = anchor.current;
        return () => { if (button) tips?.hide(button); };
    }, [tips, reason]);

    return <button ref={anchor} type="button" className={styles.failureInfo}
        aria-label={label}
        onMouseEnter={event => tips?.show(event.currentTarget, reason)}
        onMouseLeave={event => {
            if (document.activeElement !== event.currentTarget) tips?.hide(event.currentTarget);
        }}
        onFocus={event => tips?.show(event.currentTarget, reason)}
        onBlur={event => tips?.hide(event.currentTarget)}
        onClick={event => tips?.show(event.currentTarget, reason)}
        onKeyDown={event => {
            if (event.key === "Escape") tips?.hide(event.currentTarget);
        }}>
        <span aria-hidden="true">i</span>
    </button>;
}
