// The server chooses a fixed artboard. No flow identifiers or form fields
// belong in asset requests, script configuration, or runtime diagnostics.
(async () => {
    const canvas = document.querySelector("canvas[data-scene]");
    const reduced = matchMedia("(prefers-reduced-motion: reduce)");
    if (!canvas || reduced.matches) return;
    let player;
    const stop = () => {
        canvas.hidden = true;
        player?.cleanup();
        player = undefined;
    };
    reduced.addEventListener("change", stop);
    window.addEventListener("pagehide", stop);
    const load = async path => {
        const response = await fetch(path, {
            mode: "same-origin", credentials: "omit", redirect: "error", referrerPolicy: "no-referrer"
        });
        if (!response.ok) throw new Error();
        return response.arrayBuffer();
    };
    try {
        const [buffer, wasm] = await Promise.all([
            load("/art/harbor.riv"), load("/art/rive.wasm"),
            new Promise((resolve, reject) => {
                const script = document.createElement("script");
                script.onload = resolve;
                script.onerror = reject;
                script.referrerPolicy = "no-referrer";
                script.src = "/art/rive.js";
                document.head.append(script);
            })
        ]);
        if (reduced.matches) return;
        rive.RuntimeLoader.setWasmUrl("/art/rive.wasm");
        rive.RuntimeLoader.setWasmFallbackUrl(null);
        rive.RuntimeLoader.setWasmThreadsUrl(null);
        rive.RuntimeLoader.setWasmBinary(wasm);
        player = new rive.Rive({
            buffer, canvas, artboard: canvas.dataset.scene, stateMachines: "Sail",
            autoplay: true, useOffscreenRenderer: false, enableRiveAssetCDN: false,
            shouldDisableRiveListeners: true,
            onLoadError: stop,
            onLoad: () => {
                if (!reduced.matches && player) canvas.hidden = false;
            }
        });
    } catch {
        stop();
    }
})();
