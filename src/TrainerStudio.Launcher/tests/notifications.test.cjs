'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const { create } = require('../renderer/notifications.js');

function setup() {
  const dom = new JSDOM('<button id="action">Apply</button><div id="notifications"></div>', { pretendToBeVisual: true });
  let time = 0, nextId = 0;
  const timers = new Map();
  const clock = {
    now: () => time,
    setTimeout: (callback, delay) => { const id = ++nextId; timers.set(id, { callback, at: time + delay }); return id; },
    clearTimeout: id => timers.delete(id)
  };
  function advance(milliseconds) {
    const end = time + milliseconds;
    for (;;) {
      const next = [...timers].filter(([, timer]) => timer.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
      if (!next) break;
      time = next[1].at; timers.delete(next[0]); next[1].callback();
    }
    time = end;
  }
  const root = dom.window.document.querySelector('#notifications');
  const notifications = create(root, { clock });
  return { dom, root, notifications, advance, timers, close: () => { notifications.destroy(); dom.window.close(); } };
}

test('notification script exposes its browser API without requiring Node integration', () => {
  const dom = new JSDOM('<div></div>', { runScripts: 'outside-only' });
  try {
    dom.window.eval(fs.readFileSync(path.join(__dirname, '../renderer/notifications.js'), 'utf8'));
    assert.equal(typeof dom.window.LauncherNotifications.create, 'function');
    const notifications = dom.window.LauncherNotifications.create(dom.window.document.querySelector('div'));
    notifications.show('Ready');
    assert.equal(dom.window.document.querySelector('.notification-message').textContent, 'Ready');
    notifications.destroy();
  } finally { dom.window.close(); }
});

test('success and failure notifications announce plain text and expire at different durations', () => {
  const h = setup();
  try {
    h.notifications.show('<img src=x onerror=alert(1)>', { kind: 'success', title: '<b>Applied</b>' });
    h.notifications.show('The process has exited.', { kind: 'error' });
    const success = h.root.querySelector('.notification-success');
    assert.equal(success.getAttribute('role'), 'status');
    assert.equal(success.getAttribute('aria-live'), 'polite');
    assert.equal(success.querySelector('.notification-title').textContent, '<b>Applied</b>');
    assert.equal(success.querySelector('.notification-message').textContent, '<img src=x onerror=alert(1)>');
    assert.equal(success.querySelector('img, b'), null);
    assert.equal(h.root.querySelector('.notification-error').getAttribute('role'), 'alert');
    h.advance(5000);
    assert.equal(h.root.children.length, 1);
    assert.ok(h.root.firstElementChild.classList.contains('notification-error'));
    h.advance(5000);
    assert.equal(h.root.children.length, 0);
    assert.equal(h.timers.size, 0);
  } finally { h.close(); }
});

test('stack keeps only four notices and keyed completion replay cannot bring a dismissed notice back', () => {
  const h = setup();
  try {
    const id = h.notifications.show('Completed', { kind: 'success', key: 'run-1:completed' });
    h.notifications.dismiss(id);
    assert.equal(h.notifications.show('Completed', { kind: 'success', key: 'run-1:completed' }), id);
    assert.equal(h.root.children.length, 0);
    for (let i = 0; i < 6; i++) h.notifications.show('Notice ' + i);
    assert.deepEqual([...h.root.querySelectorAll('.notification-message')].map(node => node.textContent), ['Notice 2', 'Notice 3', 'Notice 4', 'Notice 5']);
    assert.equal(h.timers.size, 4);
  } finally { h.close(); }
});

test('visible duplicates do not reset their timer or crowd the stack', () => {
  const h = setup();
  try {
    const id = h.notifications.show('Attached', { kind: 'success' });
    h.advance(4000);
    assert.equal(h.notifications.show('Attached', { kind: 'success' }), id);
    assert.equal(h.root.children.length, 1);
    h.advance(1000);
    assert.equal(h.root.children.length, 0);
  } finally { h.close(); }
});

test('hover and focus pause independently and resume with the remaining lifetime', () => {
  const h = setup();
  try {
    h.notifications.show('Review this message');
    const card = h.root.firstElementChild;
    const close = card.querySelector('button');
    h.advance(2000);
    card.dispatchEvent(new h.dom.window.MouseEvent('mouseenter'));
    close.focus();
    h.advance(10000);
    card.dispatchEvent(new h.dom.window.MouseEvent('mouseleave'));
    h.advance(10000);
    assert.equal(h.root.children.length, 1);
    h.dom.window.document.querySelector('#action').focus();
    h.advance(2999);
    assert.equal(h.root.children.length, 1);
    h.advance(1);
    assert.equal(h.root.children.length, 0);
  } finally { h.close(); }
});

test('dismiss is keyboard reachable and returns focus to the original action', () => {
  const h = setup();
  try {
    const action = h.dom.window.document.querySelector('#action');
    action.focus();
    h.notifications.show('Applied');
    assert.equal(h.dom.window.document.activeElement, action);
    const close = h.root.querySelector('button');
    assert.match(close.getAttribute('aria-label'), /Dismiss notification/);
    close.focus(); close.click();
    assert.equal(h.root.children.length, 0);
    assert.equal(h.dom.window.document.activeElement, action);
    assert.equal(h.timers.size, 0);
  } finally { h.close(); }
});

test('destroy clears pending work and prevents new notifications', () => {
  const h = setup();
  try {
    h.notifications.show('First'); h.notifications.show('Second', { kind: 'error' });
    h.notifications.destroy(); h.notifications.destroy();
    assert.equal(h.timers.size, 0);
    assert.equal(h.root.children.length, 0);
    assert.equal(h.notifications.show('Later'), null);
    h.advance(20000);
    assert.equal(h.root.children.length, 0);
  } finally { h.close(); }
});
