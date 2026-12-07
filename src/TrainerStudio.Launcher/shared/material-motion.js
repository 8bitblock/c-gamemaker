(function (window) {
  'use strict';
  const { document } = window;
  const root = document.documentElement;
  const surfaces = 'button:not(.overlay-lock), .search-field, .control-row, .tool-card, .card, .detail-icon, .script-results, .sidebar, dialog[open], main';
  const waves = [];
  const painted = new Set();
  let frame;

  function active() {
    return root.dataset.uiMotion === 'on' &&
      (root.dataset.uiMaterial === 'aqua_flow' || document.body?.dataset.overlayMaterial === 'aqua_flow');
  }

  function clearSurface(surface) {
    surface.classList.remove('aqua-wave-host', 'aqua-wave-relative');
    surface.style.removeProperty('--aqua-crests');
    surface.style.removeProperty('--aqua-scroll-x');
    surface.style.removeProperty('--aqua-scroll-y');
    painted.delete(surface);
  }

  function clear() {
    if (frame !== undefined) window.cancelAnimationFrame(frame);
    frame = undefined;
    waves.length = 0;
    for (const surface of painted) clearSurface(surface);
  }

  // Two narrow concentric crests travel 112 logical pixels in 900 ms at normal speed.
  function crest(wave) {
    const progress = wave.age / 900;
    const radius = 4 + 112 * progress * (1.8 - .8 * progress);
    const echo = radius - (9 + 12 * progress);
    const energy = 1 - progress;
    const echoStops = echo < 2 ? '' :
      `transparent ${(echo - 2).toFixed(1)}px, rgb(131 237 226 / ${(.4 * energy).toFixed(3)}) ${echo.toFixed(1)}px, transparent ${(echo + 2).toFixed(1)}px,`;
    return `radial-gradient(circle at ${wave.x}% ${wave.y}%, ${echoStops}
      transparent ${(radius - 3).toFixed(1)}px, rgb(5 78 83 / ${(.55 * energy).toFixed(3)}) ${(radius - 1.5).toFixed(1)}px,
      rgb(200 255 242 / ${(.85 * energy).toFixed(3)}) ${radius.toFixed(1)}px, transparent ${(radius + 2).toFixed(1)}px)`;
  }

  function paint(time) {
    frame = undefined;
    if (!active()) { clear(); return; }
    const speed = Number(root.style.getPropertyValue('--ui-motion-speed')) || 1;
    const layers = new Map();
    for (let i = waves.length - 1; i >= 0; i--) {
      const wave = waves[i];
      wave.age += Math.max(0, time - wave.last) * speed;
      wave.last = Math.max(time, wave.last);
      if (wave.age >= 900 || !wave.surface.isConnected) { waves.splice(i, 1); continue; }
      if (!layers.has(wave.surface)) layers.set(wave.surface, []);
      layers.get(wave.surface).push(crest(wave));
    }
    for (const surface of painted) if (!layers.has(surface)) clearSurface(surface);
    for (const [surface, gradients] of layers) {
      if (!painted.has(surface)) {
        const position = window.getComputedStyle(surface).position;
        surface.classList.toggle('aqua-wave-relative', !position || position === 'static');
        surface.classList.add('aqua-wave-host');
        surface.style.setProperty('--aqua-scroll-x', surface.scrollLeft + 'px');
        surface.style.setProperty('--aqua-scroll-y', surface.scrollTop + 'px');
        painted.add(surface);
      }
      surface.style.setProperty('--aqua-crests', gradients.join(', '));
    }
    if (waves.length) frame = window.requestAnimationFrame(paint);
  }

  document.addEventListener('pointerdown', event => {
    if (!active() || event.button !== 0 || event.isPrimary === false || !(event.target instanceof window.Element) ||
        event.target.closest('.monaco-editor')) return;
    const surface = event.target.closest(surfaces);
    if (!surface) return;
    const bounds = surface.getBoundingClientRect();
    const width = surface.clientWidth || bounds.width, height = surface.clientHeight || bounds.height;
    const x = event.clientX - bounds.left - surface.clientLeft, y = event.clientY - bounds.top - surface.clientTop;
    // The captured target may be a modal dialog even when the press is on its backdrop.
    if (!width || !height || x < 0 || y < 0 || x > width || y > height) return;
    if (waves.length === 8) waves.shift();
    waves.push({ surface, x: (100 * x / width).toFixed(2), y: (100 * y / height).toFixed(2), age: 0, last: window.performance.now() });
    if (frame === undefined) frame = window.requestAnimationFrame(paint);
  }, { capture: true, passive: true });

  document.addEventListener('scroll', clear, { capture: true, passive: true });
  document.addEventListener('visibilitychange', () => { if (document.hidden) clear(); });
  window.addEventListener('pagehide', clear);
  window.addEventListener('blur', clear);
})(window);

// Light & Line uses one noninteractive sheet over the current panel. Work is
// event-driven; only Tracer keeps requesting frames while its short trail fades.
(function (window) {
  'use strict';
  const { document } = window;
  const root = document.documentElement;
  const finishes = new Set(['lumen', 'tracer', 'blueprint', 'halftone', 'contour']);
  const controls = 'button, input:not([type=hidden]), select, textarea, .search-field, .control-row, .tool-card, .card';
  const svgNS = 'http://www.w3.org/2000/svg';
  const trail = [];
  let sheet, frame, pointer, lastMaterial, focused = true, clock = 0, lastTime;

  function material() { return document.body?.dataset.overlayMaterial || root.dataset.uiMaterial; }
  function enabled() { return focused && root.dataset.uiMotion === 'on' && finishes.has(material()); }
  function node(tag, attributes = {}, text) {
    const element = document.createElementNS(svgNS, tag);
    for (const [key, value] of Object.entries(attributes)) element.setAttribute(key, String(value));
    if (text !== undefined) element.textContent = text;
    return element;
  }
  function reset() {
    if (frame !== undefined) window.cancelAnimationFrame(frame);
    frame = undefined; pointer = undefined; lastTime = undefined; clock = 0;
    trail.length = 0; sheet?.remove(); sheet = undefined;
  }
  function schedule() { if (frame === undefined) frame = window.requestAnimationFrame(paint); }
  function rect(element) {
    const b = element.getBoundingClientRect();
    return { x: b.left, y: b.top, width: b.width, height: b.height, right: b.left + b.width, bottom: b.top + b.height };
  }
  const decimal = value => Math.round(value * 10) / 10;
  const inside = (p, b) => p.x >= b.x && p.x <= b.right && p.y >= b.y && p.y <= b.bottom;
  function line(parent, x1, y1, x2, y2, attributes) {
    parent.append(node('line', { x1: decimal(x1), y1: decimal(y1), x2: decimal(x2), y2: decimal(y2), ...attributes }));
  }
  function label(parent, text, x, y, bounds) {
    const width = text.length * 6.2 + 10;
    x = Math.max(bounds.x + width / 2 + 3, Math.min(bounds.right - width / 2 - 3, x));
    y = Math.max(bounds.y + 10, Math.min(bounds.bottom - 10, y));
    parent.append(node('rect', { x: decimal(x - width / 2), y: decimal(y - 8), width, height: 16, rx: 2, class: 'electui-pointer-label-back' }));
    parent.append(node('text', { x: decimal(x), y: decimal(y), class: 'electui-pointer-label' }, text));
  }
  function border(parent, element, attributes = {}) {
    const b = rect(element);
    if (!b.width || !b.height) return;
    const radius = parseFloat(window.getComputedStyle(element).borderTopLeftRadius) || 0;
    parent.append(node('rect', { x: decimal(b.x + .5), y: decimal(b.y + .5), width: Math.max(0, decimal(b.width - 1)),
      height: Math.max(0, decimal(b.height - 1)), rx: radius, fill: 'none', ...attributes }));
  }
  function lamp(parent, defs, target) {
    const gradient = node('radialGradient', { id: 'electui-pointer-lamp', gradientUnits: 'userSpaceOnUse', cx: pointer.x, cy: pointer.y, r: 235 });
    gradient.append(node('stop', { offset: 0, class: 'electui-lamp-stop', 'stop-opacity': 1 }),
      node('stop', { offset: .42, class: 'electui-lamp-stop', 'stop-opacity': .42 }),
      node('stop', { offset: 1, class: 'electui-lamp-stop', 'stop-opacity': 0 }));
    defs.append(gradient);
    parent.append(node('circle', { cx: pointer.x, cy: pointer.y, r: 235, fill: 'url(#electui-pointer-lamp)', opacity: .11 }));
    // Bound both measurement and drawing, even in a large trainer library.
    const scope = target.closest('dialog, .tool-card, .card, .controls, .project-grid, .game-grid, main') || document.body;
    let inspected = 0, drawn = 0;
    for (const element of scope.querySelectorAll(controls)) {
      if (++inspected > 120 || drawn >= 24) break;
      if (element.closest('.monaco-editor') || element.hidden) continue;
      const b = rect(element);
      if (!b.width || !b.height || b.right < pointer.x - 235 || b.x > pointer.x + 235 || b.bottom < pointer.y - 235 || b.y > pointer.y + 235) continue;
      border(parent, element, { stroke: 'url(#electui-pointer-lamp)', 'stroke-width': 1.2, opacity: .75 }); drawn++;
    }
  }
  function drafting(parent, bounds, target) {
    const guides = node('g', { class: 'electui-drafting-guides' });
    line(guides, bounds.x, pointer.y, bounds.right, pointer.y);
    line(guides, pointer.x, bounds.y, pointer.x, bounds.bottom);
    parent.append(guides);
    const control = target.closest('button, input:not([type=hidden]), select, textarea, .search-field');
    const b = control && rect(control);
    if (!b || !b.width || !b.height || !inside(pointer, b)) {
      label(parent, `${Math.round(pointer.x - bounds.x)}, ${Math.round(pointer.y - bounds.y)}`, pointer.x + 42, pointer.y + 19, bounds);
      return;
    }
    const dimensions = node('g', { class: 'electui-drafting-dimensions' });
    const above = b.y - 23 > bounds.y;
    const y = above ? b.y - 12 : b.bottom + 12;
    const x = b.right + 48 < bounds.right ? b.right + 12 : b.x - 12;
    const edgeY = above ? b.y - 3 : b.bottom + 3;
    const outerY = y + (above ? -4 : 4);
    line(dimensions, b.x, y, b.right, y);
    line(dimensions, b.x, edgeY, b.x, outerY);
    line(dimensions, b.right, edgeY, b.right, outerY);
    line(dimensions, x, b.y, x, b.bottom);
    const edgeX = x > b.x ? b.right + 3 : b.x - 3;
    const outerX = x + (x > b.x ? 4 : -4);
    line(dimensions, edgeX, b.y, outerX, b.y);
    line(dimensions, edgeX, b.bottom, outerX, b.bottom);
    for (const point of [[b.x, y], [b.right, y], [x, b.y], [x, b.bottom]]) line(dimensions, point[0] - 3, point[1] + 3, point[0] + 3, point[1] - 3);
    parent.append(dimensions);
    label(parent, `${Math.round(b.width)}`, b.x + b.width / 2, y, bounds);
    label(parent, `${Math.round(b.height)}`, x + (x > b.x ? 17 : -17), b.y + b.height / 2, bounds);
  }
  function dots(parent) {
    // A small fixed grid follows the screen, and dot radius swells toward the
    // pointer. No full-window raster, blur, or per-control effect is needed.
    const dots = node('g', { class: 'electui-pointer-dots' });
    const reach = 112, step = 10;
    for (let x = Math.floor((pointer.x - reach) / step) * step; x < pointer.x + reach; x += step) {
      for (let y = Math.floor((pointer.y - reach) / step) * step; y < pointer.y + reach; y += step) {
        const fall = 1 - Math.hypot(x - pointer.x, y - pointer.y) / reach;
        if (fall > 0) dots.append(node('circle', { cx: x, cy: y, r: decimal(.35 + 1.65 * fall * fall), opacity: decimal(.1 + .22 * fall) }));
      }
    }
    parent.append(dots);
  }
  function contours(parent, bounds) {
    const lines = node('g', { class: 'electui-pointer-contours' });
    for (let ring = 0; ring < 8; ring++) {
      const radius = 19 + ring * 19;
      const points = [];
      for (let i = 0; i <= 48; i++) {
        const angle = Math.PI * 2 * i / 48;
        const swell = 1 + .075 * Math.sin(angle * 3 + pointer.x * .002) + .045 * Math.cos(angle * 5 + pointer.y * .002);
        points.push(`${i ? 'L' : 'M'}${decimal(pointer.x + radius * swell * Math.cos(angle))},${decimal(pointer.y + radius * swell * .82 * Math.sin(angle))}`);
      }
      lines.append(node('path', { d: points.join(' ') + ' Z', opacity: ring % 3 ? .13 : .25, 'stroke-width': ring % 3 ? 1 : 1.3 }));
    }
    parent.append(lines);
    parent.append(node('path', { d: `M${pointer.x},${pointer.y - 5}l4.5,8h-9Z`, class: 'electui-pointer-summit' }));
    const height = Math.max(0, 1480 - Math.round(Math.hypot(pointer.x - bounds.width * .74, (pointer.y - bounds.height * .16) / .82) * 1.25));
    label(parent, `${height} m`, pointer.x + 35, pointer.y - 14, bounds);
  }
  function trace(parent, target, bounds) {
    while (trail.length && clock - trail[0].time >= 700) trail.shift();
    const group = node('g', { class: 'electui-pointer-trail', 'stroke-linecap': 'round', 'stroke-linejoin': 'round', fill: 'none' });
    for (let i = 1; i < trail.length; i++) {
      const from = trail[i - 1], to = trail[i], life = 1 - (clock - to.time) / 700;
      if (Math.hypot(to.x - from.x, to.y - from.y) > 260) continue;
      line(group, from.x, from.y, to.x, to.y, { opacity: decimal(.1 * life), 'stroke-width': decimal(3 + 6 * life) });
      line(group, from.x, from.y, to.x, to.y, { opacity: decimal(.8 * life * life), 'stroke-width': decimal(.6 + 1.4 * life) });
    }
    parent.append(group);
    const control = target.closest(controls);
    if (control) border(parent, control, { class: 'electui-pointer-edge', 'stroke-width': 1.4, 'stroke-dasharray': '40 90', 'stroke-dashoffset': decimal(-clock * .12) });
    parent.append(node('rect', { x: bounds.x + 1, y: bounds.y + 1, width: Math.max(0, bounds.width - 2), height: Math.max(0, bounds.height - 2),
      rx: 10, class: 'electui-pointer-edge', fill: 'none', opacity: .5, 'stroke-dasharray': '90 240', 'stroke-dashoffset': decimal(-clock * .08) }));
    const head = trail.at(-1);
    if (head) parent.append(node('circle', { cx: head.x, cy: head.y, r: 2, class: 'electui-pointer-head', opacity: decimal(1 - (clock - head.time) / 700) }));
    if (trail.length) schedule();
  }
  function advance(time) {
    const speed = Math.max(.25, Math.min(4, Number(root.style.getPropertyValue('--ui-motion-speed')) || 1));
    if (lastTime !== undefined) clock += Math.max(0, time - lastTime) * speed;
    lastTime = time;
  }
  function paint(time) {
    frame = undefined;
    if (!enabled() || !pointer?.target.isConnected || material() !== lastMaterial) { reset(); return; }
    advance(time);
    const target = pointer.target;
    if (target.closest('dialog:not([open])')) { reset(); return; }
    const dialog = target.closest('dialog[open]');
    // A native modal owns a top layer; its effect must live in that same layer.
    const owner = dialog || document.body;
    const bounds = dialog ? rect(dialog) : { x: 0, y: 0, width: window.innerWidth, height: window.innerHeight, right: window.innerWidth, bottom: window.innerHeight };
    if (!inside(pointer, bounds)) { reset(); return; }
    if (!sheet) sheet = node('svg', { class: 'electui-pointer-sheet', 'aria-hidden': 'true', focusable: 'false' });
    if (sheet.parentNode !== owner) owner.append(sheet);
    sheet.dataset.material = lastMaterial;
    sheet.setAttribute('viewBox', `0 0 ${window.innerWidth} ${window.innerHeight}`);
    const defs = node('defs'), clip = node('clipPath', { id: 'electui-pointer-clip' });
    clip.append(node('rect', { x: bounds.x, y: bounds.y, width: bounds.width, height: bounds.height, rx: dialog ? 12 : 0 }));
    defs.append(clip);
    const ink = node('g', { 'clip-path': 'url(#electui-pointer-clip)' });
    if (lastMaterial === 'lumen') lamp(ink, defs, target);
    if (lastMaterial === 'tracer') trace(ink, target, bounds);
    if (lastMaterial === 'blueprint') drafting(ink, bounds, target);
    if (lastMaterial === 'halftone') dots(ink);
    if (lastMaterial === 'contour') contours(ink, bounds);
    sheet.replaceChildren(defs, ink);
  }
  function move(event) {
    if (!enabled() || event.isPrimary === false || event.pointerType === 'touch' || !(event.target instanceof window.Element)) return;
    if (event.target.closest('.monaco-editor, .window-actions') || !Number.isFinite(event.clientX) || !Number.isFinite(event.clientY)) { reset(); return; }
    if (lastMaterial !== material()) reset();
    lastMaterial = material();
    advance(window.performance.now());
    pointer = { x: event.clientX, y: event.clientY, target: event.target };
    if (lastMaterial === 'tracer') {
      const previous = trail.at(-1);
      if (!previous || Math.hypot(pointer.x - previous.x, pointer.y - previous.y) >= 2) {
        if (trail.length >= 28) trail.shift();
        trail.push({ x: pointer.x, y: pointer.y, time: clock });
      }
    }
    schedule();
  }
  document.addEventListener('pointermove', move, { capture: true, passive: true });
  document.addEventListener('pointerdown', move, { capture: true, passive: true });
  document.addEventListener('pointerout', event => { if (!event.relatedTarget) reset(); }, { passive: true });
  document.addEventListener('scroll', reset, { capture: true, passive: true });
  document.addEventListener('visibilitychange', () => { if (document.hidden) reset(); });
  window.addEventListener('blur', () => { focused = false; reset(); });
  window.addEventListener('focus', () => { focused = true; });
  window.addEventListener('resize', reset);
  window.addEventListener('pagehide', reset);
  function preferencesChanged() { if (!enabled() || material() !== lastMaterial) reset(); }
  window.addEventListener('studio-appearance-change', preferencesChanged);
  const observer = new window.MutationObserver(preferencesChanged);
  observer.observe(root, { attributes: true, attributeFilter: ['data-ui-material', 'data-ui-motion'] });
  if (document.body) observer.observe(document.body, { attributes: true, attributeFilter: ['data-overlay-material'] });
})(window);
