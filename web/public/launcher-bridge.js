'use strict';

(() => {
  const listeners = new Set();
  const seenEventIds = new Set();

  function rememberEventId(eventId) {
    if (typeof eventId !== 'number') return true;
    if (seenEventIds.has(eventId)) return false;
    seenEventIds.add(eventId);
    if (seenEventIds.size > 2000) {
      const oldest = seenEventIds.values().next().value;
      seenEventIds.delete(oldest);
    }
    return true;
  }

  function dispatchBridgeEvent(evt) {
    if (!evt || typeof evt.name !== 'string') return;
    if (!rememberEventId(evt.eventId)) return;
    for (const cb of [...listeners]) {
      try {
        cb({ name: evt.name, data: evt.data });
      } catch (err) {
        console.error('[Trainer Studio] Event handler error:', err);
      }
    }
  }

  async function rpc(method, payload = {}) {
    const response = await fetch(`/api/launcher/${encodeURIComponent(method)}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload || {})
    });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) {
      throw new Error(body?.error || `Launcher request "${method}" failed (${response.status})`);
    }
    if (Array.isArray(body?.events) && body.events.length > 0) {
      const batch = body.events;
      setTimeout(() => {
        for (const evt of batch) dispatchBridgeEvent(evt);
      }, 0);
    }
    return body.result;
  }

  let overlayDock = null;
  function syncOverlayDock(trainerId, visible, gameMenu, internalMenu) {
    const isOverlayWindow = new URLSearchParams(window.location.search).get('overlay') === '1';
    if (isOverlayWindow) return;
    if (!visible || !trainerId) {
      if (overlayDock) {
        overlayDock.hidden = true;
        overlayDock.replaceChildren();
      }
      return;
    }
    if (!overlayDock) {
      overlayDock = document.createElement('aside');
      overlayDock.className = 'web-overlay-dock';
      overlayDock.setAttribute('aria-label', 'Floating trainer overlay preview');
      document.body.append(overlayDock);
    }
    const params = new URLSearchParams({
      overlay: '1',
      trainer: trainerId
    });
    if (gameMenu) params.set('gameMenu', '1');
    if (internalMenu) params.set('internalMenu', '1');
    const frame = document.createElement('iframe');
    frame.title = 'Trainer overlay';
    frame.src = `/?${params.toString()}`;
    overlayDock.replaceChildren(frame);
    overlayDock.hidden = false;
  }

  // Subscribe to Server-Sent Events stream for cross-window / background updates
  try {
    const source = new EventSource('/api/events?channel=launcher');
    source.onmessage = message => {
      try {
        const parsed = JSON.parse(message.data);
        if (parsed?.name === 'launcher.overlay' && parsed.data?.visible === false) {
          syncOverlayDock(null, false, false, false);
        }
        dispatchBridgeEvent(parsed);
      } catch {
        // Ignore malformed heartbeats
      }
    };
  } catch {
    // Polling in renderer.js continues to keep status synced if SSE is unavailable
  }

  window.trainer = {
    library: () => rpc('library'),
    open: id => rpc('open', { id }),
    attach: selection => rpc('attach', selection),
    launch: id => rpc('launch', { id }),
    hustleSession: id => rpc('hustleSession', { id }),
    startHustleSession: value => rpc('startHustleSession', value),
    locateGame: id => rpc('locateGame', { id }),
    activate: control => rpc('activate', control),
    disable: control => rpc('disable', control),
    detach: async () => {
      syncOverlayDock(null, false, false, false);
      return await rpc('detach');
    },
    stopScript: () => rpc('stopScript'),
    status: () => rpc('status'),
    drawingMode: value => rpc('drawingMode', value),
    reconnect: () => rpc('reconnect'),
    maker: async id => {
      const res = await rpc('maker', id ? { id } : {});
      const target = res?.navigateTo || (id ? `/maker/?project=${encodeURIComponent(id)}` : '/maker/');
      window.location.assign(target);
      return res;
    },
    setKeybind: value => rpc('keybind', value),
    setOverlayShortcut: value => rpc('overlayShortcut', value),
    getOverlayPreferences: () => rpc('overlayPreferences'),
    setOverlayPreferences: value => rpc('setOverlayPreferences', value),
    overlayMotionDone: value => rpc('overlayMotionDone', value),
    keybindEditing: editing => rpc('keybindEditing', { editing }),
    overlay: async (id, visible, gameMenu = false, internalMenu = false) => {
      const state = await rpc('overlay', { id, visible, gameMenu, internalMenu });
      syncOverlayDock(id, Boolean(state?.visible), gameMenu, internalMenu);
      return state;
    },
    showMain: async () => {
      await rpc('showMain');
      if (window.parent && window.parent !== window) {
        window.parent.postMessage({ type: 'trainer-studio:close-overlay' }, window.location.origin);
      } else {
        window.location.assign('/');
      }
    },
    image: (pack, key) => rpc('image', { pack, key }),
    minimize: () => {},
    maximize: () => {
      if (!document.fullscreenElement) {
        document.documentElement.requestFullscreen?.().catch(() => {});
      } else {
        document.exitFullscreen?.().catch(() => {});
      }
    },
    close: () => {
      const isOverlayWindow = new URLSearchParams(window.location.search).get('overlay') === '1';
      if (isOverlayWindow && window.parent && window.parent !== window) {
        void rpc('overlay', { visible: false });
        window.parent.postMessage({ type: 'trainer-studio:close-overlay' }, window.location.origin);
      }
    },
    onEvent: callback => {
      listeners.add(callback);
      return () => listeners.delete(callback);
    }
  };

  window.addEventListener('message', event => {
    if (event.origin === window.location.origin && event.data?.type === 'trainer-studio:close-overlay') {
      void rpc('overlay', { visible: false });
      syncOverlayDock(null, false, false, false);
    }
  });

  window.addEventListener('DOMContentLoaded', () => {
    const isOverlayWindow = new URLSearchParams(window.location.search).get('overlay') === '1';
    if (isOverlayWindow) return;
    const titlebar = document.querySelector('header.titlebar');
    if (!titlebar || titlebar.querySelector('.web-studio-nav')) return;

    const nav = document.createElement('nav');
    nav.className = 'web-studio-nav';
    nav.setAttribute('aria-label', 'Trainer Studio views');

    const links = [
      { href: '/', label: 'Launcher', current: true },
      { href: '/maker/', label: 'Trainer Maker', current: false },
      { href: '/guide', label: 'Module Guide (190)', current: false }
    ];
    for (const item of links) {
      const a = document.createElement('a');
      a.href = item.href;
      a.textContent = item.label;
      if (item.current) a.setAttribute('aria-current', 'page');
      nav.append(a);
    }

    const appearanceBtn = titlebar.querySelector('.appearance-trigger');
    if (appearanceBtn && appearanceBtn.nextSibling) {
      titlebar.insertBefore(nav, appearanceBtn.nextSibling);
    } else {
      titlebar.prepend(nav);
    }
  });
})();
