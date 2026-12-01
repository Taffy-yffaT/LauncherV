import { createLoadingIndicator } from "./loading-indicator.js";

const params = new URLSearchParams(location.search);
const themeBase = params.get("themeBase");
const mode = params.get("mode");
const variant = params.get("variant");
const language = params.get("lang");
const canvas = document.getElementById("scene");
const bridge = window.chrome?.webview;
const post = (type, details = {}) => bridge?.postMessage({
  source: "launcher-theme-player", schemaVersion: 1, type, mode, ...details,
});
const errorMessage = (error) => error instanceof Error ? error.message : String(error);

if (["en", "ja", "zh-CN", "zh-Hant"].includes(language)) document.documentElement.lang = language;
const indicator = mode === "game" ? createLoadingIndicator(variant, themeBase) : null;
let rendererStop;
let stopped = false;
let firstFrame = false;

function onFirstFrame() {
  if (firstFrame || stopped) return;
  firstFrame = true;
  indicator?.show();
  post("firstFrame");
}

function onVisibilityChanged() {
  indicator?.setSuspended(document.hidden);
  post("visibility", { hidden: document.hidden });
}

function onHostMessage(event) {
  if (event.data?.type === "loadingStatus") indicator?.setStatus(event.data);
}

function stop() {
  if (stopped) return;
  stopped = true;
  rendererStop?.();
  bridge?.removeEventListener("message", onHostMessage);
  document.removeEventListener("visibilitychange", onVisibilityChanged);
  indicator?.stop();
}

window.stopThemePlayback = stop;
window.addEventListener("pagehide", stop, { once: true });
window.addEventListener("error", (event) => {
  if (!stopped && event instanceof ErrorEvent) post("error", { message: event.message });
});
window.addEventListener("unhandledrejection", (event) => {
  if (!stopped) post("error", { message: errorMessage(event.reason) });
});
bridge?.addEventListener("message", onHostMessage);
document.addEventListener("visibilitychange", onVisibilityChanged);
onVisibilityChanged();

try {
  // A bad renderer must not take down the unrelated editions' module graphs.
  switch (variant) {
    case "iv": {
      const { startIvThemePlayback } = await import("./iv-renderer.js");
      if (!stopped) rendererStop = startIvThemePlayback(canvas, themeBase, mode, onFirstFrame);
      break;
    }
    case "v":
    case "v-legacy": {
      const { startVThemePlayback } = await import("./v-renderer.js");
      if (!stopped) rendererStop = startVThemePlayback(canvas, themeBase, mode, onFirstFrame, indicator);
      break;
    }
    case "v-new":
    case "ol": {
      const { startEditionThemePlayback } = await import("./edition-renderers.js");
      if (!stopped) rendererStop = startEditionThemePlayback(canvas, themeBase, mode, variant, onFirstFrame, indicator);
      break;
    }
    case "vi": {
      const { startViThemePlayback } = await import("./vi-renderer.js");
      if (!stopped) rendererStop = startViThemePlayback(canvas, themeBase, mode, onFirstFrame);
      break;
    }
    default:
      throw new Error(`Unsupported theme variant: ${variant}`);
  }
} catch (error) {
  if (!stopped) post("error", { message: errorMessage(error) });
  stop();
}
