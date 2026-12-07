'use strict';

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
