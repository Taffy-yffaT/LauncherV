export function startViThemePlayback(hostCanvas, rawThemeBase, requestedMode, onFirstFrame) {
  "use strict";

  const SCENE_IDS = Object.freeze(["00", ...Array.from({ length: 35 }, (_, i) => String(i + 2).padStart(2, "0"))]);
  const MAX_DELTA_MS = 250;
  const MAX_INDEX_BYTES = 128 * 1024;
  const MAX_SCENE_BYTES = 1024 * 1024;
  const MAX_TEXTURE_BYTES = 24 * 1024 * 1024;
  const MAX_SCENE_NODES = 500_000;
  const MAX_SCENE_DEPTH = 64;
  const MAX_IMAGE_OBJECTS = 64;
  const MAX_SCENE_PIXELS = 80_000_000;
  const ID_SET = new Set(["00", ...Array.from({ length: 36 }, (_, i) => String(i + 1).padStart(2, "0"))]);
  const canvas = hostCanvas;
  const ctx = canvas.getContext("2d", { alpha: false });
  const cache = new Map();
  const identity = [1, 0, 0, 1, 0, 0];

  let mode = "";
  let themeBase = null;
  let indexById = new Map();
  let currentScene = null;
  let currentSceneId = "";
  let nextScene = null;
  let elapsedSeconds = 0;
  let lastTimestamp = null;
  let terminalFramePresented = false;
  let waitingForNext = false;
  let rafId = 0;
  let stopped = false;
  let firstFrame = false;
  let resizeObserver = null;

  const clamp = (value, upper) => Math.min(upper, Math.max(0, value));
  const lerp = (a, b, weight) => a + (b - a) * weight;
  const tween = (a, b, weight) => a.map((value, index) => lerp(value, b[index], weight));
  const cssColor = (color) => `rgba(${color[0]}, ${color[1]}, ${color[2]}, ${color[3] / 255})`;

  function postHostMessage(type, details = {}) {
    const bridge = window.chrome && window.chrome.webview;
    if (!bridge || typeof bridge.postMessage !== "function") return false;
    bridge.postMessage({ source: "launcher-theme-player", schemaVersion: 1, type, mode, ...details });
    return true;
  }

  function fail(error) {
    if (stopped) return;
    stop();
    const message = error instanceof Error ? error.message : String(error);
    postHostMessage("error", { message });
  }

  function parseThemeBase(raw) {
    if (!raw) throw new Error("缺少 themeBase 参数。");
    let base;
    try {
      base = new URL(raw);
    } catch {
      throw new Error("themeBase 不是有效 URL。");
    }
    if (base.protocol !== "https:" || base.hostname !== "theme-assets.local" || base.port ||
        base.username || base.password || base.pathname !== "/" || base.search || base.hash) {
      throw new Error("themeBase 必须是 https://theme-assets.local/ 根地址。");
    }
    return base;
  }

  function assetUrl(relativePath) {
    if (typeof relativePath !== "string" || relativePath.startsWith("/") ||
        relativePath.split("/").some((part) => !part || part === "." || part === "..") ||
        !/^[a-z0-9._/-]+$/i.test(relativePath)) {
      throw new Error("主题资源路径无效。");
    }
    const url = new URL(relativePath, themeBase);
    if (url.origin !== "https://theme-assets.local" || !url.pathname.startsWith(themeBase.pathname) ||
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
      cache: "default",
      headers: { Accept: accept },
    });
    if (!response.ok) throw new Error(`素材请求失败：${relativePath} (${response.status})`);
    const bytes = await response.arrayBuffer();
    if (bytes.byteLength === 0 || bytes.byteLength > limit) throw new Error(`素材大小超限：${relativePath}`);
    return { bytes, contentType: (response.headers.get("content-type") || "").split(";", 1)[0].trim().toLowerCase() };
  }

  async function fetchJson(relativePath, limit) {
    const { bytes, contentType } = await fetchBytes(relativePath, limit, "application/json");
    if (contentType !== "application/json" && !contentType.endsWith("+json")) {
      throw new Error(`JSON 素材类型无效：${relativePath}`);
    }
    let value;
    try {
      value = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(bytes));
    } catch {
      throw new Error(`JSON 素材无法解析：${relativePath}`);
    }
    return value;
  }

  function countJsonNodes(root) {
    const pending = [[root, 0]];
    let visited = 0;
    while (pending.length) {
      const [value, depth] = pending.pop();
      if (++visited > MAX_SCENE_NODES || depth > MAX_SCENE_DEPTH) {
        throw new Error("场景 JSON 复杂度超出限制。");
      }
      if (value && typeof value === "object") {
        const children = Array.isArray(value) ? value : Object.values(value);
        for (const child of children) pending.push([child, depth + 1]);
      }
    }
  }

  function validateIndex(index) {
    if (!Array.isArray(index) || index.length !== 37) throw new Error("VI 场景索引格式无效。");
    const map = new Map();
    for (const record of index) {
      const id = record && record.refs && record.refs.id;
      const expectedCount = id === "00" ? 373 : 241;
      if (!ID_SET.has(id) || map.has(id) || record.fps !== 30 || record.count !== expectedCount ||
          !Array.isArray(record.stage) || record.stage.length !== 4 ||
          record.stage.some((value, index) => !Number.isFinite(value) || value !== [0, 2560, 0, 1440][index])) {
        throw new Error(`VI 场景索引条目无效：${String(id)}`);
      }
      map.set(id, record);
    }
    if (map.size !== 37 || !map.has("01")) throw new Error("VI 场景索引缺少必需条目。");
    return map;
  }

  function validateScene(scene, id, indexRecord) {
    if (!scene || scene.refs?.id !== id || scene.count !== indexRecord.count || scene.fps !== indexRecord.fps ||
        !Array.isArray(scene.stage) || scene.stage.length !== 4 ||
        scene.stage.some((value, index) => !Number.isFinite(value) || value !== indexRecord.stage[index]) ||
        !scene.objects || typeof scene.objects !== "object" || Array.isArray(scene.objects)) {
      throw new Error(`场景数据与索引不匹配：${id}`);
    }
    countJsonNodes(scene);
    const objectEntries = Object.entries(scene.objects);
    if (objectEntries.length === 0 || objectEntries.length > 512 ||
        !Object.prototype.hasOwnProperty.call(scene.objects, String(scene.root))) {
      throw new Error(`场景对象表无效：${id}`);
    }
    const imageEntries = objectEntries.filter(([, object]) => object?.kind === "image");
    if (imageEntries.length > MAX_IMAGE_OBJECTS) throw new Error(`场景纹理数量超限：${id}`);
    for (const [key, object] of objectEntries) {
      if (!object || !["shape", "sprite", "image"].includes(object.kind)) {
        throw new Error(`场景对象类型无效：${id}/${key}`);
      }
      if (object.kind === "image") {
        if (typeof object.url !== "string" || !new RegExp(`^${id}/[a-z0-9]+\\.webp$`, "i").test(object.url) ||
            !Number.isFinite(object.width) || !Number.isFinite(object.height) || object.width <= 0 || object.height <= 0) {
          throw new Error(`场景纹理引用无效：${id}/${key}`);
        }
      } else if (object.kind === "shape") {
        if (!Array.isArray(object.fills) || !Array.isArray(object.lines)) {
          throw new Error(`场景形状结构无效：${id}/${key}`);
        }
      } else if (!Array.isArray(object.frames) || object.frames.length === 0 || object.frames.length > 4096) {
        throw new Error(`场景动画帧结构无效：${id}/${key}`);
      }
    }
    return imageEntries;
  }

  function isWebp(bytes) {
    if (bytes.byteLength < 12) return false;
    const view = new DataView(bytes);
    return view.getUint32(0, false) === 0x52494646 && view.getUint32(8, false) === 0x57454250;
  }

  async function fetchBitmap(relativePath) {
    const { bytes, contentType } = await fetchBytes(`media/scenes-v2/${relativePath}`, MAX_TEXTURE_BYTES, "image/webp");
    if ((contentType && contentType !== "image/webp" && contentType !== "application/octet-stream") || !isWebp(bytes)) {
      throw new Error(`纹理不是有效 WebP：${relativePath}`);
    }
    return createImageBitmap(new Blob([bytes], { type: "image/webp" }));
  }

  function releaseScene(scene) {
    if (!scene) return;
    for (const object of Object.values(scene.objects || {})) {
      if (object?.kind === "image" && object.picture && typeof object.picture.close === "function") {
        object.picture.close();
        object.picture = null;
      }
      if (object?.kind === "image") object.pattern = null;
    }
  }

  function loadScene(id) {
    if (!SCENE_IDS.includes(id)) return Promise.reject(new Error(`不允许播放的场景 ID：${id}`));
    const existing = cache.get(id);
    if (existing) return existing.promise;

    const entry = { scene: null, promise: null };
    entry.promise = (async () => {
      const record = indexById.get(id);
      if (!record) throw new Error(`索引中不存在场景：${id}`);
      const scene = await fetchJson(`media/scenes-v2/${id}.json`, MAX_SCENE_BYTES);
      const images = validateScene(scene, id, record);
      const decoded = await Promise.allSettled(images.map(async ([, object]) => {
        const picture = await fetchBitmap(object.url);
        if (picture.width * picture.height <= 0) {
          picture.close();
          throw new Error(`纹理尺寸无效：${object.url}`);
        }
        return [object, picture];
      }));
      const failures = decoded.filter((result) => result.status === "rejected");
      if (failures.length) {
        for (const result of decoded) if (result.status === "fulfilled") result.value[1].close();
        throw failures[0].reason;
      }
      let totalPixels = 0;
      for (const result of decoded) {
        const [object, picture] = result.value;
        totalPixels += picture.width * picture.height;
        object.picture = picture;
      }
      if (totalPixels > MAX_SCENE_PIXELS) {
        releaseScene(scene);
        throw new Error(`场景解码像素总量超限：${id}`);
      }
      entry.scene = scene;
      if (cache.get(id) !== entry) releaseScene(scene);
      return scene;
    })().catch((error) => {
      if (cache.get(id) === entry) cache.delete(id);
      throw error;
    });
    cache.set(id, entry);
    return entry.promise;
  }

  function retainScenes(ids) {
    const keep = new Set(ids.filter(Boolean));
    for (const [id, entry] of cache) {
      if (keep.has(id)) continue;
      cache.delete(id);
      if (entry.scene) releaseScene(entry.scene);
    }
  }

  function sceneDuration(scene) {
    return scene.count / scene.fps;
  }

  function followingSceneId(id) {
    if (mode === "launcher") return null;
    // The website's 00-2 is the exported Scaleform scene 00. Play it once;
    // after that, the game's artwork loop is strictly 02–36.
    if (id === "00") return "02";
    const numeric = Number(id);
    return numeric >= 36 ? "02" : String(numeric + 1).padStart(2, "0");
  }

  function requestFrames() {
    if (rafId || stopped || document.hidden || !currentScene || waitingForNext) return;
    rafId = requestAnimationFrame(onFrame);
  }

  function stopFrames() {
    if (rafId) cancelAnimationFrame(rafId);
    rafId = 0;
    lastTimestamp = null;
  }

  function resizeCanvas() {
    const rect = canvas.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) return;
    const dpr = Math.max(1, Math.min(2, window.devicePixelRatio || 1));
    const width = Math.max(1, Math.round(rect.width * dpr));
    const height = Math.max(1, Math.round(rect.height * dpr));
    if (canvas.width === width && canvas.height === height) return;
    canvas.width = width;
    canvas.height = height;
    drawCurrentFrame();
  }

  function drawCurrentFrame(position = elapsedSeconds * (currentScene?.fps || 0)) {
    if (!currentScene || canvas.width <= 0 || canvas.height <= 0) return;
    const [x0, x1, y0, y1] = currentScene.stage;
    const stageWidth = x1 - x0;
    const stageHeight = y1 - y0;
    const scale = Math.min(canvas.width / stageWidth, canvas.height / stageHeight);
    const width = stageWidth * scale;
    const height = stageHeight * scale;
    const viewport = [(canvas.width - width) / 2, (canvas.height - height) / 2, width, height];
    renderFrame(ctx, currentScene, position, viewport);
  }

  function activateScene(scene, id) {
    const previous = currentScene;
    currentScene = scene;
    currentSceneId = id;
    elapsedSeconds = 0;
    lastTimestamp = null;
    terminalFramePresented = false;
    waitingForNext = false;
    const nextId = followingSceneId(id);
    nextScene = nextId ? { id: nextId, promise: loadScene(nextId) } : null;
    // Observe eager decode errors immediately, rather than leaving an unhandled
    // rejection until the transition actually awaits the same promise.
    if (nextScene) void nextScene.promise.catch(fail);
    retainScenes([id, nextId]);
    if (previous && previous !== scene && !cache.has(previous.refs?.id)) releaseScene(previous);
    postHostMessage("sceneChanged", { sceneId: id === "00" && mode === "game" ? "00-2" : id });
    requestFrames();
  }

  function completeLauncherIntro() {
    stop();
    postHostMessage("completed", { sceneId: "00" });
  }

  async function advanceScene(expectedScene, expectedId) {
    if (waitingForNext || stopped || currentScene !== expectedScene || currentSceneId !== expectedId) return;
    if (mode === "launcher") {
      completeLauncherIntro();
      return;
    }
    if (!nextScene) {
      fail(new Error("游戏加载序列缺少下一场景。"));
      return;
    }
    waitingForNext = true;
    stopFrames();
    const target = nextScene;
    try {
      const scene = await target.promise;
      if (stopped || currentScene !== expectedScene || currentSceneId !== expectedId) return;
      activateScene(scene, target.id);
    } catch (error) {
      fail(error);
    }
  }

  function onFrame(timestamp) {
    rafId = 0;
    if (stopped || document.hidden || !currentScene || waitingForNext) {
      lastTimestamp = null;
      return;
    }

    let deltaMs = 0;
    if (lastTimestamp !== null) {
      const rawDelta = Math.max(0, timestamp - lastTimestamp);
      // A long gap means the rendering loop was throttled or suspended. Rebase
      // on this callback and discard that gap instead of catching up frames.
      deltaMs = rawDelta > MAX_DELTA_MS ? 0 : Math.min(rawDelta, MAX_DELTA_MS);
    }
    lastTimestamp = timestamp;
    elapsedSeconds += deltaMs / 1000;

    const duration = sceneDuration(currentScene);
    if (elapsedSeconds >= duration) {
      if (!terminalFramePresented) {
        terminalFramePresented = true;
        drawCurrentFrame(currentScene.count - 1);
        requestFrames();
      } else {
        void advanceScene(currentScene, currentSceneId);
      }
      return;
    }

    // The renderer interpolates between adjacent exported Scaleform poses.
    // Fractional positions are kept; missed display frames are never replayed.
    drawCurrentFrame(elapsedSeconds * currentScene.fps);
    if (!firstFrame) {
      firstFrame = true;
      onFirstFrame();
    }
    requestFrames();
  }

  function pathFor(records, end, weight) {
    const path = new Path2D();
    for (let index = 0; index < records.length; index++) {
      const [type, ...values] = records[index];
      const next = end && end[index];
      if (next && weight) {
        for (let valueIndex = 0; valueIndex < values.length; valueIndex++) {
          values[valueIndex] = lerp(values[valueIndex], next[valueIndex + 1], weight);
        }
      }
      if (type === "M") path.moveTo(...values);
      else if (type === "L") path.lineTo(...values);
      else if (type === "Q") path.quadraticCurveTo(...values);
      else if (type === "Z") path.closePath();
      else throw new Error(`未知场景路径命令：${String(type)}`);
    }
    return path;
  }

  function bitmapStyle(context, image, matrix, type) {
    if (!image.pattern) image.pattern = new WeakMap();
    let patterns = image.pattern.get(context);
    if (!patterns) image.pattern.set(context, patterns = {});
    const pattern = patterns[type] ??= context.createPattern(image.picture, (type & 1) ? "no-repeat" : "repeat");
    if (!pattern) throw new Error("无法创建 Scaleform 位图图案。");
    pattern.setTransform(new DOMMatrix(matrix).scaleSelf(image.width / image.picture.width, image.height / image.picture.height));
    return pattern;
  }

  function stroke(context, scene, [style, start, end], weight) {
    const [width, color, width2, color2] = style;
    const lineWidth = width2 === undefined ? width : lerp(width, width2, weight);
    if (!lineWidth || typeof color[0] !== "number") return;
    context.strokeStyle = cssColor(color2 ? tween(color, color2, weight) : color);
    context.lineWidth = lineWidth;
    context.lineJoin = context.lineCap = "round";
    context.stroke(pathFor(start, end, weight));
  }

  function paint(context, scene, [style, start, end], weight) {
    const path = pathFor(start, end, weight);
    if (style[0] === "s") {
      context.fillStyle = cssColor(style[2] ? tween(style[1], style[2], weight) : style[1]);
    } else if (style[0] === "b") {
      const [, key, matrix, type, matrix2] = style;
      const image = scene.objects[key];
      if (!image || image.kind !== "image" || !image.picture) throw new Error("场景引用了缺失的位图对象。");
      context.fillStyle = bitmapStyle(context, image, matrix2 ? tween(matrix, matrix2, weight) : matrix, type);
      context.imageSmoothingEnabled = type < 0x42;
    } else if (style[0] === "g") {
      const [, kind, matrixValues, stops, focal, , matrix2] = style;
      const matrix = new DOMMatrix(matrix2 ? tween(matrixValues, matrix2, weight) : matrixValues);
      const transformed = new Path2D();
      transformed.addPath(path, matrix.inverse());
      context.save();
      try {
        context.transform(matrix.a, matrix.b, matrix.c, matrix.d, matrix.e, matrix.f);
        const extent = 16384;
        const gradient = kind === 0x10
          ? context.createLinearGradient(-extent, 0, extent, 0)
          : context.createRadialGradient(focal * extent, 0, 0, 0, 0, extent);
        for (const [at, color, at2, color2] of stops) {
          gradient.addColorStop((at2 === undefined ? at : lerp(at, at2, weight)) / 255,
            cssColor(color2 ? tween(color, color2, weight) : color));
        }
        context.fillStyle = gradient;
        context.fill(transformed);
      } finally {
        context.restore();
      }
      return;
    } else {
      throw new Error(`未知场景填充类型：${String(style[0])}`);
    }
    context.fill(path);
  }

  function shapeMask(scene, object, position, morph, depth = 0) {
    if (depth > MAX_SCENE_DEPTH) throw new Error("场景遮罩嵌套过深。");
    const path = new Path2D();
    if (object.kind === "shape") {
      for (const [, start, end] of object.fills) path.addPath(pathFor(start, end, morph));
    } else if (object.kind === "sprite") {
      const { list, ahead, weight } = sample(object, position);
      for (const entry of list) {
        const { child, matrix, ratio, age } = sampleLayer(entry, ahead, weight, position);
        const childObject = scene.objects[child];
        if (!childObject) throw new Error("场景遮罩引用了缺失对象。");
        path.addPath(shapeMask(scene, childObject, age, ratio, depth + 1), new DOMMatrix(matrix));
      }
    } else {
      path.rect(0, 0, object.width, object.height);
    }
    return path;
  }

  function sample(sprite, position) {
    const frame = Math.floor(position);
    const stop = sprite.frames.length - 1;
    const weight = position - frame;
    return { list: sprite.frames[Math.min(frame, stop)], ahead: weight && frame < stop ? sprite.frames[frame + 1] : null, weight };
  }

  function sampleLayer(entry, ahead, weight, position) {
    const [depth, child, matrix, color, ratio, clip, blend, placed] = entry;
    const next = ahead?.find((item) => item[0] === depth && item[1] === child && item[5] === clip && item[6] === blend && item[7] === placed);
    return {
      depth, child, clip, blend,
      age: Math.max(0, position - placed),
      matrix: next ? tween(matrix, next[2], weight) : matrix,
      alpha: next ? lerp(color[3], next[3][3], weight) : color[3],
      ratio: (next ? lerp(ratio, next[4], weight) : ratio) / 65535,
    };
  }

  function missingPairSkyLayers(root, list, frame) {
    return [[40, 315], [22, 326]].flatMap(([depth, removedAt]) => {
      if (frame < removedAt || list.some((entry) => entry[0] === depth)) return [];
      const last = root.frames[removedAt - 1]?.find((entry) => entry[0] === depth && entry[1] === 2);
      return last ? [last] : [];
    });
  }

  function paintObject(context, scene, object, position, morph = 0, parentBlend = 1, depth = 0) {
    if (depth > MAX_SCENE_DEPTH) throw new Error("场景对象嵌套过深。");
    if (object.kind === "shape") {
      for (const item of object.fills) paint(context, scene, item, morph);
      for (const item of object.lines) stroke(context, scene, item, morph);
      return;
    }
    if (object.kind === "image") {
      if (!object.picture) throw new Error("场景纹理尚未解码。");
      context.drawImage(object.picture, 0, 0, object.width, object.height);
      return;
    }

    const { list, ahead, weight } = sample(object, position);
    const restored = position >= 315 && object === scene.objects[scene.root] &&
      scene.refs?.id === "00" && scene.refs.gfx === "data.rpf@116e5000"
      ? missingPairSkyLayers(object, list, Math.floor(position)) : null;
    let layers = list;
    let stageClip;
    if (restored?.length) {
      layers = [...list, ...restored].sort((a, b) => a[0] - b[0]);
      const [x0, x1, y0, y1] = scene.stage;
      stageClip = new Path2D();
      stageClip.rect(x0, y0, x1 - x0, y1 - y0);
    }
    const clips = [];
    for (const entry of layers) {
      const { depth: layerDepth, child: childId, matrix, alpha, ratio, clip: clipDepth, blend, age } =
        sampleLayer(entry, ahead, weight, position);
      const child = scene.objects[childId];
      if (!child) throw new Error("场景动画引用了缺失对象。");
      if (clipDepth) {
        const path = new Path2D();
        path.addPath(shapeMask(scene, child, age, ratio, depth + 1), new DOMMatrix(matrix));
        clips.push([clipDepth, path]);
        continue;
      }
      if (alpha <= 0) continue;
      const composite = blend === 1 ? parentBlend : blend;
      context.save();
      try {
        for (const [limit, path] of clips) if (limit >= layerDepth) context.clip(path);
        if (stageClip && restored.includes(entry)) context.clip(stageClip);
        context.transform(...matrix);
        context.globalAlpha *= clamp(alpha, 1);
        context.globalCompositeOperation = composite === 14 ? "hard-light" : "source-over";
        paintObject(context, scene, child, age, ratio, composite, depth + 1);
      } finally {
        context.restore();
      }
    }
  }

  function renderFrame(context, scene, position, viewport) {
    const [x0, x1, y0, y1] = scene.stage;
    const [x, y, width, height] = viewport;
    const normalizedPosition = clamp(position, scene.count - 1);
    const sx = width / (x1 - x0);
    const sy = height / (y1 - y0);
    context.save();
    try {
      context.setTransform(...identity);
      context.fillStyle = `rgb(${scene.bg.join(",")})`;
      context.fillRect(0, 0, context.canvas.width, context.canvas.height);
      context.setTransform(sx, 0, 0, sy, x - x0 * sx, y - y0 * sy);
      paintObject(context, scene, scene.objects[scene.root], normalizedPosition);
    } finally {
      context.restore();
    }
  }

  async function start() {
    if (!ctx) throw new Error("当前环境不支持 Canvas 2D。");
    mode = requestedMode;
    if (mode !== "launcher" && mode !== "game") throw new Error("mode 必须是 launcher 或 game。");
    themeBase = parseThemeBase(rawThemeBase);
    indexById = validateIndex(await fetchJson("media/scenes-v2/index.json", MAX_INDEX_BYTES));
    const initial = await loadScene("00");
    if (stopped) return;
    resizeCanvas();
    activateScene(initial, "00");
  }

  function resumeFrames() {
    lastTimestamp = null;
    requestFrames();
  }

  function visibilityChanged() {
    if (document.hidden) stopFrames();
    else resumeFrames();
  }

  function stop() {
    if (stopped) return;
    stopped = true;
    stopFrames();
    resizeObserver?.disconnect();
    document.removeEventListener("visibilitychange", visibilityChanged);
    window.removeEventListener("pageshow", resumeFrames);
    window.removeEventListener("pagehide", stop);
    window.removeEventListener("resize", resizeCanvas);
    retainScenes([]);
    currentScene = null;
    nextScene = null;
  }

  document.addEventListener("visibilitychange", visibilityChanged);
  window.addEventListener("pageshow", resumeFrames);
  window.addEventListener("pagehide", stop);
  window.addEventListener("resize", resizeCanvas, { passive: true });
  if (typeof ResizeObserver === "function") {
    resizeObserver = new ResizeObserver(resizeCanvas);
    resizeObserver.observe(canvas);
  }

  void start().catch(fail);
  return stop;
}
