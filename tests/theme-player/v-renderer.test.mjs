import test from 'node:test';
import assert from 'node:assert/strict';
import {
  expandPerspectiveTriangle,
  projectVLayerPoint,
} from '../../assets/themeplayer/v-renderer.js';

const layer = {
  x: 98,
  y: 95,
  width: 1024,
  height: 512,
  rotateX: 0,
  rotateY: 0,
};

test('V scene points preserve an axis-aligned layer when no perspective is authored', () => {
  assert.deepEqual(projectVLayerPoint(layer, 0, 0), { x: 98, y: 95 });
  assert.deepEqual(projectVLayerPoint(layer, 1, 1), { x: 1122, y: 607 });
});

test('rotateY produces the website perspective trapezoid rather than a 2D screen roll', () => {
  const yawed = { ...layer, rotateX: 5, rotateY: 20 };
  const topLeft = projectVLayerPoint(yawed, 0, 0);
  const topRight = projectVLayerPoint(yawed, 1, 0);
  const bottomLeft = projectVLayerPoint(yawed, 0, 1);
  const bottomRight = projectVLayerPoint(yawed, 1, 1);

  assert.ok(topLeft.y > topRight.y, 'the far top corner recedes toward the perspective center');
  assert.ok(bottomLeft.y < bottomRight.y, 'the far bottom corner recedes in the opposite direction');
  assert.ok(topRight.x - topLeft.x > bottomRight.x - bottomLeft.x,
    'rotateX changes the perspective width between the far and near edges');
  assert.ok([topLeft, topRight, bottomLeft, bottomRight]
    .every(({ x, y }) => Number.isFinite(x) && Number.isFinite(y)));
});

test('scene transitions translate the projected layer without changing its perspective', () => {
  const yawed = { ...layer, rotateY: 20 };
  const still = projectVLayerPoint(yawed, 0.25, 0.5);
  const sliding = projectVLayerPoint(yawed, 0.25, 0.5, 160);
  assert.ok(sliding.x > still.x);
  assert.ok(Math.abs(sliding.y - still.y) < 0.001);
});

test('neighboring perspective triangles expand their clips past shared edges', () => {
  const triangle = [{ x: 0, y: 0 }, { x: 20, y: 0 }, { x: 20, y: 10 }];
  const expanded = expandPerspectiveTriangle(triangle);
  const originalArea = 0.5 * 20 * 10;
  const expandedArea = 0.5 * Math.abs(expanded.reduce((sum, point, index) => {
    const next = expanded[(index + 1) % expanded.length];
    return sum + point.x * next.y - next.x * point.y;
  }, 0));
  assert.ok(expandedArea > originalArea);

  for (let edge = 0; edge < triangle.length; edge += 1) {
    const start = triangle[edge];
    const end = triangle[(edge + 1) % triangle.length];
    const dx = end.x - start.x;
    const dy = end.y - start.y;
    const clipStart = expanded[edge];
    const clipEnd = expanded[(edge + 1) % expanded.length];
    const clipMidpoint = { x: (clipStart.x + clipEnd.x) / 2, y: (clipStart.y + clipEnd.y) / 2 };
    const signedDistance = (dx * (clipMidpoint.y - start.y) - dy * (clipMidpoint.x - start.x)) /
      Math.hypot(dx, dy);
    assert.ok(signedDistance <= -2 + 1e-8,
        `clip should extend beyond each shared edge (got ${signedDistance})`);
  }
});

test('perspective triangle expansion handles reversed winding and rejects invalid input', () => {
  const clockwise = [{ x: 0, y: 0 }, { x: 20, y: 10 }, { x: 20, y: 0 }];
  const expanded = expandPerspectiveTriangle(clockwise, 1);
  assert.ok(expanded[0].x < clockwise[0].x && expanded[0].y < clockwise[0].y);
  assert.deepEqual(expandPerspectiveTriangle(clockwise, 0), clockwise);
  assert.throws(() => expandPerspectiveTriangle([{ x: 0, y: 0 }]), TypeError);
});
