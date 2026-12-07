'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const source = fs.readFileSync(path.join(__dirname, '../shared/material-motion.js'), 'utf8');

function setup(t, material = 'lumen') {
  const dom = new JSDOM('<!doctype html><html><body><main><button id="button">Apply</button><input id="input" value="label"><div id="editor" class="monaco-editor"><textarea></textarea></div></main><dialog><button id="modal-button">Done</button></dialog></body></html>', {
    url: 'https://studio.test/', runScripts: 'outside-only', pretendToBeVisual: true
  });
  t.after(() => dom.window.close());
  const w = dom.window, document = w.document, root = document.documentElement;
  root.dataset.uiMotion = 'on'; root.dataset.uiMaterial = material;
  const frames = new Map(); let now = 0, next = 0;
  w.performance.now = () => now;
  w.requestAnimationFrame = callback => { frames.set(++next, callback); return next; };
  w.cancelAnimationFrame = id => frames.delete(id);
  const box = (node, x, y, width, height) => { node.getBoundingClientRect = () => ({ left: x, top: y, width, height }); };
  box(document.querySelector('#button'), 100, 80, 120, 40);
  box(document.querySelector('#input'), 250, 80, 150, 40);
  box(document.querySelector('dialog'), 40, 30, 700, 500);
  box(document.querySelector('#modal-button'), 100, 400, 120, 40);
  w.eval(source);
  return { w, document, root, frames, box,
    query: selector => document.querySelector(selector),
    move(x = 130, y = 100, selector = '#button', options = {}) {
      const event = new w.PointerEvent('pointermove', { clientX: x, clientY: y, bubbles: true, cancelable: true, isPrimary: true, pointerType: 'mouse', ...options });
      document.querySelector(selector).dispatchEvent(event); return event;
    },
    tick(ms = 0) { now += ms; const pending = [...frames.values()]; frames.clear(); pending.forEach(callback => callback(now)); }
  };
}

test('all Light & Line pointer treatments stay noninteractive and preserve live fields', t => {
  for (const material of ['lumen', 'tracer', 'blueprint', 'halftone', 'contour']) {
    const h = setup(t, material), input = h.query('#input');
    input.focus(); input.setSelectionRange(1, 4);
    const event = h.move(280, 100, '#input'); h.tick();
    const sheet = h.query('.electui-pointer-sheet');
    assert.ok(sheet, material); assert.equal(sheet.dataset.material, material);
    assert.equal(sheet.getAttribute('aria-hidden'), 'true'); assert.equal(sheet.getAttribute('focusable'), 'false');
    assert.equal(event.defaultPrevented, false); assert.equal(input.value, 'label');
    assert.equal(h.document.activeElement, input); assert.deepEqual([input.selectionStart, input.selectionEnd], [1, 4]);
    assert.ok(sheet.querySelectorAll('*').length < 500, material + ' stays bounded');
    if (material !== 'tracer') assert.equal(h.frames.size, 0, material + ' settles after input');
  }
});

test('pointer work coalesces into one frame and ignores code editors, touch and secondary pointers', t => {
  const h = setup(t);
  h.move(130, 100, '#button', { pointerType: 'touch' }); h.move(130, 100, '#button', { isPrimary: false });
  assert.equal(h.frames.size, 0);
  for (let i = 0; i < 300; i++) h.move(120 + i / 10, 100);
  assert.equal(h.frames.size, 1); h.tick(); assert.equal(h.frames.size, 0);
  h.move(20, 20, '#editor textarea'); assert.equal(h.query('.electui-pointer-sheet'), null);
});

test('Blueprint measures the pointed control and puts modal marks in the clipped top layer', t => {
  const h = setup(t, 'blueprint'); h.move(); h.tick();
  assert.deepEqual([...h.query('.electui-pointer-sheet').querySelectorAll('text')].map(element => element.textContent), ['120', '40']);
  const dialog = h.query('dialog'); dialog.open = true;
  h.move(130, 420, '#modal-button'); h.tick();
  const sheet = h.query('.electui-pointer-sheet'); assert.equal(sheet.parentElement, dialog);
  const clip = sheet.querySelector('clipPath rect');
  assert.deepEqual(['x', 'y', 'width', 'height'].map(key => clip.getAttribute(key)), ['40', '30', '700', '500']);
});

test('Tracer bounds history, fades at the selected speed, and stops scheduling when settled', t => {
  const h = setup(t, 'tracer');
  for (let i = 0; i < 100; i++) { h.move(110 + i * 2, 100); h.tick(1); }
  assert.ok(h.query('.electui-pointer-trail').children.length <= 54);
  assert.equal(h.frames.size, 1);
  h.root.style.setProperty('--ui-motion-speed', '4');
  h.tick(180); assert.equal(h.query('.electui-pointer-trail').children.length, 0); assert.equal(h.frames.size, 0);
  h.move(350, 110); h.tick(); assert.equal(h.frames.size, 1);
  h.w.dispatchEvent(new h.w.Event('blur')); assert.equal(h.query('.electui-pointer-sheet'), null); assert.equal(h.frames.size, 0);
  h.move(); assert.equal(h.frames.size, 0);
  h.w.dispatchEvent(new h.w.Event('focus')); h.move(); h.tick(); assert.ok(h.query('.electui-pointer-sheet'));
});

test('motion and material changes clear static effects immediately, including independent overlay styles', async t => {
  const h = setup(t, 'lumen'); h.move(); h.tick(); assert.ok(h.query('.electui-pointer-sheet'));
  h.root.dataset.uiMotion = 'off'; await Promise.resolve(); assert.equal(h.query('.electui-pointer-sheet'), null);
  h.move(); assert.equal(h.frames.size, 0);
  h.root.dataset.uiMotion = 'on'; h.document.body.dataset.overlayMaterial = 'contour';
  h.move(); h.tick(); assert.equal(h.query('.electui-pointer-sheet').dataset.material, 'contour');
  h.document.body.dataset.overlayMaterial = 'aqua_flow'; await Promise.resolve(); assert.equal(h.query('.electui-pointer-sheet'), null);
});

test('scrolling, leaving, closed modals and hidden windows retire material marks', t => {
  const h = setup(t, 'tracer');
  h.move(); h.tick(); h.document.dispatchEvent(new h.w.Event('scroll')); assert.equal(h.query('.electui-pointer-sheet'), null);
  h.move(); h.tick(); h.query('#button').dispatchEvent(new h.w.PointerEvent('pointerout', { bubbles: true })); assert.equal(h.query('.electui-pointer-sheet'), null);
  h.query('dialog').open = true; h.move(130, 420, '#modal-button'); h.tick(); h.query('dialog').open = false; h.tick(5);
  assert.equal(h.query('.electui-pointer-sheet'), null); assert.equal(h.frames.size, 0);
  h.move(); h.tick(); Object.defineProperty(h.document, 'hidden', { value: true });
  h.document.dispatchEvent(new h.w.Event('visibilitychange')); assert.equal(h.query('.electui-pointer-sheet'), null); assert.equal(h.frames.size, 0);
});
