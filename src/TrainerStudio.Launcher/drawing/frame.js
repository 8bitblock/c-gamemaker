'use strict';
(function (root) {
  const LIMITS = Object.freeze({ commands: 512, runs: 64, coordinate: 1000000, viewport: 32768 });
  const coordinateKeys = ['x', 'y', 'x2', 'y2', 'width', 'height', 'radius'];
  function number(value, minimum, maximum, label) {
    if (typeof value !== 'number' || !Number.isFinite(value) || value < minimum || value > maximum) throw new TypeError(`Invalid drawing ${label}.`);
    return value;
  }
  function normalizeFrame(value) {
    if (!value || typeof value !== 'object' || !Array.isArray(value.commands) || value.commands.length > LIMITS.commands) throw new TypeError('Invalid drawing frame.');
    const width = number(value.width, 1, LIMITS.viewport, 'viewport width');
    const height = number(value.height, 1, LIMITS.viewport, 'viewport height');
    const lifetimeMilliseconds = number(value.lifetimeMilliseconds, 50, 2000, 'lifetime');
    if (!Number.isSafeInteger(lifetimeMilliseconds)) throw new TypeError('Invalid drawing lifetime.');
    const commands = value.commands.map(source => {
      if (!source || typeof source !== 'object' || !['line', 'box', 'circle', 'text'].includes(source.kind)) throw new TypeError('Invalid drawing command.');
      for (const key of coordinateKeys) if (source[key] !== undefined) number(source[key], ['width', 'height', 'radius'].includes(key) ? 0 : -LIMITS.coordinate, LIMITS.coordinate, key);
      const command = { kind: source.kind, x: number(source.x, -LIMITS.coordinate, LIMITS.coordinate, 'x'), y: number(source.y, -LIMITS.coordinate, LIMITS.coordinate, 'y'),
        color: source.color === undefined ? '#FFFFFF' : source.color,
        thickness: number(source.thickness === undefined ? 1 : source.thickness, 0.25, 64, 'thickness'),
        fontSize: number(source.fontSize === undefined ? 16 : source.fontSize, 6, 128, 'font size'),
        filled: source.filled === undefined ? false : source.filled };
      if (typeof command.color !== 'string' || !/^#[0-9a-f]{6}([0-9a-f]{2})?$/i.test(command.color) || typeof command.filled !== 'boolean') throw new TypeError('Invalid drawing style.');
      if (source.text !== undefined && (typeof source.text !== 'string' || source.text.length > 256)) throw new TypeError('Invalid drawing text.');
      if (command.kind === 'line') {
        command.x2 = number(source.x2, -LIMITS.coordinate, LIMITS.coordinate, 'x2');
        command.y2 = number(source.y2, -LIMITS.coordinate, LIMITS.coordinate, 'y2');
      } else if (command.kind === 'box') {
        command.width = number(source.width, 0, LIMITS.coordinate, 'box width');
        command.height = number(source.height, 0, LIMITS.coordinate, 'box height');
      } else if (command.kind === 'circle') command.radius = number(source.radius, 0, LIMITS.coordinate, 'radius');
      else {
        if (typeof source.text !== 'string') throw new TypeError('Invalid drawing text.');
        command.text = source.text;
      }
      return command;
    });
    return { width, height, commands, lifetimeMilliseconds };
  }
  const api = Object.freeze({ normalizeFrame, LIMITS });
  if (typeof module === 'object' && module.exports) module.exports = api;
  else root.DrawingFrame = api;
})(typeof globalThis === 'object' ? globalThis : this);
