'use strict';

(function () {
  const STORAGE_KEY = 'trainerStudio.renderOptions.v1';
  const DEFAULTS = Object.freeze({
    opacity: 1,
    scale: 1,
    espStyle: 'auto',
    outlines: true,
    showGrid: true,
    fpsCap: 60
  });
  const listeners = new Set();

  function clampOptions(raw) {
    if (!raw || typeof raw !== 'object') return { ...DEFAULTS };
    const opacity = typeof raw.opacity === 'number' && Number.isFinite(raw.opacity) ? Math.max(0.25, Math.min(1, raw.opacity)) : DEFAULTS.opacity;
    const scale = typeof raw.scale === 'number' && Number.isFinite(raw.scale) ? Math.max(0.75, Math.min(1.75, raw.scale)) : DEFAULTS.scale;
    const espStyle = ['auto', 'corner', 'box', 'minimal'].includes(raw.espStyle) ? raw.espStyle : DEFAULTS.espStyle;
    const outlines = raw.outlines === undefined ? DEFAULTS.outlines : Boolean(raw.outlines);
    const showGrid = raw.showGrid === undefined ? DEFAULTS.showGrid : Boolean(raw.showGrid);
    const fpsCap = [0, 30, 60, 120].includes(Number(raw.fpsCap)) ? Number(raw.fpsCap) : DEFAULTS.fpsCap;
    return { opacity, scale, espStyle, outlines, showGrid, fpsCap };
  }

  function load() {
    try {
      const raw = window.localStorage?.getItem(STORAGE_KEY);
      if (raw) return clampOptions(JSON.parse(raw));
    } catch { /* ignore storage errors */ }
    return { ...DEFAULTS };
  }

  let currentOptions = load();

  function notify() {
    const snapshot = { ...currentOptions };
    for (const listener of listeners) {
      try { listener(snapshot); } catch { /* ignore listener error */ }
    }
  }

  function persist(next) {
    currentOptions = clampOptions(next);
    try { window.localStorage?.setItem(STORAGE_KEY, JSON.stringify(currentOptions)); } catch { /* ignore */ }
    notify();
    return { ...currentOptions };
  }

  window.TrainerDrawingOptions = Object.freeze({
    defaults: DEFAULTS,
    get() { return { ...currentOptions }; },
    update(patch) { return persist({ ...currentOptions, ...(patch || {}) }); },
    reset() { return persist({ ...DEFAULTS }); },
    subscribe(listener) {
      if (typeof listener !== 'function') return () => {};
      listeners.add(listener);
      return () => listeners.delete(listener);
    }
  });
})();

// Maker and Launcher expose the same Draw destination for the current
// attachment. Native presentation (and any desktop fallback) is host-owned.
window.createDrawingSettings = function (request, reportError) {
  const container = document.getElementById('drawing-settings');
  const select = document.getElementById('drawing-mode');
  const renderer = document.getElementById('internal-renderer');
  const status = document.getElementById('drawing-status');
  let attachment = null;
  let version = 0;
  let busy = false;
  let saving = false;

  function render() {
    container.hidden = !attachment;
    renderer.disabled = select.disabled = !attachment || saving || busy;
    select.value = attachment?.mode || 'auto';
    renderer.value = attachment?.renderer || 'auto';
    const message = attachment?.message || '';
    if (status.textContent !== message) status.textContent = message;
    status.hidden = !message;
  }
  function receive(value) {
    if (!attachment || value?.sessionId !== attachment.sessionId || value.processId !== attachment.processId ||
        !['auto', 'internal', 'desktop'].includes(value.mode)) return;
    version++;
    attachment.mode = value.mode;
    attachment.renderer = value.renderer || 'auto';
    attachment.message = value.backend !== 'idle' && typeof value.message === 'string' ? value.message : '';
    render();
  }
  async function sync(change) {
    const current = attachment, atStart = version;
    if (!current) return;
    try {
      const input = { id: current.id, sessionId: current.sessionId, ...change };
      const response = await request(input);
      // A delayed read must not replace a newer presentation status event.
      if (attachment === current && version === atStart) receive(response);
    } catch (error) {
      if (attachment === current && change) reportError(error);
    } finally {
      if (attachment === current && change) { saving = false; render(); }
    }
  }
  function save(change) {
    if (!attachment || busy || saving) return;
    version++; saving = true; renderer.disabled = select.disabled = true;
    void sync(change);
  }
  select.addEventListener('change', () => save({ mode: select.value }));
  renderer.addEventListener('change', () => save({ renderer: renderer.value }));
  return {
    // Read the host state once per attachment. This also restores the selected
    // mode when the user returns to a still-running project's workspace.
    bind(id, memory, disabled = false) {
      busy = disabled;
      if (!id || !memory?.attached || !memory.sessionId) {
        attachment = null; saving = false;
      } else if (id !== attachment?.id || memory.sessionId !== attachment.sessionId || memory.processId !== attachment.processId) {
        attachment = { id, sessionId: memory.sessionId, processId: memory.processId, mode: 'auto', message: '' };
        saving = false; version++;
        void sync();
      }
      render();
    },
    receive
  };
};
