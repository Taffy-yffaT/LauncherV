export function startIvThemePlayback(hostCanvas, rawThemeBase, requestedMode, onFirstFrame) {
  "use strict";

  const MAX_DELTA_MS = 250;
  const MAX_JSON_BYTES = 256 * 1024;
  const MAX_TEXTURE_BYTES = 24 * 1024 * 1024;
  const MAX_SCENE_NODES = 100_000;
  const FADE_MODES = new Set(["NONE", "IN", "OUT", "IN_OUT"]);
  const canvas = hostCanvas;
  const ctx = canvas?.getContext?.("2d", { alpha: false });

  let stopped = false;
  let rafId = 0;
  let lastTimestamp = null;
  let sceneIndex = 0;
  let elapsedMs = 0;
  let terminalFramePresented = false;
  let scenes = [];
  let images = new Map();
  let resizeObserver = null;
  let mode = requestedMode;
  let base = null;
  let completionPosted = false;
  let firstFrame = false;
  let errorPosted = false;

  const clamp = (value, low, high) => Math.min(high, Math.max(low, value));
  const isVector = (value) => Array.isArray(value) && value.length === 2 && value.every(Number.isFinite);
  const lerp = (start, end, amount) => start + (end - start) * amount;

  function post(type, details = {}) {
    const bridge = globalThis.window?.chrome?.webview;
    if (!bridge || typeof bridge.postMessage !== "function") return;
    try {
      bridge.postMessage({ source: "launcher-theme-player", schemaVersion: 1, type, mode, ...details });
    } catch {
      // The host may disappear while the playback page is closing.
    }
  }

  function fail(error) {
    if (stopped || errorPosted) return;
    errorPosted = true;
    stop();
    post("error", { message: error instanceof Error ? error.message : String(error) });
  }

  function parseBase(raw) {
    let value;
    try {
      value = new URL(raw);
    } catch {
      throw new Error("themeBase 不是有效 URL。");
    }
    if (value.protocol !== "https:" || value.hostname !== "theme-assets.local" || value.port ||
        value.username || value.password || value.pathname !== "/" || value.search || value.hash) {
      throw new Error("themeBase 必须是 https://theme-assets.local/ 根地址。");
    }
    return value;
  }

  function assetUrl(relativePath) {
    if (typeof relativePath !== "string" || relativePath.startsWith("/") ||
        relativePath.split("/").some((part) => !part || part === "." || part === "..") ||
        !/^[a-z0-9._/-]+$/i.test(relativePath)) {
      throw new Error("主题资源路径无效。");
    }
    const url = new URL(relativePath, base);
    if (url.origin !== "https://theme-assets.local" || url.pathname !== `/${relativePath}` ||
        url.search || url.hash || url.username || url.password) {
      throw new Error("主题资源路径越过允许的素材源。");
    }
    return url;
  }

  async function fetchBytes(relativePath, limit, accept) {
    const response = await fetch(assetUrl(relativePath), {
      method: "GET",
      mode: "cors",
      credentials: "omit",
      redirect: "error",
      referrerPolicy: "no-referrer",
      headers: { Accept: accept },
    });
    if (!response.ok) throw new Error(`素材请求失败：${relativePath} (${response.status})`);
    const bytes = await response.arrayBuffer();
    if (bytes.byteLength === 0 || bytes.byteLength > limit) throw new Error(`素材大小超限：${relativePath}`);
    return {
      bytes,
      contentType: (response.headers.get("content-type") || "").split(";", 1)[0].trim().toLowerCase(),
    };
  }

  async function fetchJson(relativePath) {
    const { bytes, contentType } = await fetchBytes(relativePath, MAX_JSON_BYTES, "application/json");
    if (contentType !== "application/json" && !contentType.endsWith("+json")) {
      throw new Error(`JSON 素材类型无效：${relativePath}`);
    }
    try {
      return JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(bytes));
    } catch {
      throw new Error(`JSON 素材无法解析：${relativePath}`);
    }
  }

  function isWebp(bytes) {
    if (bytes.byteLength < 12) return false;
    const view = new DataView(bytes);
    return view.getUint32(0, false) === 0x52494646 && view.getUint32(8, false) === 0x57454250;
  }

  async function fetchBitmap(relativePath) {
    const { bytes, contentType } = await fetchBytes(relativePath, MAX_TEXTURE_BYTES, "image/webp");
    if (contentType && contentType !== "image/webp" && contentType !== "application/octet-stream") {
      throw new Error(`纹理类型无效：${relativePath}`);
    }
    if (!isWebp(bytes) || typeof createImageBitmap !== "function") {
      throw new Error(`纹理不是有效 WebP：${relativePath}`);
    }
    const bitmap = await createImageBitmap(new Blob([bytes], { type: "image/webp" }));
    if (!bitmap.width || !bitmap.height) {
      bitmap.close?.();
      throw new Error(`纹理尺寸无效：${relativePath}`);
    }
    return bitmap;
  }

  function countNodes(root) {
    const pending = [root];
    let count = 0;
    while (pending.length) {
      const value = pending.pop();
      if (++count > MAX_SCENE_NODES) throw new Error("时间线 JSON 复杂度超出限制。");
      if (value && typeof value === "object") {
        for (const child of Array.isArray(value) ? value : Object.values(value)) pending.push(child);
      }
    }
  }

  function validateLayer(layer, durationMs) {
    if (!layer || typeof layer.file !== "string" ||
        !/^textures\/[a-z0-9_-]+\.webp$/i.test(layer.file) ||
        ![layer.startTime, layer.endTime, layer.moveTime, layer.scaleTime].every(Number.isFinite) ||
        layer.startTime < 0 || layer.endTime <= layer.startTime || layer.endTime > durationMs ||
        layer.moveTime < 0 || layer.scaleTime < 0 ||
        ![layer.startPos, layer.moveAmount, layer.startSize, layer.scaleAmount].every(isVector)) {
      throw new Error(`时间线图层无效：${layer?.file ?? "unknown"}`);
    }
  }

  function normalizeScene(scene, defaultFadeMs) {
    if (!scene || typeof scene.id !== "string" || !/^(intro|\d{2})$/.test(scene.id)) {
      throw new Error("时间线场景 ID 无效。");
    }
    const nativeParts = scene.segments === undefined ? [scene] : scene.segments;
    if (!Array.isArray(nativeParts) || nativeParts.length === 0 || !Number.isFinite(scene.durationMs)) {
      throw new Error(`时间线场景无效：${scene.id}`);
    }
    const nativeDuration = nativeParts.reduce((sum, part) => sum + Number(part?.durationMs), 0);
    if (!Number.isFinite(nativeDuration) || nativeDuration !== scene.durationMs) {
      throw new Error(`时间线场景时长无效：${scene.id}`);
    }

    let parts = nativeParts;
    const preview = scene.id === "intro" ? scene.previewTiming : null;
    if (preview?.type === "audio-origin-black-preroll") {
      if (!Number.isFinite(preview.visualLeadInMs) || preview.visualLeadInMs <= 0) {
        throw new Error("片头预览 lead-in 无效。");
      }
      parts = [{ durationMs: preview.visualLeadInMs, fade: "NONE", fadeMs: 0, layers: [] }, ...nativeParts];
    }

    let offsetMs = 0;
    const segments = parts.map((part) => {
      const durationMs = Number(part?.durationMs);
      const fade = part?.fade;
      const fadeMs = part?.fadeMs === undefined ? defaultFadeMs : Number(part.fadeMs);
      if (!Number.isFinite(durationMs) || durationMs <= 0 || !FADE_MODES.has(fade) ||
          !Array.isArray(part?.layers) || !Number.isFinite(fadeMs) || fadeMs < 0) {
        throw new Error(`时间线片段无效：${scene.id}`);
      }
      for (const layer of part.layers) validateLayer(layer, durationMs);
      const normalized = { offsetMs, durationMs, fade, fadeMs, layers: part.layers };
      offsetMs += durationMs;
      return normalized;
    });
    return { id: scene.id, durationMs: offsetMs, segments };
  }

  function normalizeTimeline(manifest) {
    countNodes(manifest);
    if (!manifest || !Array.isArray(manifest.scenes) || !manifest.scenes.length ||
        !Number.isFinite(manifest.fadeMs ?? 500) || (manifest.fadeMs ?? 500) < 0) {
      throw new Error("IV 时间线清单无效。");
    }
    const ids = new Set();
    const normalized = manifest.scenes.map((scene) => {
      if (ids.has(scene?.id)) throw new Error(`时间线场景重复：${scene?.id}`);
      ids.add(scene?.id);
      return normalizeScene(scene, Number(manifest.fadeMs ?? 500));
    });
    const playable = mode === "launcher" ? normalized.filter((scene) => scene.id === "intro") :
      normalized.filter((scene) => scene.id !== "intro");
    if (!playable.length || (mode === "launcher" && playable[0].id !== "intro")) {
      throw new Error("IV 时间线缺少可播放场景。");
    }
    return playable;
  }

  function blackAlpha(segment, ms) {
    if (!segment.fadeMs || segment.fade === "NONE") return 0;
    const fromStart = segment.fade === "OUT" ? 1 : ms / segment.fadeMs;
    const fromEnd = segment.fade === "IN" ? 1 : (segment.durationMs - ms) / segment.fadeMs;
    return 1 - Math.min(1, fromStart, fromEnd);
  }

  function resizeCanvas() {
    if (stopped) return;
    const rect = canvas.getBoundingClientRect?.();
    if (!rect || rect.width <= 0 || rect.height <= 0) return;
    const dpr = Math.max(1, Math.min(2, globalThis.devicePixelRatio || 1));
    const width = Math.max(1, Math.round(rect.width * dpr));
    const height = Math.max(1, Math.round(rect.height * dpr));
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
      drawFrame();
    }
  }

  function drawFrame() {
    if (!ctx || !scenes.length || canvas.width <= 0 || canvas.height <= 0) return;
    const scene = scenes[sceneIndex];
    const aspect = 16 / 9;
    const canvasAspect = canvas.width / canvas.height;
    const viewportWidth = canvasAspect > aspect ? canvas.height * aspect : canvas.width;
    const viewportHeight = viewportWidth / aspect;
    const viewportX = (canvas.width - viewportWidth) / 2;
    const viewportY = (canvas.height - viewportHeight) / 2;
    const ms = clamp(elapsedMs, 0, scene.durationMs);
    const segment = scene.segments.find(({ offsetMs, durationMs }) => ms < offsetMs + durationMs) ?? scene.segments.at(-1);
    const localMs = ms - segment.offsetMs;
    const black = blackAlpha(segment, localMs);

    ctx.save();
    try {
      ctx.setTransform(1, 0, 0, 1, 0, 0);
      ctx.globalAlpha = 1;
      ctx.fillStyle = "#000";
      ctx.fillRect(0, 0, canvas.width, canvas.height);
      if (black === 1) return;
      ctx.beginPath();
      ctx.rect(viewportX, viewportY, viewportWidth, viewportHeight);
      ctx.clip();
      for (const layer of segment.layers) {
        if (localMs < layer.startTime || localMs >= layer.endTime) continue;
        const age = localMs - layer.startTime;
        const move = layer.moveTime ? age / (layer.moveTime * 1.5) : 0;
        const scale = layer.scaleTime ? age / (layer.scaleTime * 1.5) : 0;
        const x = (layer.startPos[0] + layer.moveAmount[0] * move) * viewportWidth + viewportX;
        const y = (layer.startPos[1] + layer.moveAmount[1] * move) * viewportHeight + viewportY;
        const width = (layer.startSize[0] + layer.scaleAmount[0] * scale) * viewportWidth;
        const height = (layer.startSize[1] + layer.scaleAmount[1] * scale) * viewportHeight;
        if (width <= 0 || height <= 0) continue;
        const bitmap = images.get(layer.file);
        if (!bitmap) throw new Error(`纹理未加载：${layer.file}`);
        ctx.drawImage(bitmap, x - width / 2, y - height / 2, width, height);
      }
      if (black > 0) {
        ctx.globalAlpha = black;
        ctx.fillStyle = "#000";
        ctx.fillRect(0, 0, canvas.width, canvas.height);
      }
    } finally {
      ctx.restore();
    }
  }

  function requestFrame() {
    if (!stopped && !rafId && !globalThis.document?.hidden) rafId = requestAnimationFrame(onFrame);
  }

  function stopFrames() {
    if (rafId) cancelAnimationFrame(rafId);
    rafId = 0;
    lastTimestamp = null;
  }

  function finishLauncher() {
    stopFrames();
    stopped = true;
    if (!completionPosted) {
      completionPosted = true;
      post("completed");
    }
  }

  function advanceScene() {
    sceneIndex = (sceneIndex + 1) % scenes.length;
    elapsedMs = 0;
    terminalFramePresented = false;
    drawFrame();
  }

  function onFrame(timestamp) {
    rafId = 0;
    if (stopped || globalThis.document?.hidden || !scenes.length) {
      lastTimestamp = null;
      return;
    }
    let delta = 0;
    if (lastTimestamp !== null) {
      const rawDelta = Math.max(0, timestamp - lastTimestamp);
      delta = rawDelta > MAX_DELTA_MS ? 0 : Math.min(rawDelta, MAX_DELTA_MS);
    }
    lastTimestamp = timestamp;
    elapsedMs += delta;

    const scene = scenes[sceneIndex];
    if (elapsedMs >= scene.durationMs) {
      elapsedMs = scene.durationMs;
      if (!terminalFramePresented) {
        terminalFramePresented = true;
        drawFrame();
        requestFrame();
        return;
      }
      if (mode === "launcher") {
        finishLauncher();
        return;
      }
      advanceScene();
      lastTimestamp = timestamp;
      requestFrame();
      return;
    }
    drawFrame();
    if (!firstFrame) {
      firstFrame = true;
      onFirstFrame();
    }
    requestFrame();
  }

  function stop() {
    if (stopped) return;
    stopped = true;
    stopFrames();
    resizeObserver?.disconnect();
    globalThis.window?.removeEventListener?.("resize", resizeCanvas);
    globalThis.document?.removeEventListener?.("visibilitychange", onVisibilityChange);
    globalThis.window?.removeEventListener?.("pagehide", stop);
    for (const bitmap of images.values()) bitmap.close?.();
    images.clear();
  }

  function onVisibilityChange() {
    stopFrames();
    if (!globalThis.document?.hidden && !stopped) requestFrame();
  }

  async function start() {
    if (!ctx) throw new Error("当前环境不支持 Canvas 2D。");
    if (mode !== "launcher" && mode !== "game") throw new Error("mode 必须是 launcher 或 game。");
    base = parseBase(rawThemeBase);
    const manifest = await fetchJson("media/timeline.json");
    scenes = normalizeTimeline(manifest);
    const files = [...new Set(scenes.flatMap((scene) => scene.segments.flatMap((segment) =>
      segment.layers.map((layer) => layer.file))))];
    const loaded = await Promise.all(files.map(async (file) => [file, await fetchBitmap(`media/${file}`)]));
    if (stopped) {
      for (const [, bitmap] of loaded) bitmap.close?.();
      return;
    }
    images = new Map(loaded);
    resizeCanvas();
    drawFrame();
    requestFrame();
  }

  globalThis.window?.addEventListener?.("resize", resizeCanvas, { passive: true });
  globalThis.document?.addEventListener?.("visibilitychange", onVisibilityChange);
  globalThis.window?.addEventListener?.("pagehide", stop);
  if (typeof ResizeObserver === "function") {
    resizeObserver = new ResizeObserver(resizeCanvas);
    resizeObserver.observe(canvas);
  }
  void start().catch(fail);
  return stop;
}
