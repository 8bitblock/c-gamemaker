'use strict';
(function (root) {
  const schema = typeof module === 'object' && module.exports ? require('./frame.js') : root.DrawingFrame;

  function drawCommand(context, command) {
    context.save();
    context.strokeStyle = command.color;
    context.fillStyle = command.color;
    context.lineWidth = command.thickness || 1.5;
    context.lineCap = 'round';
    context.lineJoin = 'round';

    if (command.kind === 'line') {
      if (command.outline) {
        context.strokeStyle = 'rgba(0, 0, 0, 0.65)';
        context.lineWidth = (command.thickness || 1.5) + 2;
        context.beginPath();
        context.moveTo(command.x, command.y);
        context.lineTo(command.x2, command.y2);
        context.stroke();
      }
      context.strokeStyle = command.color;
      context.lineWidth = command.thickness || 1.5;
      context.beginPath();
      context.moveTo(command.x, command.y);
      context.lineTo(command.x2, command.y2);
      context.stroke();
    } else if (command.kind === 'box') {
      if (command.filled) {
        context.fillRect(command.x, command.y, command.width, command.height);
      } else {
        if (command.outline) {
          context.strokeStyle = 'rgba(0, 0, 0, 0.72)';
          context.lineWidth = (command.thickness || 1.5) + 2;
          context.strokeRect(command.x, command.y, command.width, command.height);
        }
        context.strokeStyle = command.color;
        context.lineWidth = command.thickness || 1.5;
        context.strokeRect(command.x, command.y, command.width, command.height);
      }
    } else if (command.kind === 'cornerBox') {
      const { x, y, width: w, height: h } = command;
      const cl = Math.min(command.cornerLength || 12, w * 0.45, h * 0.45);
      const traceCorners = () => {
        context.beginPath();
        // Top-left
        context.moveTo(x, y + cl); context.lineTo(x, y); context.lineTo(x + cl, y);
        // Top-right
        context.moveTo(x + w - cl, y); context.lineTo(x + w, y); context.lineTo(x + w, y + cl);
        // Bottom-right
        context.moveTo(x + w, y + h - cl); context.lineTo(x + w, y + h); context.lineTo(x + w - cl, y + h);
        // Bottom-left
        context.moveTo(x + cl, y + h); context.lineTo(x, y + h); context.lineTo(x, y + h - cl);
        context.stroke();
      };
      if (command.outline) {
        context.strokeStyle = 'rgba(0, 0, 0, 0.8)';
        context.lineWidth = (command.thickness || 2) + 2;
        traceCorners();
      }
      context.strokeStyle = command.color;
      context.lineWidth = command.thickness || 2;
      traceCorners();
    } else if (command.kind === 'circle') {
      context.beginPath();
      context.arc(command.x, command.y, command.radius, 0, Math.PI * 2);
      if (command.filled) {
        context.fill();
      } else {
        if (command.outline) {
          context.strokeStyle = 'rgba(0, 0, 0, 0.7)';
          context.lineWidth = (command.thickness || 1.5) + 2;
          context.stroke();
        }
        context.strokeStyle = command.color;
        context.lineWidth = command.thickness || 1.5;
        context.stroke();
      }
    } else if (command.kind === 'crosshair') {
      const r = command.radius || 10;
      const g = command.gap || 4;
      const traceArms = () => {
        context.beginPath();
        context.moveTo(command.x - g - r, command.y); context.lineTo(command.x - g, command.y);
        context.moveTo(command.x + g, command.y); context.lineTo(command.x + g + r, command.y);
        context.moveTo(command.x, command.y - g - r); context.lineTo(command.x, command.y - g);
        context.moveTo(command.x, command.y + g); context.lineTo(command.x, command.y + g + r);
        context.stroke();
      };
      if (command.outline) {
        context.strokeStyle = 'rgba(0, 0, 0, 0.85)';
        context.lineWidth = (command.thickness || 2) + 2;
        traceArms();
      }
      context.strokeStyle = command.color;
      context.lineWidth = command.thickness || 2;
      traceArms();
      context.fillStyle = command.color;
      context.beginPath();
      context.arc(command.x, command.y, 1.5, 0, Math.PI * 2);
      context.fill();
    } else if (command.kind === 'healthBar') {
      const ratio = Math.max(0, Math.min(1, (command.current ?? 0) / Math.max(0.0001, command.max ?? 100)));
      const fill = ratio > 0.6 ? '#22C55E' : ratio > 0.3 ? '#F59E0B' : '#EF4444';
      context.fillStyle = 'rgba(9, 13, 20, 0.88)';
      context.fillRect(command.x - 1, command.y - 1, command.width + 2, command.height + 2);
      context.fillStyle = fill;
      context.fillRect(command.x, command.y, Math.round(command.width * ratio), command.height);
      context.strokeStyle = 'rgba(255, 255, 255, 0.25)';
      context.lineWidth = 1;
      context.strokeRect(command.x - 0.5, command.y - 0.5, command.width + 1, command.height + 1);
    } else if (command.kind === 'polygon' && Array.isArray(command.points) && command.points.length >= 2) {
      context.beginPath();
      context.moveTo(command.points[0].x, command.points[0].y);
      for (let i = 1; i < command.points.length; i++) context.lineTo(command.points[i].x, command.points[i].y);
      if (command.filled) {
        context.closePath();
        context.fill();
      } else {
        context.stroke();
      }
    } else if (command.kind === 'text') {
      const size = command.fontSize || 13;
      context.font = `600 ${size}px ui-monospace, SFMono-Regular, Menlo, Consolas, monospace`;
      context.textAlign = command.align || 'left';
      context.textBaseline = 'top';
      const metrics = context.measureText(command.text || '');
      const padX = 5, padY = 3;
      const boxW = Math.ceil(metrics.width) + padX * 2;
      const boxH = size + padY * 2;
      const bx = command.align === 'center' ? command.x - boxW / 2 : command.align === 'right' ? command.x - boxW : command.x;
      if (command.background) {
        context.fillStyle = command.background;
        context.fillRect(bx, command.y, boxW, boxH);
        context.strokeStyle = 'rgba(255, 255, 255, 0.14)';
        context.lineWidth = 1;
        context.strokeRect(bx + 0.5, command.y + 0.5, boxW - 1, boxH - 1);
      }
      if (command.outline) {
        context.fillStyle = 'rgba(0, 0, 0, 0.85)';
        context.fillText(command.text || '', command.x + padX + 1, command.y + padY + 1);
      }
      context.fillStyle = command.color;
      context.fillText(command.text || '', command.x + padX, command.y + padY);
    }
    context.restore();
  }

  function renderPreviewViewport(canvas, frame) {
    if (!canvas) return;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    const w = canvas.width || 640;
    const h = canvas.height || 360;
    ctx.setTransform(1, 0, 0, 1, 0, 0);

    // Subtle dark 3D viewport floor grid so projected ESP / camera / pos overlays have crisp depth context
    const grad = ctx.createLinearGradient(0, 0, 0, h);
    grad.addColorStop(0, '#0d1117');
    grad.addColorStop(0.54, '#131924');
    grad.addColorStop(1, '#0b0e14');
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, w, h);

    // Horizon line & perspective floor grid
    const horizonY = Math.round(h * 0.5);
    ctx.strokeStyle = 'rgba(148, 163, 184, 0.11)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(0, horizonY);
    ctx.lineTo(w, horizonY);
    for (let i = 1; i <= 6; i++) {
      const y = horizonY + Math.round((i * i / 36) * (h - horizonY));
      ctx.moveTo(0, y);
      ctx.lineTo(w, y);
    }
    for (let i = -6; i <= 6; i++) {
      ctx.moveTo(w / 2 + i * 24, horizonY);
      ctx.lineTo(w / 2 + i * 110, h);
    }
    ctx.stroke();

    if (!frame || !Array.isArray(frame.commands) || frame.commands.length === 0) {
      ctx.fillStyle = 'rgba(148, 163, 184, 0.72)';
      ctx.font = '500 13px system-ui, sans-serif';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.fillText('Run a script using draw.esp, draw.crosshair, camera, or pos to preview internal drawing.', w / 2, h / 2);
      return;
    }

    const normalized = schema ? schema.normalizeFrame(frame) : frame;
    ctx.setTransform(w / normalized.width, 0, 0, h / normalized.height, 0, 0);
    for (const cmd of normalized.commands) {
      drawCommand(ctx, cmd);
    }
    ctx.setTransform(1, 0, 0, 1, 0, 0);
  }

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
      const ratio = Math.min(Math.max(0.25, Math.min(8, pixelRatio() || 1)), 16384 / css.width, 16384 / css.height, Math.sqrt(64 * 1024 * 1024 / (css.width * css.height)));
      const width = Math.max(1, Math.round(css.width * ratio)), height = Math.max(1, Math.round(css.height * ratio));
      if (canvas.width !== width) canvas.width = width;
      if (canvas.height !== height) canvas.height = height;
      clearCanvas();
      for (const frame of frames) {
        context.setTransform(width / frame.width, 0, 0, height / frame.height, 0, 0);
        for (const command of frame.commands) {
          drawCommand(context, command);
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

  if (typeof module === 'object' && module.exports) {
    module.exports = { createDrawingRenderer, drawCommand, renderPreviewViewport };
  } else {
    root.TrainerDrawingEngine = Object.freeze({ drawCommand, renderPreviewViewport, createDrawingRenderer });
    if (root.document?.getElementById('drawing') && root.trainerDrawing) {
      const renderer = createDrawingRenderer(root.document.getElementById('drawing'), { onPaint: root.trainerDrawing.painted });
      const unsubscribe = root.trainerDrawing.onFrame(renderer.accept);
      root.addEventListener('resize', renderer.resize);
      root.addEventListener('pagehide', () => { unsubscribe(); renderer.dispose(); }, { once: true });
    }
  }
})(typeof globalThis === 'object' ? globalThis : this);
