'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const search = require('../renderer/search.js');

function libraryFixture() {
  const dom = new JSDOM('<div id="cards"></div>');
  const cards = dom.window.document.getElementById('cards');
  const trainers = [
    { id: 'a', name: 'Deep Rock Galactic', running: [{ processId: 123 }] },
    { id: 'b', name: 'Barotrauma', running: [] },
    { id: 'c', name: 'Rock Simulator', running: [{ processId: 456 }] }
  ];
  for (const trainer of trainers) {
    const card = dom.window.document.createElement('button');
    card.dataset.trainerId = trainer.id;
    card.setAttribute('aria-label', trainer.name);
    card.textContent = trainer.name;
    cards.append(card);
  }
  return { dom, cards, trainers };
}

test('queries match every term regardless of case, spacing, order, or composed accents', () => {
  assert.equal(search.matches('Deep Rock Galactic', '  GALACTIC \t deep '), true);
  assert.equal(search.matches('Deep Rock Galactic', 'deep ocean'), false);
  assert.equal(search.matches('Pokémon Café', 'pokemon cafe'), true);
  assert.equal(search.matches('原神 健康', '健康 原神'), true);
  assert.equal(search.matches('原神 健康', '速度'), false);
  assert.equal(search.matches('Any game', ' \n '), true);
});

test('library search dims nonmatches without removing, hiding, disabling, or reordering cards', () => {
  const h = libraryFixture();
  try {
    const original = [...h.cards.children];
    let clicks = 0;
    original[1].addEventListener('click', () => clicks++);
    assert.deepEqual(search.applyLibrary(h.cards, h.trainers, 'rock'), { total: 3, matches: 2, running: 2 });
    assert.deepEqual([...h.cards.children], original);
    assert.equal(original[0].classList.contains('is-dimmed'), false);
    assert.equal(original[1].classList.contains('is-dimmed'), true);
    assert.equal(original[1].classList.contains('search-miss'), true);
    assert.equal(original[1].hidden, false);
    assert.equal(original[1].disabled, false);
    assert.equal(original[1].getAttribute('aria-label'), 'Barotrauma');
    assert.match(original[1].getAttribute('aria-description'), /Does not match/);
    original[1].click(); assert.equal(clicks, 1);
    assert.equal(search.applyLibrary(h.cards, h.trainers, 'no such game').matches, 0);
    assert.equal(h.cards.children.length, 3);
    assert.ok(original.every(card => card.classList.contains('is-dimmed') && !card.hidden && !card.disabled));
  } finally { h.dom.window.close(); }
});

test('running filter combines with search and refreshes against process changes without rebuilding cards', () => {
  const h = libraryFixture();
  try {
    const original = [...h.cards.children];
    assert.deepEqual(search.applyLibrary(original, h.trainers, 'barotrauma', true), { total: 3, matches: 0, running: 2 });
    assert.equal(original[1].classList.contains('not-running'), true);
    assert.equal(original[1].classList.contains('search-miss'), false);
    h.trainers[1].running = [{ processId: 789 }];
    assert.deepEqual(search.applyLibrary(original, h.trainers, 'barotrauma', true), { total: 3, matches: 1, running: 3 });
    assert.equal(original[1].classList.contains('is-dimmed'), false);
    h.trainers[1].running = [];
    assert.equal(search.applyLibrary(original, h.trainers, '', true).matches, 2);
    assert.equal(search.applyLibrary(original, h.trainers, '', false).matches, 3);
    assert.ok(original.every(card => !card.classList.contains('is-dimmed')));
    assert.deepEqual([...h.cards.children], original);
  } finally { h.dom.window.close(); }
});

test('filter descriptions preserve original tooltips and labels and clear when filtering ends', () => {
  const h = libraryFixture();
  try {
    const card = h.cards.children[1];
    card.title = 'Original tooltip'; card.setAttribute('aria-description', 'Published trainer');
    search.applyLibrary(h.cards, h.trainers, 'rock', true);
    assert.equal(card.title, 'Original tooltip Does not match your search. Game is not running.');
    assert.equal(card.getAttribute('aria-description'), 'Published trainer Does not match your search. Game is not running.');
    search.applyLibrary(h.cards, h.trainers, '', false);
    assert.equal(card.title, 'Original tooltip');
    assert.equal(card.getAttribute('aria-description'), 'Published trainer');
    assert.equal(card.getAttribute('aria-label'), 'Barotrauma');
    assert.equal(card.dataset.filterReason, '');
    assert.equal(h.cards.children[0].hasAttribute('aria-description'), false);
  } finally { h.dom.window.close(); }
});

test('control search finds names, keybinds, and types without changing control state or handlers', () => {
  const dom = new JSDOM('<div id="controls"></div>');
  try {
    const controls = [
      { id: 'a', name: 'God mode', kind: 'ScriptToggle', hotkey: 'Ctrl+F1' },
      { id: 'b', name: 'Refill oxygen', kind: 'Button', hotkey: 'Alt+F2' }
    ];
    let activations = 0;
    const rows = new Map(controls.map(control => {
      const row = dom.window.document.createElement('div'); row.className = 'control-row';
      const button = dom.window.document.createElement('button'); button.setAttribute('aria-checked', 'true');
      button.addEventListener('click', () => activations++); row.append(button);
      dom.window.document.getElementById('controls').append(row);
      return [control.id, { control, button }];
    }));
    const [god, oxygen] = [...rows.values()];
    assert.deepEqual(search.applyControls(rows, 'oxygen'), { total: 2, matches: 1 });
    assert.equal(god.button.parentElement.hidden, true);
    assert.equal(oxygen.button.parentElement.hidden, false);
    assert.equal(god.button.getAttribute('aria-checked'), 'true');
    assert.equal(god.button.disabled, false);
    assert.equal(search.applyControls(rows, 'ctrl f1').matches, 1);
    assert.equal(god.button.parentElement.hidden, false);
    assert.equal(search.applyControls(rows, 'script toggle').matches, 1);
    assert.equal(search.applyControls(rows, 'not found').matches, 0);
    assert.equal(search.applyControls(rows, '').matches, 2);
    god.button.click(); assert.equal(activations, 1);
    assert.equal(dom.window.document.querySelectorAll('.control-row').length, 2);
  } finally { dom.window.close(); }
});

test('control search accepts explicit rows and browser script exposes the same API', () => {
  const dom = new JSDOM('<div id="row"></div>', { runScripts: 'outside-only' });
  try {
    dom.window.eval(fs.readFileSync(path.join(__dirname, '../renderer/search.js'), 'utf8'));
    const row = dom.window.document.getElementById('row');
    const result = dom.window.LauncherSearch.applyControls([{ row, control: { name: 'Health', kind: 'Watch' } }], 'health');
    assert.equal(result.total, 1); assert.equal(result.matches, 1); assert.equal(row.hidden, false);
    assert.equal(dom.window.LauncherSearch.matches('Health', 'HEALTH'), true);
  } finally { dom.window.close(); }
});
