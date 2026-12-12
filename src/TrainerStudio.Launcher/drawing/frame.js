'use strict';
(function (root) {
  const LIMITS = Object.freeze({ commands: 512, runs: 64, coordinate: 1000000, viewport: 32768, lifetimeMin: 50, lifetimeMax: 2000 });
  const SUPPORTED_KINDS = ['line', 'box', 'cornerBox', 'circle', 'text', 'healthBar', 'progressBar', 'crosshair', 'polygon'];
  const coordinateKeys = ['x', 'y', 'x2', 'y2', 'width', 'height', 'radius', 'cornerLength', 'gap', 'current', 'max'];
  function number(value, minimum, maximum, label) {
    if (typeof value !== 'number' || !Number.isFinite(value) || value < minimum || value > maximum) throw new TypeError(`Invalid drawing ${label}.`);
    return value;
  }
  function validColor(color) {
    return typeof color === 'string' && /^#[0-9a-f]{6}([0-9a-f]{2})?$/i.test(color);
  }
  function normalizeFrame(value) {
    if (!value || typeof value !== 'object' || !Array.isArray(value.commands) || value.commands.length > LIMITS.commands) throw new TypeError('Invalid drawing frame.');
    const width = number(value.width, 1, LIMITS.viewport, 'viewport width');
    const height = number(value.height, 1, LIMITS.viewport, 'viewport height');
    const lifetimeMilliseconds = number(value.lifetimeMilliseconds ?? 2000, LIMITS.lifetimeMin, LIMITS.lifetimeMax, 'lifetime');
    if (!Number.isSafeInteger(lifetimeMilliseconds)) throw new TypeError('Invalid drawing lifetime.');
    const commands = value.commands.map(source => {
      if (!source || typeof source !== 'object' || !SUPPORTED_KINDS.includes(source.kind)) throw new TypeError('Invalid drawing command.');
      for (const key of coordinateKeys) {
        if (source[key] !== undefined) {
          const min = ['width', 'height', 'radius', 'cornerLength', 'gap'].includes(key) ? 0 : -LIMITS.coordinate;
          number(source[key], min, LIMITS.coordinate, key);
        }
      }
      const defaultOutline = source.kind === 'cornerBox' || source.kind === 'crosshair';
      const isPolygon = source.kind === 'polygon';
      const command = {
        kind: source.kind,
        x: number(isPolygon && source.x === undefined ? 0 : source.x, -LIMITS.coordinate, LIMITS.coordinate, 'x'),
        y: number(isPolygon && source.y === undefined ? 0 : source.y, -LIMITS.coordinate, LIMITS.coordinate, 'y'),
        color: source.color === undefined ? '#FFFFFF' : source.color,
        thickness: number(source.thickness === undefined ? 1.5 : source.thickness, 0.25, 64, 'thickness'),
        fontSize: number(source.fontSize === undefined ? 14 : source.fontSize, 6, 128, 'font size'),
        filled: source.filled === undefined ? false : Boolean(source.filled),
        outline: source.outline === undefined ? defaultOutline : Boolean(source.outline)
      };
      if (!validColor(command.color)) throw new TypeError('Invalid drawing style.');
      if (source.opacity !== undefined) {
        command.opacity = number(source.opacity, 0, 1, 'opacity');
      }
      if (source.background !== undefined) {
        if (!validColor(source.background)) throw new TypeError('Invalid drawing background color.');
        command.background = source.background;
      }
      if (source.text !== undefined && (typeof source.text !== 'string' || source.text.length > 256)) throw new TypeError('Invalid drawing text.');
      if (command.kind === 'line') {
        command.x2 = number(source.x2, -LIMITS.coordinate, LIMITS.coordinate, 'x2');
        command.y2 = number(source.y2, -LIMITS.coordinate, LIMITS.coordinate, 'y2');
      } else if (command.kind === 'box' || command.kind === 'cornerBox') {
        command.width = number(source.width, 0, LIMITS.coordinate, 'box width');
        command.height = number(source.height, 0, LIMITS.coordinate, 'box height');
        if (command.kind === 'cornerBox') {
          command.cornerLength = number(source.cornerLength ?? Math.max(6, Math.round(Math.min(command.width, command.height) * 0.25)), 0, LIMITS.coordinate, 'cornerLength');
        }
      } else if (command.kind === 'circle' || command.kind === 'crosshair') {
        command.radius = number(source.radius ?? source.size ?? 10, 0, LIMITS.coordinate, 'radius');
        if (command.kind === 'crosshair') {
          command.gap = number(source.gap ?? 4, 0, LIMITS.coordinate, 'gap');
        }
      } else if (command.kind === 'healthBar' || command.kind === 'progressBar') {
        command.width = number(source.width ?? 64, 1, LIMITS.coordinate, 'bar width');
        command.height = number(source.height ?? 6, 1, LIMITS.coordinate, 'bar height');
        command.current = number(source.current ?? 100, -LIMITS.coordinate, LIMITS.coordinate, 'current');
        command.max = number(source.max ?? 100, 0.0001, LIMITS.coordinate, 'max');
        if (source.text !== undefined) command.text = source.text;
      } else if (command.kind === 'polygon') {
        if (!Array.isArray(source.points) || source.points.length < 2 || source.points.length > 128) throw new TypeError('Invalid polygon points.');
        command.points = source.points.map(pt => ({
          x: number(pt.x, -LIMITS.coordinate, LIMITS.coordinate, 'polygon x'),
          y: number(pt.y, -LIMITS.coordinate, LIMITS.coordinate, 'polygon y')
        }));
      } else {
        if (typeof source.text !== 'string') throw new TypeError('Invalid drawing text.');
        command.text = source.text;
        command.align = ['left', 'center', 'right'].includes(source.align) ? source.align : 'left';
      }
      return command;
    });
    return { width, height, commands, lifetimeMilliseconds };
  }
  const api = Object.freeze({ normalizeFrame, LIMITS, SUPPORTED_KINDS });
  if (typeof module === 'object' && module.exports) module.exports = api;
  else root.DrawingFrame = api;
})(typeof globalThis === 'object' ? globalThis : this);
