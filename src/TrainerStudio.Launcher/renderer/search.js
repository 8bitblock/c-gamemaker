(function (browser, factory) {
  'use strict';
  const api = factory();
  if (typeof module === 'object' && module.exports) module.exports = api;
  if (browser) browser.LauncherSearch = api;
})(typeof window === 'undefined' ? null : window, function () {
  'use strict';
  const originalDescriptions = new WeakMap();

  function normalize(value) {
    return String(value ?? '').normalize('NFKD').replace(/\p{M}/gu, '').toLowerCase().replace(/\s+/gu, ' ').trim();
  }

  function matches(text, query) {
    const haystack = normalize(text);
    return normalize(query).split(' ').filter(Boolean).every(token => haystack.includes(token));
  }

  function describeFilter(card, reasons) {
    if (!originalDescriptions.has(card)) originalDescriptions.set(card, {
      title: card.getAttribute('title'), description: card.getAttribute('aria-description')
    });
    const original = originalDescriptions.get(card);
    const reason = reasons.join(' ');
    card.dataset.filterReason = reason;
    for (const [attribute, saved] of [['title', original.title], ['aria-description', original.description]]) {
      const text = [saved, reason].filter(Boolean).join(' ');
      if (text) card.setAttribute(attribute, text); else card.removeAttribute(attribute);
    }
  }

  function applyLibrary(cards, trainers, query = '', runningOnly = false) {
    const nodes = cards?.querySelectorAll ? cards.querySelectorAll('[data-trainer-id]') : cards || [];
    const byId = new Map((trainers || []).map(trainer => [trainer.id, trainer]));
    const result = { total: 0, matches: 0, running: 0 };
    for (const card of nodes) {
      if (!card?.dataset?.trainerId) continue;
      const trainer = byId.get(card.dataset.trainerId);
      const running = Array.isArray(trainer?.running) && trainer.running.length > 0;
      const searchMatch = matches(trainer?.name ?? card.getAttribute('aria-label') ?? card.textContent, query);
      const dimmed = !searchMatch || Boolean(runningOnly && !running);
      card.classList.toggle('is-dimmed', dimmed);
      card.classList.toggle('search-miss', !searchMatch);
      card.classList.toggle('not-running', Boolean(runningOnly && !running));
      describeFilter(card, [
        !searchMatch ? 'Does not match your search.' : '',
        runningOnly && !running ? 'Game is not running.' : ''
      ].filter(Boolean));
      result.total++;
      if (!dimmed) result.matches++;
      if (running) result.running++;
    }
    return result;
  }

  function applyControls(rows, query = '') {
    const entries = rows && typeof rows.values === 'function' ? rows.values() : rows || [];
    const result = { total: 0, matches: 0 };
    for (const entry of entries) {
      const item = Array.isArray(entry) ? entry[1] : entry;
      const row = item?.row || item?.element || item?.button?.closest('.control-row');
      if (!row) continue;
      const control = item.control || {};
      // Published and personal bindings can use either spelling of Control.
      const hotkey = String(control.hotkey || '').replace(/\bctrl\b/gi, 'Control');
      const visible = matches([control.name, hotkey, hotkey.replace(/\bcontrol\b/gi, 'Ctrl'), control.kind, control.description].filter(Boolean).join(' '), query);
      row.hidden = !visible;
      result.total++;
      if (visible) result.matches++;
    }
    return result;
  }

  return { normalize, matches, applyLibrary, applyControls };
});
