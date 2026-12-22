import React from "react";
import { ModRegistrar } from "cs2/modding";
import {
    LandfillLifecycleUI, TopLandfillLauncher, UnifiedLandfillLauncher,
    type NativeToolButton, type NativeLandfillToolbar,
} from "mods/landfill-lifecycle";

const register: ModRegistrar = (moduleRegistry) => {
    let ToolButton: NativeToolButton | undefined;
    let selectedToolbar: NativeLandfillToolbar | undefined;
    try {
        ToolButton = moduleRegistry.get?.("game-ui/game/components/tool-options/tool-button/tool-button.tsx", "ToolButton");
        selectedToolbar = moduleRegistry.get?.(
            "game-ui/game/components/selected-info-panel/selected-info-panel.module.scss", "classes");
    } catch {
        // The fixed controls and fallback icons are still usable if the native modules move.
    }
    moduleRegistry.append("Game", () => <LandfillLifecycleUI ToolButton={ToolButton} selectedToolbar={selectedToolbar} />);
    moduleRegistry.append("GameTopLeft", TopLandfillLauncher);
    moduleRegistry.append("UniversalModMenu", UnifiedLandfillLauncher);
};

export default register;
