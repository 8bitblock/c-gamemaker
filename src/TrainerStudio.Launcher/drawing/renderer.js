'use strict';
(function (root) {
  const schema = typeof module === 'object' && module.exports ? require('./frame.js') : root.DrawingFrame;
  function createDrawingRenderer(canvas, environment = {}) {
    const context = canvas.getContext('2d');
    if (!context) throw new Error('A 2D drawing canvas is unavailable.');
    const now = environment.now || (() => Date.now());
    const requestFrame = environment.requestAnimationFrame || root.requestAnimationFrame.bind(root);
    const cancelFrame = environment.cancelAnimationFrame || root.cancelAnimationFrame.bind(root);
    const defer = environment.setTimeout || root.setTimeout.bind(root), cancel = environment.clearTimeout || root.clearTimeout.bind(root);
    const pixelRatio = environment.pixelRatio || (() => root.devicePixelRatio || 1);
    const onPaint = environment.onPaint || (() => {});
    let frames = [], revision = -1, pending = null, paintFallback = null, expiry = null, disposed = false, paintToken = null;
    function painted() { const token = paintToken; paintToken = null; if (token !== null) onPaint(token); }
    function clearCanvas() { context.setTransform(1, 0, 0, 1, 0, 0); context.clearRect(0, 0, canvas.width, canvas.height); }
    function schedule() {
      if (disposed || pending !== null) return;
      pending = requestFrame(paint);
      // Chromium can suspend rAF until a hidden BrowserWindow is shown. The
      // first frame must actually draw before its receipt permits showing it.
      // Race one bounded timer against rAF; whichever paints cancels the other.
      paintFallback = defer(paint, 34);
    }
    function scheduleExpiry() {
      if (expiry !== null) cancel(expiry);
      expiry = null;
      if (frames.length) expiry = defer(() => { expiry = null; schedule(); }, Math.max(1, Math.min(...frames.map(frame => frame.expiresAt)) - now()));
    }
    function paint() {
      if (pending !== null) cancelFrame(pending);
      if (paintFallback !== null) cancel(paintFallback);
      pending = paintFallback = null; if (disposed) return;
      frames = frames.filter(frame => frame.expiresAt > now());
      const css = canvas.getBoundingClientRect();
      if (!Number.isFinite(css.width) || !Number.isFinite(css.height) || css.width <= 0 || css.height <= 0) { clearCanvas(); scheduleExpiry(); painted(); return; }
      // Bound the bitmap even if a window/monitor reports extreme dimensions.
      const ratio = Math.min(Math.max(0.25, Math.min(8, pixelRatio() || 1)), 16384 / css.width, 16384 / css.height, Math.sqrt(64 * 1024 * 1024 / (css.width * css.height)));
      const width = Math.max(1, Math.round(css.width * ratio)), height = Math.max(1, Math.round(css.height * ratio));
      if (canvas.width !== width) canvas.width = width;
      if (canvas.height !== height) canvas.height = height;
      clearCanvas();
      for (const frame of frames) {
        context.setTransform(width / frame.width, 0, 0, height / frame.height, 0, 0);
        for (const command of frame.commands) {
          context.strokeStyle = context.fillStyle = command.color;
          context.lineWidth = command.thickness;
          if (command.kind === 'line') { context.beginPath(); context.moveTo(command.x, command.y); context.lineTo(command.x2, command.y2); context.stroke(); }
          else if (command.kind === 'box') context[command.filled ? 'fillRect' : 'strokeRect'](command.x, command.y, command.width, command.height);
          else if (command.kind === 'circle') { context.beginPath(); context.arc(command.x, command.y, command.radius, 0, Math.PI * 2); context[command.filled ? 'fill' : 'stroke'](); }
          else { context.font = `${command.fontSize}px system-ui, sans-serif`; context.textAlign = 'left'; context.textBaseline = 'top'; context.fillText(command.text, command.x, command.y); }
        }
      }
      scheduleExpiry(); painted();
    }
    function accept(update) {
      if (disposed || !update || typeof update.token !== 'string' || !/^[0-9a-f-]{36}$/i.test(update.token) || !Number.isSafeInteger(update.revision) || update.revision <= revision || !Array.isArray(update.frames) || update.frames.length > schema.LIMITS.runs) return false;
      let next;
      try {
        next = update.frames.map(frame => {
          if (!frame || typeof frame.expiresAt !== 'number' || !Number.isFinite(frame.expiresAt) || frame.expiresAt > now() + 2000) throw new TypeError('Invalid drawing expiry.');
          return { ...schema.normalizeFrame(frame), expiresAt: frame.expiresAt };
        }).filter(frame => frame.expiresAt > now());
      } catch { return false; }
      revision = update.revision; frames = next; paintToken = update.token; schedule(); return true;
    }
    function dispose() {
      if (disposed) return;
      disposed = true; frames = [];
      if (pending !== null) cancelFrame(pending);
      if (paintFallback !== null) cancel(paintFallback);
      if (expiry !== null) cancel(expiry);
      pending = paintFallback = expiry = null; clearCanvas();
    }
    return Object.freeze({ accept, resize: schedule, dispose });
  }
  if (typeof module === 'object' && module.exports) module.exports = { createDrawingRenderer };
  else {
    const renderer = createDrawingRenderer(root.document.getElementById('drawing'), { onPaint: root.trainerDrawing.painted });
    const unsubscribe = root.trainerDrawing.onFrame(renderer.accept);
    root.addEventListener('resize', renderer.resize);
    root.addEventListener('pagehide', () => { unsubscribe(); renderer.dispose(); }, { once: true });
  }
})(typeof globalThis === 'object' ? globalThis : this);
