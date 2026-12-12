'use strict';
(function (root) {
  const schema = typeof module === 'object' && module.exports ? require('./frame.js') : root.DrawingFrame;

  const DEFAULT_RENDER_OPTIONS = Object.freeze({
    opacity: 1,
    scale: 1,
    espStyle: 'auto', // 'auto' | 'corner' | 'box' | 'minimal'
    outlines: true,
    showGrid: true,
    fpsCap: 60
  });

  function normalizeRenderOptions(raw) {
    if (!raw || typeof raw !== 'object') return { ...DEFAULT_RENDER_OPTIONS };
    const opacity = typeof raw.opacity === 'number' && Number.isFinite(raw.opacity) ? Math.max(0.25, Math.min(1, raw.opacity)) : DEFAULT_RENDER_OPTIONS.opacity;
    const scale = typeof raw.scale === 'number' && Number.isFinite(raw.scale) ? Math.max(0.75, Math.min(1.75, raw.scale)) : DEFAULT_RENDER_OPTIONS.scale;
    const espStyle = ['auto', 'corner', 'box', 'minimal'].includes(raw.espStyle) ? raw.espStyle : DEFAULT_RENDER_OPTIONS.espStyle;
    const outlines = raw.outlines === undefined ? DEFAULT_RENDER_OPTIONS.outlines : Boolean(raw.outlines);
    const showGrid = raw.showGrid === undefined ? DEFAULT_RENDER_OPTIONS.showGrid : Boolean(raw.showGrid);
    const fpsCap = [0, 30, 60, 120].includes(Number(raw.fpsCap)) ? Number(raw.fpsCap) : DEFAULT_RENDER_OPTIONS.fpsCap;
    return { opacity, scale, espStyle, outlines, showGrid, fpsCap };
  }

  function resolveEffectiveKind(command, options) {
    if (!options || options.espStyle === 'auto') return command.kind;
    if (command.kind === 'box' && !command.filled && options.espStyle === 'corner') return 'cornerBox';
    if (command.kind === 'cornerBox' && options.espStyle === 'box') return 'box';
    return command.kind;
  }

  function drawCommand(context, command, options = null) {
    const opts = options ? normalizeRenderOptions(options) : null;
    const scale = opts ? opts.scale : 1;
    const baseThickness = (command.thickness || 1.5) * scale;
    const useOutline = opts
      ? (opts.outlines && opts.espStyle !== 'minimal' && (command.outline !== false || opts.espStyle === 'corner'))
      : Boolean(command.outline);
    const effectiveKind = resolveEffectiveKind(command, opts);

    if (typeof context.save === 'function') context.save();
    if (typeof context.globalAlpha === 'number' || opts || command.opacity !== undefined) {
      const cmdAlpha = typeof command.opacity === 'number' ? command.opacity : 1;
      const optAlpha = opts ? opts.opacity : 1;
      if (cmdAlpha < 1 || optAlpha < 1) context.globalAlpha = Math.max(0, Math.min(1, cmdAlpha * optAlpha));
    }

    context.strokeStyle = command.color;
    context.fillStyle = command.color;
    context.lineWidth = baseThickness;
    context.lineCap = 'round';
    context.lineJoin = 'round';

    if (effectiveKind === 'line') {
      if (useOutline) {
        context.strokeStyle = 'rgba(0, 0, 0, 0.68)';
        context.lineWidth = baseThickness + 2;
        context.beginPath();
        context.moveTo(command.x, command.y);
        context.lineTo(command.x2, command.y2);
        context.stroke();
      }
      context.strokeStyle = command.color;
      context.lineWidth = baseThickness;
      context.beginPath();
      context.moveTo(command.x, command.y);
      context.lineTo(command.x2, command.y2);
      context.stroke();
    } else if (effectiveKind === 'box') {
      if (command.filled) {
        context.fillRect(command.x, command.y, command.width, command.height);
      } else {
        if (useOutline) {
          context.strokeStyle = 'rgba(0, 0, 0, 0.72)';
          context.lineWidth = baseThickness + 2;
          context.strokeRect(command.x, command.y, command.width, command.height);
        }
        context.strokeStyle = command.color;
        context.lineWidth = baseThickness;
        context.strokeRect(command.x, command.y, command.width, command.height);
      }
    } else if (effectiveKind === 'cornerBox') {
      const { x, y, width: w, height: h } = command;
      const cl = Math.min((command.cornerLength || Math.max(8, Math.min(w, h) * 0.25)) * scale, w * 0.45, h * 0.45);
      const traceCorners = () => {
        context.beginPath();
        context.moveTo(x, y + cl); context.lineTo(x, y); context.lineTo(x + cl, y);
        context.moveTo(x + w - cl, y); context.lineTo(x + w, y); context.lineTo(x + w, y + cl);
        context.moveTo(x + w, y + h - cl); context.lineTo(x + w, y + h); context.lineTo(x + w - cl, y + h);
        context.moveTo(x + cl, y + h); context.lineTo(x, y + h); context.lineTo(x, y + h - cl);
        context.stroke();
      };
      if (useOutline) {
        context.strokeStyle = 'rgba(0, 0, 0, 0.8)';
        context.lineWidth = Math.max(baseThickness, 2 * scale) + 2;
        traceCorners();
      }
      context.strokeStyle = command.color;
      context.lineWidth = Math.max(baseThickness, 1.5 * scale);
      traceCorners();
    } else if (effectiveKind === 'circle') {
      context.beginPath();
      context.arc(command.x, command.y, command.radius, 0, Math.PI * 2);
      if (command.filled) {
        context.fill();
      } else {
        if (useOutline) {
          context.strokeStyle = 'rgba(0, 0, 0, 0.7)';
          context.lineWidth = baseThickness + 2;
          context.stroke();
        }
        context.strokeStyle = command.color;
        context.lineWidth = baseThickness;
        context.stroke();
      }
    } else if (effectiveKind === 'crosshair') {
      const r = (command.radius || 10) * scale;
      const g = (command.gap ?? 4) * scale;
      const traceArms = () => {
        context.beginPath();
        context.moveTo(command.x - g - r, command.y); context.lineTo(command.x - g, command.y);
        context.moveTo(command.x + g, command.y); context.lineTo(command.x + g + r, command.y);
        context.moveTo(command.x, command.y - g - r); context.lineTo(command.x, command.y - g);
        context.moveTo(command.x, command.y + g); context.lineTo(command.x, command.y + g + r);
        context.stroke();
      };
      if (useOutline) {
        context.strokeStyle = 'rgba(0, 0, 0, 0.85)';
        context.lineWidth = Math.max(baseThickness, 2 * scale) + 2;
        traceArms();
      }
      context.strokeStyle = command.color;
      context.lineWidth = Math.max(baseThickness, 1.5 * scale);
      traceArms();
      context.fillStyle = command.color;
      context.beginPath();
      context.arc(command.x, command.y, 1.5 * scale, 0, Math.PI * 2);
      context.fill();
    } else if (effectiveKind === 'healthBar' || effectiveKind === 'progressBar') {
      const ratio = Math.max(0, Math.min(1, (command.current ?? 0) / Math.max(0.0001, command.max ?? 100)));
      const fill = effectiveKind === 'healthBar'
        ? (ratio > 0.6 ? '#22C55E' : ratio > 0.3 ? '#F59E0B' : '#EF4444')
        : command.color;
      const isVertical = command.height > command.width * 1.5;
      const barW = isVertical ? Math.max(3, command.width * scale) : command.width;
      const barH = isVertical ? command.height : Math.max(3, command.height * scale);
      context.fillStyle = command.background || 'rgba(9, 13, 20, 0.88)';
      context.fillRect(command.x - 1, command.y - 1, barW + 2, barH + 2);
      context.fillStyle = fill;
      if (isVertical) {
        const fillH = Math.round(barH * ratio);
        context.fillRect(command.x, command.y + (barH - fillH), barW, fillH);
      } else {
        context.fillRect(command.x, command.y, Math.round(barW * ratio), barH);
      }
      if (!opts || opts.espStyle !== 'minimal') {
        context.strokeStyle = 'rgba(255, 255, 255, 0.25)';
        context.lineWidth = 1;
        context.strokeRect(command.x - 0.5, command.y - 0.5, barW + 1, barH + 1);
      }
      if (command.text) {
        const labelSize = Math.max(9, Math.round(10 * scale));
        context.font = `600 ${labelSize}px ui-monospace, SFMono-Regular, Menlo, Consolas, monospace`;
        context.textAlign = 'left';
        context.textBaseline = 'top';
        context.fillStyle = '#F8FAFC';
        context.fillText(command.text, command.x + 4, command.y + Math.max(0, Math.round((barH - labelSize) / 2)));
      }
    } else if (effectiveKind === 'polygon' && Array.isArray(command.points) && command.points.length >= 2) {
      context.beginPath();
      context.moveTo(command.points[0].x, command.points[0].y);
      for (let i = 1; i < command.points.length; i++) context.lineTo(command.points[i].x, command.points[i].y);
      if (command.filled) {
        if (typeof context.closePath === 'function') context.closePath();
        context.fill();
      } else {
        if (useOutline) {
          context.strokeStyle = 'rgba(0, 0, 0, 0.72)';
          context.lineWidth = baseThickness + 2;
          context.stroke();
        }
        context.strokeStyle = command.color;
        context.lineWidth = baseThickness;
        context.stroke();
      }
    } else if (effectiveKind === 'text') {
      const size = Math.round((command.fontSize || 14) * scale);
      const hasBg = Boolean(command.background) && (!opts || opts.espStyle !== 'minimal');
      context.font = hasBg
        ? `600 ${size}px ui-monospace, SFMono-Regular, Menlo, Consolas, monospace`
        : `${size}px ui-monospace, SFMono-Regular, Menlo, Consolas, monospace`;
      context.textAlign = command.align || 'left';
      context.textBaseline = 'top';
      const label = command.text || '';
      const padX = hasBg ? 5 : 0;
      const padY = hasBg ? 3 : 0;
      if (hasBg) {
        const measuredWidth = typeof context.measureText === 'function' ? context.measureText(label).width : label.length * size * 0.6;
        const boxW = Math.ceil(measuredWidth) + padX * 2;
        const boxH = size + padY * 2;
        const bx = command.align === 'center' ? command.x - boxW / 2 : command.align === 'right' ? command.x - boxW : command.x;
        context.fillStyle = command.background;
        context.fillRect(bx, command.y, boxW, boxH);
        context.strokeStyle = 'rgba(255, 255, 255, 0.14)';
        context.lineWidth = 1;
        context.strokeRect(bx + 0.5, command.y + 0.5, boxW - 1, boxH - 1);
      }
      const textX = command.align === 'center' || command.align === 'right' ? command.x : command.x + padX;
      const textY = command.y + padY;
      if (useOutline) {
        context.fillStyle = 'rgba(0, 0, 0, 0.85)';
        context.fillText(label, textX + 1, textY + 1);
      }
      context.fillStyle = command.color;
      context.fillText(label, textX, textY);
    }
    context.globalAlpha = 1;
    if (typeof context.restore === 'function') context.restore();
  }

  function renderPreviewViewport(canvas, frame, renderOptions = null) {
    if (!canvas) return { commands: 0, elapsedMs: 0 };
    const ctx = canvas.getContext('2d');
    if (!ctx) return { commands: 0, elapsedMs: 0 };
    const startedAt = typeof performance !== 'undefined' && performance.now ? performance.now() : Date.now();
    const opts = normalizeRenderOptions(renderOptions || root.TrainerDrawingOptions?.get?.());
    const w = canvas.width || 640;
    const h = canvas.height || 360;
    ctx.setTransform(1, 0, 0, 1, 0, 0);

    // Dark 3D viewport backdrop
    if (typeof ctx.createLinearGradient === 'function') {
      const grad = ctx.createLinearGradient(0, 0, 0, h);
      grad.addColorStop(0, '#0d1117');
      grad.addColorStop(0.54, '#131924');
      grad.addColorStop(1, '#0b0e14');
      ctx.fillStyle = grad;
    } else {
      ctx.fillStyle = '#0d1117';
    }
    ctx.fillRect(0, 0, w, h);

    // Optional perspective horizon floor grid & subtle compass ticks
    if (opts.showGrid) {
      const horizonY = Math.round(h * 0.5);
      ctx.strokeStyle = 'rgba(148, 163, 184, 0.12)';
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

      // Subtle center reticle reference tick
      ctx.strokeStyle = 'rgba(148, 163, 184, 0.18)';
      ctx.beginPath();
      ctx.moveTo(w / 2 - 8, horizonY); ctx.lineTo(w / 2 + 8, horizonY);
      ctx.moveTo(w / 2, horizonY - 8); ctx.lineTo(w / 2, horizonY + 8);
      ctx.stroke();
    }

    if (!frame || !Array.isArray(frame.commands) || frame.commands.length === 0) {
      ctx.fillStyle = 'rgba(148, 163, 184, 0.72)';
      ctx.font = '500 13px system-ui, sans-serif';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.fillText('Run a script using draw.esp, draw.crosshair, camera, or pos to preview internal drawing.', w / 2, h / 2);
      const elapsedMs = (typeof performance !== 'undefined' && performance.now ? performance.now() : Date.now()) - startedAt;
      return { commands: 0, elapsedMs };
    }

    const normalized = schema ? schema.normalizeFrame(frame) : frame;
    ctx.setTransform(w / normalized.width, 0, 0, h / normalized.height, 0, 0);
    for (const cmd of normalized.commands) {
      drawCommand(ctx, cmd, opts);
    }
    ctx.setTransform(1, 0, 0, 1, 0, 0);
    const elapsedMs = (typeof performance !== 'undefined' && performance.now ? performance.now() : Date.now()) - startedAt;
    return { commands: normalized.commands.length, elapsedMs };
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
    const getOptions = typeof environment.getOptions === 'function' ? environment.getOptions : () => null;
    let frames = [], revision = -1, pending = null, paintFallback = null, expiry = null, disposed = false, paintToken = null, lastPaintAt = -Infinity;
    function painted() { const token = paintToken; paintToken = null; if (token !== null) onPaint(token); }
    function clearCanvas() { context.setTransform(1, 0, 0, 1, 0, 0); context.clearRect(0, 0, canvas.width, canvas.height); }
    function schedule() {
      if (disposed || pending !== null) return;
      const opts = getOptions();
      const minInterval = opts && opts.fpsCap > 0 ? Math.floor(1000 / opts.fpsCap) : 0;
      const elapsed = now() - lastPaintAt;
      if (minInterval > 0 && elapsed < minInterval) {
        pending = defer(paint, minInterval - elapsed);
        return;
      }
      pending = requestFrame(paint);
      paintFallback = defer(paint, 34);
    }
    function scheduleExpiry() {
      if (expiry !== null) cancel(expiry);
      expiry = null;
      if (frames.length) expiry = defer(() => { expiry = null; schedule(); }, Math.max(1, Math.min(...frames.map(frame => frame.expiresAt)) - now()));
    }
    function paint() {
      if (pending !== null) { cancelFrame(pending); cancel(pending); }
      if (paintFallback !== null) cancel(paintFallback);
      pending = paintFallback = null; if (disposed) return;
      lastPaintAt = now();
      frames = frames.filter(frame => frame.expiresAt > now());
      const css = canvas.getBoundingClientRect();
      if (!Number.isFinite(css.width) || !Number.isFinite(css.height) || css.width <= 0 || css.height <= 0) { clearCanvas(); scheduleExpiry(); painted(); return; }
      const ratio = Math.min(Math.max(0.25, Math.min(8, pixelRatio() || 1)), 16384 / css.width, 16384 / css.height, Math.sqrt(64 * 1024 * 1024 / (css.width * css.height)));
      const width = Math.max(1, Math.round(css.width * ratio)), height = Math.max(1, Math.round(css.height * ratio));
      if (canvas.width !== width) canvas.width = width;
      if (canvas.height !== height) canvas.height = height;
      clearCanvas();
      const activeOptions = getOptions();
      for (const frame of frames) {
        context.setTransform(width / frame.width, 0, 0, height / frame.height, 0, 0);
        for (const command of frame.commands) {
          drawCommand(context, command, activeOptions);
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
      if (pending !== null) { cancelFrame(pending); cancel(pending); }
      if (paintFallback !== null) cancel(paintFallback);
      if (expiry !== null) cancel(expiry);
      pending = paintFallback = expiry = null; clearCanvas();
    }
    return Object.freeze({ accept, resize: schedule, dispose });
  }

  if (typeof module === 'object' && module.exports) {
    module.exports = { createDrawingRenderer, drawCommand, renderPreviewViewport, normalizeRenderOptions, DEFAULT_RENDER_OPTIONS };
  } else {
    root.TrainerDrawingEngine = Object.freeze({ drawCommand, renderPreviewViewport, createDrawingRenderer, normalizeRenderOptions, DEFAULT_RENDER_OPTIONS });
    if (root.document?.getElementById('drawing') && root.trainerDrawing) {
      const renderer = createDrawingRenderer(root.document.getElementById('drawing'), {
        onPaint: root.trainerDrawing.painted,
        getOptions: () => root.TrainerDrawingOptions?.get?.() || null
      });
      const unsubscribe = root.trainerDrawing.onFrame(renderer.accept);
      root.addEventListener('resize', renderer.resize);
      root.addEventListener('pagehide', () => { unsubscribe(); renderer.dispose(); }, { once: true });
    }
  }
})(typeof globalThis === 'object' ? globalThis : this);
