import { useEffect, useLayoutEffect, useRef, type MouseEvent as ReactMouseEvent } from "react";

import { getViewport, keepOnScreen } from "./landfill-viewport";

type Position = { x: number; y: number };
type Drag = { startX: number; startY: number; origin: Position };

export function useWindowDrag(initial: Position) {
    const ref = useRef<HTMLElement | null>(null);
    const home = useRef(initial);
    const position = useRef(initial);
    const drag = useRef<Drag | null>(null);

    const showPosition = (next: Position) => {
        position.current = next;
        const element = ref.current;
        if (element) {
            element.style.left = `${next.x}px`;
            element.style.top = `${next.y}px`;
            const scroller = element.querySelector<HTMLElement>("[data-landfill-scroll]");
            if (scroller) {
                const viewport = getViewport();
                const chrome = element.offsetHeight - scroller.offsetHeight;
                const available = viewport.height - next.y - chrome - 10;
                scroller.style.maxHeight = `${Math.max(0, Math.min(viewport.height * 0.70, available))}px`;
            }
        }
    };

    const keepInViewport = (next: Position) => {
        const element = ref.current;
        if (!element) return;
        const viewport = getViewport();
        element.style.maxWidth = `${Math.max(0, viewport.width - 16)}px`;
        showPosition(keepOnScreen(next.x, next.y, element.offsetWidth, Math.min(260, viewport.height - 16), 8));
    };

    useLayoutEffect(() => { keepInViewport(position.current); });
    useEffect(() => {
        const resize = () => keepInViewport(position.current);
        const move = (event: MouseEvent) => {
            const active = drag.current;
            const element = ref.current;
            if (!active || !element) return;
            keepInViewport({
                x: active.origin.x + event.clientX - active.startX,
                y: active.origin.y + event.clientY - active.startY,
            });
        };
        const stop = () => { drag.current = null; };
        window.addEventListener("mousemove", move);
        window.addEventListener("mouseup", stop);
        window.addEventListener("blur", stop);
        window.addEventListener("resize", resize);
        return () => {
            window.removeEventListener("mousemove", move);
            window.removeEventListener("mouseup", stop);
            window.removeEventListener("blur", stop);
            window.removeEventListener("resize", resize);
        };
    }, []);

    const startDrag = (event: ReactMouseEvent<HTMLDivElement>) => {
        if (event.button !== 0 || (event.target as HTMLElement).closest("button")) return;
        drag.current = { startX: event.clientX, startY: event.clientY, origin: position.current };
        event.preventDefault();
    };
    const resetPosition = (event: ReactMouseEvent<HTMLDivElement>) => {
        if ((event.target as HTMLElement).closest("button")) return;
        drag.current = null;
        keepInViewport(home.current);
    };

    return { ref, position: position.current, startDrag, resetPosition };
}


