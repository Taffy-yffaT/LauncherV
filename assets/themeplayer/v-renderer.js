const STAGE_WIDTH = 1280;
const STAGE_HEIGHT = 720;
const MAX_DELTA_MS = 250;
const MAX_MANIFEST_BYTES = 512 * 1024;
const MAX_IMAGE_BYTES = 32 * 1024 * 1024;
const DEFAULT_DWELL_MS = 14_000;
const DEFAULT_TRANSITION_MS = 850;
const DEFAULT_TWEEN_MS = 42_000;
const PERSPECTIVE_GRID_COLUMNS = 8;
const PERSPECTIVE_GRID_ROWS = 6;
const PERSPECTIVE_TILE_OVERLAP = 2;
const perspectiveSurfaceCache = new WeakMap();

const GEOMETRY_KEYS = new Set(["x", "y", "width", "height", "rotateX", "rotateY"]);
const finite = (value) => typeof value === "number" && Number.isFinite(value);
const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
const lerp = (from, to, amount) => from + (to - from) * amount;
const easeInOut = (value) => value * value * (3 - 2 * value);

export function projectVLayerPoint(layer, u, v, slideX = 0) {
  const rotateX = (layer.rotateX ?? 0) * Math.PI / 180;
  const rotateY = (layer.rotateY ?? 0) * Math.PI / 180;
  const localX = (u - 0.5) * layer.width;
  const localY = (v - 0.5) * layer.height;

  // Match the website renderer's rotateY(-rotateY) rotateX(-rotateX) under
  // its 1280px perspective camera instead of rolling the bitmap in 2D.
  const rotatedY = localY * Math.cos(rotateX);
  const rotatedZ = -localY * Math.sin(rotateX);
  const x = localX * Math.cos(rotateY) - rotatedZ * Math.sin(rotateY);
  const y = rotatedY;
  const z = localX * Math.sin(rotateY) + rotatedZ * Math.cos(rotateY);
  const perspective = STAGE_WIDTH;
  const depthScale = perspective / Math.max(1, perspective - z);
  const cameraX = STAGE_WIDTH / 2 - slideX;
  const cameraY = STAGE_HEIGHT / 2;

  return {
    x: slideX + cameraX + (layer.x + layer.width / 2 + x - cameraX) * depthScale,
    y: cameraY + (layer.y + layer.height / 2 + y - cameraY) * depthScale,
  };
}

const affineMap = (source, target) => {
  const [a, b, c] = source;
  const [u, v, w] = target;
  const firstX = b.x - a.x;
  const firstY = b.y - a.y;
  const secondX = c.x - a.x;
  const secondY = c.y - a.y;
  const determinant = firstX * secondY - secondX * firstY;
  if (Math.abs(determinant) < 1e-8) return null;

  const targetFirstX = v.x - u.x;
  const targetFirstY = v.y - u.y;
  const targetSecondX = w.x - u.x;
  const targetSecondY = w.y - u.y;
  const scaleX = (targetFirstX * secondY - targetSecondX * firstY) / determinant;
  const skewX = (targetSecondX * firstX - targetFirstX * secondX) / determinant;
  const skewY = (targetFirstY * secondY - targetSecondY * firstY) / determinant;
  const scaleY = (targetSecondY * firstX - targetFirstY * secondX) / determinant;
  return [scaleX, skewY, skewX, scaleY,
    u.x - scaleX * a.x - skewX * a.y,
    u.y - skewY * a.x - scaleY * a.y];
};

export function expandPerspectiveTriangle(points, overlap = PERSPECTIVE_TILE_OVERLAP) {
  if (!Array.isArray(points) || points.length !== 3 ||
      !points.every((point) => finite(point?.x) && finite(point?.y)) ||
      !finite(overlap) || overlap < 0) {
    throw new TypeError("透视网格三角形或重叠边界无效。");
  }

  const area = points.reduce((sum, point, index) => {
    const next = points[(index + 1) % points.length];
    return sum + point.x * next.y - next.x * point.y;
  }, 0);
  if (Math.abs(area) < 1e-8 || overlap === 0) return points.map(({ x, y }) => ({ x, y }));

  const orientation = Math.sign(area);
  const lines = points.map((start, index) => {
    const end = points[(index + 1) % points.length];
    const dx = end.x - start.x;
    const dy = end.y - start.y;
    const length = Math.hypot(dx, dy);
    const normal = { x: orientation * dy / length, y: orientation * -dx / length };
    return {
      start: { x: start.x + normal.x * overlap, y: start.y + normal.y * overlap },
      direction: { x: dx, y: dy },
    };
  });

  return points.map((_, index) => {
    const previous = lines[(index + lines.length - 1) % lines.length];
    const current = lines[index];
    const cross = current.direction.x * previous.direction.y -
      current.direction.y * previous.direction.x;
    if (Math.abs(cross) < 1e-8) return { ...points[index] };

    const delta = {
      x: previous.start.x - current.start.x,
      y: previous.start.y - current.start.y,
    };
    const amount = (delta.x * previous.direction.y - delta.y * previous.direction.x) / cross;
    return {
      x: current.start.x + amount * current.direction.x,
      y: current.start.y + amount * current.direction.y,
    };
  });
}

const drawMappedTriangle = (context, image, source, target, alpha) => {
  const transform = affineMap(source, target);
  if (!transform) return;
  const clip = expandPerspectiveTriangle(target);

  context.save();
  context.globalAlpha = alpha;
  // The expanded clip can overlap adjacent tiles. Replace those pixels in the
  // offscreen layer so transparent source pixels and crossfades are not doubled.
  context.globalCompositeOperation = "copy";
  context.beginPath();
  context.moveTo(clip[0].x, clip[0].y);
  context.lineTo(clip[1].x, clip[1].y);
  context.lineTo(clip[2].x, clip[2].y);
  context.closePath();
  context.clip();
  context.transform(...transform);
  context.drawImage(image, 0, 0);
  context.restore();
};

const getPerspectiveSurface = (image) => {
  const cached = perspectiveSurfaceCache.get(image);
  if (cached) return cached;

  const surface = typeof OffscreenCanvas === "function"
    ? new OffscreenCanvas(STAGE_WIDTH, STAGE_HEIGHT)
    : Object.assign(document.createElement("canvas"), { width: STAGE_WIDTH, height: STAGE_HEIGHT });
  const context = surface.getContext("2d");
  if (!context) throw new Error("无法创建 V 场景透视合成画布。");
  const result = { surface, context };
  perspectiveSurfaceCache.set(image, result);
  return result;
};

const drawPerspectiveImage = (context, image, layer, slideX, alpha) => {
  const { surface, context: warpContext } = getPerspectiveSurface(image);
  warpContext.setTransform(1, 0, 0, 1, 0, 0);
  warpContext.globalAlpha = 1;
  warpContext.globalCompositeOperation = "source-over";
  warpContext.clearRect(0, 0, STAGE_WIDTH, STAGE_HEIGHT);
  const sourceVertices = [];
  const targetVertices = [];
  for (let row = 0; row <= PERSPECTIVE_GRID_ROWS; row += 1) {
    const v = row / PERSPECTIVE_GRID_ROWS;
    for (let column = 0; column <= PERSPECTIVE_GRID_COLUMNS; column += 1) {
      const u = column / PERSPECTIVE_GRID_COLUMNS;
      sourceVertices.push({ x: u * image.naturalWidth, y: v * image.naturalHeight });
      targetVertices.push(projectVLayerPoint(layer, u, v, slideX));
    }
  }

  const indexAt = (column, row) => row * (PERSPECTIVE_GRID_COLUMNS + 1) + column;
  const corners = [
    targetVertices[indexAt(0, 0)],
    targetVertices[indexAt(PERSPECTIVE_GRID_COLUMNS, 0)],
    targetVertices[indexAt(PERSPECTIVE_GRID_COLUMNS, PERSPECTIVE_GRID_ROWS)],
    targetVertices[indexAt(0, PERSPECTIVE_GRID_ROWS)],
  ];
  warpContext.save();
  warpContext.beginPath();
  warpContext.moveTo(corners[0].x, corners[0].y);
  for (const point of corners.slice(1)) warpContext.lineTo(point.x, point.y);
  warpContext.closePath();
  warpContext.clip();
  for (let row = 0; row < PERSPECTIVE_GRID_ROWS; row += 1) {
    for (let column = 0; column < PERSPECTIVE_GRID_COLUMNS; column += 1) {
      const topLeft = indexAt(column, row);
      const topRight = topLeft + 1;
      const bottomLeft = topLeft + PERSPECTIVE_GRID_COLUMNS + 1;
      const bottomRight = bottomLeft + 1;
      drawMappedTriangle(warpContext, image,
        [sourceVertices[topLeft], sourceVertices[topRight], sourceVertices[bottomRight]],
        [targetVertices[topLeft], targetVertices[topRight], targetVertices[bottomRight]], 1);
      drawMappedTriangle(warpContext, image,
        [sourceVertices[topLeft], sourceVertices[bottomRight], sourceVertices[bottomLeft]],
        [targetVertices[topLeft], targetVertices[bottomRight], targetVertices[bottomLeft]], 1);
    }
  }
  warpContext.restore();
  context.save();
  context.globalAlpha = alpha;
  context.drawImage(surface, 0, 0);
  context.restore();
};

export function startVThemePlayback(hostCanvas, rawThemeBase, requestedMode, onFirstFrame, indicator) {
  const canvas = hostCanvas;
  const context = canvas?.getContext?.("2d", { alpha: false });
  const cache = new Map();
  const listeners = [];
  let themeBase;
  let manifest;
  let mode = requestedMode;
  let order = [];
  let sceneIndex = 0;
  let currentScene = null;
  let nextScene = null;
  let sceneElapsed = 0;
  let lastTimestamp = null;
  let rafId = 0;
  let stopped = false;
  let advancing = false;
  let firstFrame = false;
  let resizeObserver = null;

  const post = (type, details = {}) => {
    const bridge = globalThis.chrome?.webview;
    if (bridge && typeof bridge.postMessage === "function") {
      bridge.postMessage({ source: "launcher-theme-player", schemaVersion: 1, type, mode, ...details });
    }
  };

  const stopFrames = () => {
    if (rafId) cancelAnimationFrame(rafId);
    rafId = 0;
  };

  const fail = (error) => {
    if (stopped) return;
    stop();
    post("error", { message: error instanceof Error ? error.message : String(error) });
  };

  const parseBase = (value) => {
    let base;
    try {
      base = new URL(value || "");
    } catch {
      throw new Error("themeBase 不是有效 URL。");
    }
    if (base.protocol !== "https:" || base.hostname !== "theme-assets.local" || base.port ||
        base.username || base.password || base.pathname !== "/" || base.search || base.hash) {
      throw new Error("themeBase 必须是 https://theme-assets.local/ 根地址。");
    }
    return base;
  };

  const assetUrl = (relativePath) => {
    if (typeof relativePath !== "string" || relativePath.length === 0 || relativePath.startsWith("/") ||
        relativePath.split("/").some((part) => !part || part === "." || part === "..") ||
        !/^[a-z0-9._/-]+$/i.test(relativePath)) {
      throw new Error(`主题资源路径无效：${relativePath}`);
    }
    const url = new URL(relativePath, themeBase);
    if (url.origin !== "https://theme-assets.local" || url.pathname.startsWith("//") ||
        url.search || url.hash || url.username || url.password) {
      throw new Error("主题资源路径越过允许的素材源。");
    }
    return url;
  };

  const fetchJson = async (relativePath) => {
    const response = await fetch(assetUrl(relativePath), {
      method: "GET",
      mode: "cors",
      credentials: "omit",
      redirect: "error",
      referrerPolicy: "no-referrer",
      headers: { Accept: "application/json" },
    });
    if (!response.ok) throw new Error(`主题清单请求失败：${response.status}`);
    const bytes = await response.arrayBuffer();
    if (bytes.byteLength === 0 || bytes.byteLength > MAX_MANIFEST_BYTES) {
      throw new Error("主题清单大小超限。");
    }
    const contentType = (response.headers.get("content-type") || "").split(";", 1)[0].trim().toLowerCase();
    if (contentType && contentType !== "application/json" && !contentType.endsWith("+json")) {
      throw new Error("主题清单类型无效。");
    }
    return JSON.parse(new TextDecoder().decode(bytes));
  };

  const loadImage = (relativePath) => {
    const url = assetUrl(relativePath);
    if (!url.pathname.toLowerCase().endsWith(".webp")) {
      throw new Error(`只允许加载 WebP 素材：${relativePath}`);
    }
    const key = url.href;
    if (cache.has(key)) return cache.get(key);
    const image = new Image();
    image.decoding = "async";
    const promise = new Promise((resolve, reject) => {
      image.onload = () => {
        if (!image.naturalWidth || !image.naturalHeight) reject(new Error(`WebP 素材为空：${relativePath}`));
        else resolve(image);
      };
      image.onerror = () => reject(new Error(`WebP 素材加载失败：${relativePath}`));
    });
    cache.set(key, promise);
    image.src = url.href;
    void promise.catch(() => cache.delete(key));
    return promise;
  };

  const validatePath = (file) => {
    if (typeof file !== "string" || !file.toLowerCase().endsWith(".webp")) {
      throw new Error(`场景层必须是 WebP：${file}`);
    }
    return file;
  };

  const normalizeVector = (value, fallback, sceneId, layerIndex) => {
    const source = value ?? fallback;
    if (!source || typeof source !== "object" || Array.isArray(source)) {
      throw new Error(`场景变换无效：${sceneId}/${layerIndex}`);
    }
    const vector = { ...fallback };
    for (const [key, item] of Object.entries(source)) {
      if (!GEOMETRY_KEYS.has(key) || !finite(item) ||
          ((key === "width" || key === "height") && item <= 0)) {
        throw new Error(`场景变换无效：${sceneId}/${layerIndex}`);
      }
      vector[key] = item;
    }
    return vector;
  };

  const normalizeManifest = (value) => {
    if (!value || value.version !== 1 || !Array.isArray(value.scenes)) {
      throw new Error("不支持的 V 启动场景清单。");
    }
    const stage = value.stage ?? { width: STAGE_WIDTH, height: STAGE_HEIGHT };
    if (stage.width !== STAGE_WIDTH || stage.height !== STAGE_HEIGHT) {
      throw new Error("V 启动场景必须使用 1280x720 舞台。");
    }
    const sceneMap = new Map();
    for (const scene of value.scenes) {
      if (!scene || typeof scene.id !== "string" || sceneMap.has(scene.id) ||
          !Array.isArray(scene.layers) || scene.layers.length === 0) {
        throw new Error(`场景清单项无效：${scene?.id ?? "unknown"}`);
      }
      const layers = scene.layers.map((layer, layerIndex) => {
        if (!layer || typeof layer !== "object") throw new Error(`场景层无效：${scene.id}/${layerIndex}`);
        const file = validatePath(layer.file);
        const from = normalizeVector({
          x: layer.x,
          y: layer.y,
          width: layer.width,
          height: layer.height,
          rotateX: layer.rotateX ?? 0,
          rotateY: layer.rotateY ?? 0,
        }, {
          x: layer.x,
          y: layer.y,
          width: layer.width,
          height: layer.height,
          rotateX: layer.rotateX ?? 0,
          rotateY: layer.rotateY ?? 0,
        }, scene.id, layerIndex);
        const to = normalizeVector(layer.to, from, scene.id, layerIndex);
        return { file, from, to, image: null };
      });
      sceneMap.set(scene.id, { id: scene.id, layers });
    }
    const openingScene = value.openingScene ?? "beach";
    if (!sceneMap.has(openingScene)) throw new Error("缺少开场备用场景。");

    const timing = value.timing ?? {};
    const dwellMs = Number(timing.dwellSeconds ?? DEFAULT_DWELL_MS / 1000) * 1000;
    const transitionMs = Number(timing.transitionSeconds ?? DEFAULT_TRANSITION_MS / 1000) * 1000;
    const tweenMs = Number(timing.layerTweenSeconds ?? DEFAULT_TWEEN_MS / 1000) * 1000;
    if (![dwellMs, transitionMs, tweenMs].every((item) => finite(item) && item > 0) || transitionMs >= dwellMs) {
      throw new Error("启动场景动画时序无效。");
    }

    const orders = Array.isArray(value.orders) ? value.orders : [];
    if (orders.length === 0 || !Array.isArray(orders[0]) || orders[0].length === 0) {
      throw new Error("场景清单缺少 order。");
    }
    for (const group of orders) {
      if (!Array.isArray(group) || group.some((id) => typeof id !== "string" || !sceneMap.has(id))) {
        throw new Error("场景 order 引用了不存在的场景。");
      }
    }
    return { sceneMap, orders, openingScene, hud: value.hud, timing: { dwellMs, transitionMs, tweenMs } };
  };

  const loadAuthoredImage = async (file) => {
    if (!file.startsWith("images/")) return loadImage(`media/${file}`);
    const relative = file.slice("images/".length);
    // Current source packages keep this tree under story-scenes. Older valid
    // packages also used media/images or a root images folder.
    try { return await loadImage(`media/story-scenes/${relative}`); }
    catch { }
    try { return await loadImage(`media/${file}`); }
    catch { return loadImage(file); }
  };

  const prepareScene = async (scene) => {
    await Promise.all(scene.layers.map(async (layer) => {
      layer.image = await loadAuthoredImage(layer.file);
    }));
    return scene;
  };

  const getScene = async (id) => {
    const scene = manifest.sceneMap.get(id);
    if (!scene) throw new Error(`场景不存在：${id}`);
    if (!scene.ready) scene.ready = prepareScene(scene);
    await scene.ready;
    return scene;
  };

  const resize = () => {
    if (!canvas) return;
    const rect = canvas.getBoundingClientRect?.();
    const cssWidth = Math.max(1, Math.round(rect?.width || canvas.clientWidth || STAGE_WIDTH));
    const cssHeight = Math.max(1, Math.round(rect?.height || canvas.clientHeight || STAGE_HEIGHT));
    const pixelRatio = Math.min(2, Math.max(1, globalThis.devicePixelRatio || 1));
    const width = Math.round(cssWidth * pixelRatio);
    const height = Math.round(cssHeight * pixelRatio);
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
    }
  };

  const drawLayer = (layer, timeMs, slideX, alpha) => {
    const from = layer.from;
    const to = layer.to;
    // Match the reference web player's linear per-layer tween clock.
    const amount = clamp(timeMs / manifest.timing.tweenMs, 0, 1);
    const y = lerp(from.y, to.y, amount);
    const width = from.width;
    const height = from.height;
    const geometry = {
      x: lerp(from.x, to.x, amount),
      y,
      width,
      height,
      rotateX: lerp(from.rotateX, to.rotateX, amount),
      rotateY: lerp(from.rotateY, to.rotateY, amount),
    };

    if (geometry.rotateX === 0 && geometry.rotateY === 0) {
      context.save();
      context.globalAlpha = alpha;
      context.drawImage(layer.image, geometry.x + slideX, y, width, height);
      context.restore();
      return;
    }

    drawPerspectiveImage(context, layer.image, geometry, slideX, alpha);
  };

  const drawScene = (scene, timeMs, slideX = 0, alpha = 1) => {
    for (const layer of scene.layers) drawLayer(layer, timeMs, slideX, alpha);
  };

  const drawFrame = () => {
    resize();
    const width = canvas.width;
    const height = canvas.height;
    context.setTransform(1, 0, 0, 1, 0, 0);
    context.fillStyle = "#000";
    context.fillRect(0, 0, width, height);
    if (!currentScene || width <= 0 || height <= 0) return;

    const scale = Math.min(width / STAGE_WIDTH, height / STAGE_HEIGHT);
    const offsetX = (width - STAGE_WIDTH * scale) / 2;
    const offsetY = (height - STAGE_HEIGHT * scale) / 2;
    context.save();
    context.translate(offsetX, offsetY);
    context.scale(scale, scale);

    const { dwellMs, transitionMs } = manifest.timing;
    const transitionStart = dwellMs - transitionMs;
    if (mode === "game" && nextScene && sceneElapsed >= transitionStart) {
      const progress = clamp((sceneElapsed - transitionStart) / transitionMs, 0, 1);
      const eased = easeInOut(progress);
      const direction = sceneIndex % 2 === 0 ? -1 : 1;
      drawScene(currentScene, sceneElapsed, direction * eased * STAGE_WIDTH, 1 - eased);
      drawScene(nextScene, 0, -direction * (1 - eased) * STAGE_WIDTH, eased);
    } else {
      drawScene(currentScene, sceneElapsed, 0, 1);
    }
    context.restore();
  };

  const advanceGameScene = async () => {
    const nextId = order[(sceneIndex + 1) % order.length];
    const scene = await getScene(nextId);
    if (stopped) return;
    sceneIndex = (sceneIndex + 1) % order.length;
    currentScene = scene;
    nextScene = null;
    sceneElapsed %= manifest.timing.dwellMs;
    // Decode the upcoming scene while this one keeps moving.
    prepareNextScene();
  };

  const prepareNextScene = () => {
    const current = sceneIndex;
    void getScene(order[(current + 1) % order.length]).then((scene) => {
      if (!stopped && sceneIndex === current) nextScene = scene;
    }).catch(fail);
  };

  const onFrame = async (timestamp) => {
    rafId = 0;
    if (stopped || document.hidden || !currentScene) return;
    const gap = lastTimestamp === null ? 0 : timestamp - lastTimestamp;
    lastTimestamp = timestamp;
    sceneElapsed += gap > MAX_DELTA_MS ? 0 : Math.max(0, gap);

    try {
      if (mode === "launcher") {
        drawFrame();
        if (sceneElapsed >= manifest.timing.dwellMs) {
          stop();
          post("completed");
          return;
        }
      } else {
        if (sceneElapsed >= manifest.timing.dwellMs) {
          advancing = true;
          try { await advanceGameScene(); }
          finally { advancing = false; }
        }
        if (!stopped && !document.hidden) drawFrame();
      }
    } catch (error) {
      fail(error);
      return;
    }
    if (!stopped && !document.hidden && !firstFrame) {
      firstFrame = true;
      if (mode === "game") post("frameDrawn", { sceneId: currentScene.id });
      onFirstFrame();
    }
    schedule();
  };

  const schedule = () => {
    if (!stopped && !advancing && currentScene && !rafId && !document.hidden) rafId = requestAnimationFrame(onFrame);
  };

  const onVisibilityChange = () => {
    if (document.hidden) {
      stopFrames();
      lastTimestamp = null;
    } else {
      lastTimestamp = null;
      schedule();
    }
  };

  const onPageHide = () => stopFrames();
  const onPageShow = () => {
    lastTimestamp = null;
    schedule();
  };

  const stop = () => {
    if (stopped) return;
    stopped = true;
    stopFrames();
    for (const [target, type, listener] of listeners) target.removeEventListener(type, listener);
    resizeObserver?.disconnect();
  };

  if (!canvas || !context) {
    fail(new Error("当前环境不支持 Canvas 2D。"));
    return stop;
  }

  listeners.push([document, "visibilitychange", onVisibilityChange]);
  listeners.push([globalThis, "pagehide", onPageHide]);
  listeners.push([globalThis, "pageshow", onPageShow]);
  for (const [target, type, listener] of listeners) target.addEventListener(type, listener);
  if (typeof ResizeObserver === "function") {
    resizeObserver = new ResizeObserver(resize);
    resizeObserver.observe(canvas);
  }

  void (async () => {
    if (mode !== "launcher" && mode !== "game") throw new Error("mode 必须是 launcher 或 game。");
    themeBase = parseBase(rawThemeBase);
    manifest = normalizeManifest(await fetchJson("media/startup-scenes.json"));
    if (stopped) return;

    if (mode === "launcher") {
      // Fallback for older/custom layered packs without the native intro video.
      order = [manifest.openingScene];
    } else {
      order = manifest.orders[0].filter((sceneId) => sceneId !== manifest.openingScene);
      for (const scene of manifest.sceneMap.values()) {
        if (scene.id !== manifest.openingScene && !order.includes(scene.id)) order.push(scene.id);
      }
      if (order.length === 0) throw new Error("游戏启动场景缺少非开场场景。");
      sceneIndex = 0;
      post("sceneSelected", { sceneId: order[sceneIndex] });
      const hud = manifest.hud;
      if (indicator && Array.isArray(hud?.spinnerLayers) && hud.spinnerLayers.length === 2) {
        void Promise.all(hud.spinnerLayers.map(loadAuthoredImage)).then((images) => {
          indicator.setSavingsCue(images, hud.spinnerAnimation, hud.overlayOpacity);
        }).catch((error) => console.warn("V loading cue could not be loaded:", error));
      }
    }

    const initialScene = await getScene(order[0]);
    if (stopped) return;
    currentScene = initialScene;
    if (mode === "game") post("sceneReady", { sceneId: initialScene.id });
    if (mode === "game") prepareNextScene();
    resize();
    schedule();
  })().catch(fail);

  return stop;
}
