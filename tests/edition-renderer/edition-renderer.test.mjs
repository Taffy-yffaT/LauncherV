import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { setImmediate } from 'node:timers/promises';
import { test } from 'node:test';
import { startEditionThemePlayback } from '../../assets/themeplayer/edition-renderers.js';

const [vnew, online] = process.argv.slice(2);
if (!vnew || !online) {
  throw new Error('Usage: node edition-renderer.test.mjs <v-new media parent> <ol media parent>');
}

const origin = 'https://theme-assets.local';
for (const [variant, root, sceneIds] of [['v-new', vnew, [9, 7]], ['ol', online, [20, 19]]]) {
  for (const mode of ['game', 'launcher']) {
    test(`${variant} ${mode}: draws the supplied canvas before firstFrame`, async () => {
      const messages = [];
      const draws = [];
      const pending = new Map();
      let handle = 0;
      let cue;
      let firstFrames = 0;
      const context = {
        setTransform() {}, save() {}, restore() {}, fillRect() {},
        drawImage(image) { draws.push(image.src); },
      };
      const canvas = {
        width: 300, height: 150,
        getContext: () => context,
        getBoundingClientRect: () => ({ width: 640, height: 360 }),
      };
      const assetFile = (input) => {
        const url = new URL(input);
        assert.equal(url.origin, origin);
        return join(root, url.pathname.slice(1));
      };
      const browser = {
        window: Object.assign(new EventTarget(), { devicePixelRatio: 2, chrome: { webview: {
          postMessage: (message) => messages.push(message),
        } } }),
        document: Object.assign(new EventTarget(), { hidden: false }),
        fetch: async (url) => new Response(readFileSync(assetFile(url))),
        Image: class {
          set src(url) {
            this.url = url;
            queueMicrotask(() => {
              if (existsSync(assetFile(url))) this.onload();
              else this.onerror();
            });
          }
          get src() { return new URL(this.url).pathname; }
        },
        requestAnimationFrame(callback) { pending.set(++handle, callback); return handle; },
        cancelAnimationFrame(id) { pending.delete(id); },
      };
      const previous = Object.keys(browser).map((key) => [key, Object.getOwnPropertyDescriptor(globalThis, key)]);
      Object.assign(globalThis, browser);
      const tick = (timestamp) => {
        assert.equal(pending.size, 1, `expected a scheduled frame; messages: ${JSON.stringify(messages)}`);
        const [[id, callback]] = pending;
        pending.delete(id);
        callback(timestamp);
      };
      const scene = (id) => `/media/frames/loadingnewsscreenbg${id}.webp`;
      const stop = startEditionThemePlayback(canvas, `${origin}/`, mode, variant, () => {
        firstFrames++;
        assert.equal(draws[0], scene(sceneIds[0]));
      }, { setMatrixCue(image, timeline) { cue = { image, timeline }; } });
      try {
        await setImmediate();
        tick(0);
        assert.deepEqual([canvas.width, canvas.height], [1280, 720]);
        assert.equal(firstFrames, 1);
        tick(8);
        assert.equal(draws.length, 2, 'does not cap the requestAnimationFrame rate');

        for (let ms = 100; ms <= 14900; ms += 100) tick(ms);
        if (mode === 'game') {
          assert.equal(cue.image.src, '/media/spinner/gtav_savingspinner_g.webp');
          assert.equal(cue.timeline.fps, 30);
          assert.equal(cue.timeline.matrices[0].length, 4);
          assert.equal(draws.at(-1), scene(sceneIds[0]));
          tick(15008); // First paint just after the boundary, allowing for delta accumulation.
          assert.equal(draws.at(-1), scene(sceneIds[1]), 'switches artwork after the authored 15 seconds');
          assert.deepEqual(messages, []);
        } else {
          tick(15000);
          if (variant === 'ol') assert.ok(draws.includes('/media/logo/online-mark.png'));
          assert.deepEqual(messages, [{ source: 'launcher-theme-player', schemaVersion: 1, type: 'completed', mode }]);
          assert.equal(pending.size, 0);
        }
        assert.equal(firstFrames, 1);
        stop();
        assert.equal(pending.size, 0);
      } finally {
        stop();
        for (const [key, descriptor] of previous) {
          if (descriptor) Object.defineProperty(globalThis, key, descriptor);
          else delete globalThis[key];
        }
      }
    });
  }
}
