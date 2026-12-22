export function getViewport() {
    const documentWidth = document.documentElement.clientWidth;
    const documentHeight = document.documentElement.clientHeight;
    return {
        width: documentWidth > 0 ? Math.min(window.innerWidth, documentWidth) : window.innerWidth,
        height: documentHeight > 0 ? Math.min(window.innerHeight, documentHeight) : window.innerHeight,
    };
}

export function keepOnScreen(x: number, y: number, width: number, height: number, margin = 8) {
    const viewport = getViewport();
    const right = Math.max(margin, viewport.width - width - margin);
    const bottom = Math.max(margin, viewport.height - height - margin);
    return { x: Math.min(right, Math.max(margin, x)), y: Math.min(bottom, Math.max(margin, y)) };
}
