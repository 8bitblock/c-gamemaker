'use strict';
(function initLauncherHostBridge() {
  if (window.trainer) return;

  const listeners = new Set();

  async function invoke(method, payload) {
    const res = await fetch(`/api/launcher/${encodeURIComponent(method)}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload === undefined ? {} : payload)
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) {
      throw new Error(data.error || `Launcher request "${method}" failed (${res.status}).`);
    }
    return data;
  }

  const events = new EventSource('/api/events?channel=launcher');
  events.onmessage = msg => {
    try {
      const event = JSON.parse(msg.data);
      for (const listener of listeners) listener(event);
    } catch {
      // Ignore malformed SSE payloads.
    }
  };

  window.trainer = {
    library: () => invoke('library'),
    open: id => invoke('open', { id }),
    attach: selection => invoke('attach', selection),
    launch: id => invoke('launch', { id }),
    hustleSession: id => invoke('hustleSession', { id }),
    startHustleSession: value => invoke('startHustleSession', value),
    locateGame: id => invoke('locateGame', { id }),
    activate: control => invoke('activate', control),
    disable: control => invoke('disable', control),
    detach: () => invoke('detach'),
    stopScript: () => invoke('stopScript'),
    status: () => invoke('status'),
    drawingMode: value => invoke('drawingMode', value),
    reconnect: () => invoke('reconnect'),
    maker: async (id, tool) => {
      const payload = {};
      if (id) payload.id = id;
      if (tool) payload.tool = tool;
      const res = await invoke('maker', payload);
      if (res?.url) window.location.href = res.url;
      return res;
    },
    setKeybind: value => invoke('keybind', value),
    setOverlayShortcut: value => invoke('overlayShortcut', value),
    getOverlayPreferences: () => invoke('overlayPreferences'),
    setOverlayPreferences: value => invoke('setOverlayPreferences', value),
    overlayMotionDone: value => invoke('overlayMotionDone', value),
    keybindEditing: editing => invoke('keybindEditing', { editing }),
    overlay: (id, visible, gameMenu = false, internalMenu = false) =>
      invoke('overlay', { id, visible, gameMenu, internalMenu }),
    showMain: () => invoke('showMain'),
    image: (pack, key) => invoke('image', { pack, key }),
    minimize: () => {},
    maximize: () => {},
    close: () => {},
    onEvent: callback => {
      listeners.add(callback);
      return () => listeners.delete(callback);
    }
  };

  window.addEventListener('DOMContentLoaded', () => {
    document.body.classList.add('browser-hosted');
    const slot = document.getElementById('host-nav-slot') || document.querySelector('.titlebar');
    if (slot && !document.getElementById('host-nav-links')) {
      const nav = document.createElement('nav');
      nav.id = 'host-nav-links';
      nav.className = 'host-nav-links';
      nav.setAttribute('aria-label', 'Workspace navigation');
      nav.innerHTML =
        '<a href="/" class="active" aria-current="page">Launcher</a>' +
        '<a href="/maker/">Maker</a>' +
        '<a href="/guide">190-Module Guide</a>';
      slot.appendChild(nav);
    }
  });
})();
