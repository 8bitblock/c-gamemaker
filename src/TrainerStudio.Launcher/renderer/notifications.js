(function () {
  'use strict';
  const kinds = {
    success: { title: 'Success', icon: '✓', duration: 5000 },
    error: { title: 'Something went wrong', icon: '!', duration: 10000 },
    info: { title: 'Update', icon: 'i', duration: 5000 }
  };
  const MAX_VISIBLE = 4, MAX_REMEMBERED_KEYS = 256;

  function create(root, options = {}) {
    if (!root?.ownerDocument || typeof root.append !== 'function') throw new TypeError('A notification container is required.');
    const document = root.ownerDocument, view = document.defaultView;
    const clock = options.clock || {
      now: () => view.performance.now(),
      setTimeout: (callback, delay) => view.setTimeout(callback, delay),
      clearTimeout: id => view.clearTimeout(id)
    };
    const entries = new Map(), remembered = new Map();
    let nextId = 0, destroyed = false;
    root.classList.add('notification-stack');
    root.setAttribute('aria-label', 'Notifications');
    root.setAttribute('role', 'region');

    function element(tag, className, text) {
      const node = document.createElement(tag);
      node.className = className;
      if (text !== undefined) node.textContent = text;
      return node;
    }
    function cancelTimer(entry) {
      if (entry.timer !== null) { clock.clearTimeout(entry.timer); entry.timer = null; }
    }
    function schedule(entry) {
      if (entry.pauses.size || destroyed || !entries.has(entry.id)) return;
      entry.startedAt = clock.now();
      entry.timer = clock.setTimeout(() => { entry.timer = null; dismiss(entry.id); }, Math.max(0, entry.remaining));
    }
    function pause(entry, reason) {
      if (!entries.has(entry.id) || entry.pauses.has(reason)) return;
      if (!entry.pauses.size) {
        entry.remaining = Math.max(0, entry.remaining - (clock.now() - entry.startedAt));
        cancelTimer(entry);
      }
      entry.pauses.add(reason);
    }
    function resume(entry, reason) {
      if (!entry.pauses.delete(reason) || entry.pauses.size) return;
      schedule(entry);
    }
    function dismiss(id, restoreFocus = false) {
      const entry = entries.get(id);
      if (!entry) return false;
      cancelTimer(entry);
      entries.delete(id);
      const focused = entry.node.contains(document.activeElement);
      entry.node.remove();
      if (restoreFocus && focused) {
        const next = root.querySelector('.notification-dismiss');
        if (next) next.focus();
        else if (entry.previousFocus?.isConnected && typeof entry.previousFocus.focus === 'function') entry.previousFocus.focus();
      }
      return true;
    }
    function show(message, settings = {}) {
      if (destroyed) return null;
      const kind = Object.hasOwn(kinds, settings.kind) ? settings.kind : 'info';
      const defaults = kinds[kind];
      const title = String(settings.title || defaults.title).slice(0, 100);
      const body = String(message ?? '').slice(0, 1200);
      const key = typeof settings.key === 'string' && settings.key ? settings.key.slice(0, 500) : null;
      if (key && remembered.has(key)) return remembered.get(key);
      // An unkeyed error can be reported by both a request and its event. Keep
      // one visible copy without extending its lifetime on every status poll.
      const duplicate = [...entries.values()].find(entry => entry.kind === kind && entry.title === title && entry.body === body);
      if (duplicate) {
        if (key) remember(key, duplicate.id);
        return duplicate.id;
      }
      while (entries.size >= MAX_VISIBLE) dismiss(entries.keys().next().value);
      const id = 'notification-' + ++nextId;
      const node = element('article', 'notification-card notification-' + kind);
      node.dataset.notificationId = id;
      node.setAttribute('role', kind === 'error' ? 'alert' : 'status');
      node.setAttribute('aria-live', kind === 'error' ? 'assertive' : 'polite');
      node.setAttribute('aria-atomic', 'true');
      const icon = element('span', 'notification-icon', defaults.icon);
      icon.setAttribute('aria-hidden', 'true');
      const content = element('div', 'notification-copy');
      content.append(element('p', 'notification-title', title), element('p', 'notification-message', body));
      const close = element('button', 'notification-dismiss', '×');
      close.type = 'button';
      close.setAttribute('aria-label', 'Dismiss notification: ' + title);
      const entry = { id, node, kind, title, body, remaining: defaults.duration, startedAt: clock.now(), timer: null, pauses: new Set(), previousFocus: document.activeElement };
      close.addEventListener('click', () => dismiss(id, true));
      node.addEventListener('mouseenter', () => pause(entry, 'hover'));
      node.addEventListener('mouseleave', () => resume(entry, 'hover'));
      node.addEventListener('focusin', () => pause(entry, 'focus'));
      node.addEventListener('focusout', event => { if (!node.contains(event.relatedTarget)) resume(entry, 'focus'); });
      node.append(icon, content, close);
      entries.set(id, entry);
      if (key) remember(key, id);
      root.append(node);
      schedule(entry);
      return id;
    }
    function remember(key, id) {
      remembered.set(key, id);
      while (remembered.size > MAX_REMEMBERED_KEYS) remembered.delete(remembered.keys().next().value);
    }
    function destroy() {
      if (destroyed) return;
      destroyed = true;
      for (const id of [...entries.keys()]) dismiss(id);
      remembered.clear();
    }
    return { show, dismiss, destroy };
  }

  const api = { create };
  if (typeof module === 'object' && module.exports) module.exports = api;
  else globalThis.LauncherNotifications = api;
})();
