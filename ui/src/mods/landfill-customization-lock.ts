import { useSyncExternalStore } from "react";

let editorOpen = false;
const listeners = new Set<() => void>();

const subscribe = (listener: () => void) => {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
};
const snapshot = () => editorOpen;

export function setCustomizationLock(open: boolean) {
    if (editorOpen === open) return;
    editorOpen = open;
    for (const listener of listeners) listener();
}

export const useCustomizationLock = () => useSyncExternalStore(subscribe, snapshot);
