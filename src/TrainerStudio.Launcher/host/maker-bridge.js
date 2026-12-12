'use strict';
(function initMakerHostBridge() {
  if (window.maker) return;

  const listeners = new Set();
  const params = new URLSearchParams(window.location.search);
  const initialProjectId = params.get('project') || null;

  async function invoke(method, parameters) {
    const res = await fetch('/api/maker/invoke', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ method, parameters: parameters === undefined ? {} : parameters })
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) {
      throw new Error(data.error || `Maker request "${method}" failed (${res.status}).`);
    }
    return data;
  }

  const events = new EventSource('/api/events?channel=maker');
  events.onmessage = msg => {
    try {
      const event = JSON.parse(msg.data);
      for (const listener of listeners) listener(event);
    } catch {
      // Ignore malformed SSE payloads.
    }
  };

  window.maker = {
    invoke,
    chooseExecutable: async () => {
      const res = await fetch('/api/maker/presets').then(r => r.json()).catch(() => ({ executables: [] }));
      return res.executables?.[0]?.executablePath || 'C:\\Games\\Sample\\Game.exe';
    },
    chooseFile: async () => null,
    chooseFolder: async () => null,
    saveFile: async () => null,
    initialProject: async () => initialProjectId,
    projectIcon: async projectId => {
      const res = await fetch(`/api/maker/icon/${encodeURIComponent(projectId)}`).then(r => r.json()).catch(() => ({}));
      return res.icon || null;
    },
    copyText: async text => {
      try {
        await navigator.clipboard.writeText(String(text ?? ''));
        return true;
      } catch {
        return false;
      }
    },
    ready: async () => true,
    confirmClose: async () => true,
    setHotkeys: async () => [],
    showFolder: async () => true,
    openClassic: async () => {
      window.location.href = '/';
      return true;
    },
    onEvent: callback => {
      listeners.add(callback);
      return () => listeners.delete(callback);
    }
  };

  window.addEventListener('DOMContentLoaded', () => {
    document.body.classList.add('browser-hosted');
    const slot = document.getElementById('host-nav-slot') || document.querySelector('header.app-header');
    if (slot && !document.getElementById('host-nav-links')) {
      const nav = document.createElement('nav');
      nav.id = 'host-nav-links';
      nav.className = 'host-nav-links';
      nav.setAttribute('aria-label', 'Workspace navigation');
      nav.innerHTML =
        '<a href="/">Launcher</a>' +
        '<a href="/maker/" class="active" aria-current="page">Maker</a>' +
        '<a href="/guide">190-Module Guide</a>';
      slot.appendChild(nav);
    }
  });
})();
