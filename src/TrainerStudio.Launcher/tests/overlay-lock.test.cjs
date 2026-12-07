'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { anchorFor, lockedBounds, adjustedAnchor, matchesAttachment } = require('../overlay-lock.cjs');
test('locked bounds follow the client-relative anchor and restore preferred size after a small game window', () => {
  const client = { x: 100, y: 80, width: 1400, height: 900 };
  const area = { x: 0, y: 0, width: 1920, height: 1080 };
  const anchor = anchorFor({ x: 400, y: 140, width: 580, height: 700 }, client);
  assert.deepEqual(lockedBounds(anchor, { ...client, x: 250, y: 120 }, area), { x: 550, y: 180, width: 580, height: 700 });
  assert.deepEqual(lockedBounds(anchor, { x: 100, y: 100, width: 300, height: 200 }, area), { x: 100, y: 100, width: 300, height: 200 });
  assert.equal(lockedBounds(anchor, client, area).width, 580);
});
test('anchoring clamps to the intersection of game and visible monitor, including negative monitors', () => {
  const client = { x: -2100, y: -20, width: 1400, height: 1000 };
  const area = { x: -1920, y: 0, width: 1920, height: 1040 };
  assert.deepEqual(lockedBounds({ x: 0, y: 0, width: 580, height: 700 }, client, area), { x: -1920, y: 0, width: 580, height: 700 });
  assert.equal(lockedBounds({ x: 0, y: 0, width: 580, height: 700 }, { ...client, x: 3000 }, area), null);
});
test('invalid geometry and process/session swaps cannot become overlay anchors', () => {
  assert.equal(anchorFor({ x: NaN, y: 0, width: 1, height: 1 }, { x: 0, y: 0, width: 100, height: 100 }), null);
  const expected = { trainerId: 'a', sessionId: 'b', processId: 123 };
  const snapshot = { ...expected, startTimeUtcTicks: '639285698118342513' };
  assert.equal(matchesAttachment(snapshot, expected), true);
  for (const changed of [{ processId: 456 }, { sessionId: 'c' }, { trainerId: 'd' }, { startTimeUtcTicks: 639285698118342513 }])
    assert.equal(matchesAttachment({ ...snapshot, ...changed }, expected), false);
});

test('anchors keep a panel docked to the nearest game edges when the game window is resized', () => {
  const client = { x: 0, y: 0, width: 1280, height: 720 };
  const area = { x: 0, y: 0, width: 3840, height: 2160 };
  const anchor = anchorFor({ x: 680, y: 400, width: 580, height: 300 }, client);
  assert.deepEqual({ h: anchor.horizontal, x: anchor.x, v: anchor.vertical, y: anchor.y }, { h: 'right', x: 20, v: 'bottom', y: 20 });
  assert.deepEqual(lockedBounds(anchor, { x: 0, y: 0, width: 1920, height: 1080 }, area), { x: 1320, y: 760, width: 580, height: 300 });
  assert.deepEqual(anchorFor({ x: -900, y: -900, width: 580, height: 300 }, client),
    { horizontal: 'right', x: 20, vertical: 'top', y: 60, width: 580, height: 300 }, 'a panel outside the game starts at its top right');
  assert.deepEqual(lockedBounds({ x: 0, y: 0, width: 580, height: 700 }, client, area), { x: 0, y: 0, width: 580, height: 700 }, 'edge-free anchors measure from the top left');
});
test('a dragged panel keeps its preferred size and a resized one respects the locked minimum', () => {
  const client = { x: 100, y: 100, width: 1600, height: 900 };
  const previous = { horizontal: 'right', x: 0, vertical: 'top', y: 0, width: 580, height: 700 };
  assert.deepEqual(adjustedAnchor(previous, { x: 160, y: 120, width: 300, height: 200 }, client, false),
    { horizontal: 'left', x: 60, vertical: 'top', y: 20, width: 580, height: 700 });
  assert.deepEqual(adjustedAnchor(previous, { x: 160, y: 120, width: 100, height: 50 }, client, true),
    { horizontal: 'left', x: 60, vertical: 'top', y: 20, width: 280, height: 200 });
  assert.equal(adjustedAnchor(previous, { x: NaN, y: 0, width: 1, height: 1 }, client, true), previous);
});
