/**
 * Ergonomic trainer scripting DSL helpers, shorthand keyword completions (`camera`, `pos`, `player`, `world`, `draw`),
 * 3D-to-2D camera projection math, and internal drawing command extraction/normalization.
 */

export interface Vec3 {
  x: number;
  y: number;
  z: number;
}

export interface CameraState {
  pos: Vec3;
  yawDeg: number;
  pitchDeg: number;
  fovDeg: number;
  freeCam: boolean;
}

export interface SimulatedEntity {
  id: string;
  name: string;
  tag: 'enemy' | 'ally' | 'loot' | 'objective';
  pos: Vec3;
  hp: number;
  maxHp: number;
}

export interface ScreenProjection {
  x: number;
  y: number;
  depth: number;
  visible: boolean;
}

export interface DrawCommand {
  kind: 'line' | 'box' | 'cornerBox' | 'circle' | 'text' | 'healthBar' | 'crosshair' | 'polygon';
  x: number;
  y: number;
  x2?: number;
  y2?: number;
  width?: number;
  height?: number;
  radius?: number;
  color: string;
  thickness?: number;
  fontSize?: number;
  filled?: boolean;
  text?: string;
  background?: string;
  outline?: boolean;
  align?: 'left' | 'center' | 'right';
  current?: number;
  max?: number;
  points?: Array<{ x: number; y: number }>;
  cornerLength?: number;
  gap?: number;
}

export interface DrawingFramePayload {
  width: number;
  height: number;
  lifetimeMilliseconds: number;
  renderer: string;
  mode: string;
  commands: DrawCommand[];
  camera: CameraState;
  playerPos: Vec3;
}

export interface KeywordCompletionSpec {
  text: string;
  displayText: string;
  insertionText: string;
  description: string;
  category: 'pos' | 'camera' | 'draw' | 'player' | 'world' | 'input';
}

export const SHORTHAND_COMPLETIONS: KeywordCompletionSpec[] = [
  // pos keyword
  {
    text: 'pos',
    displayText: 'pos (Vec3 player position)',
    insertionText: 'pos',
    description: 'Shorthand for the local player 3D/2D position (pos.x, pos.y, pos.z, pos.set, pos.add, pos.toScreen).',
    category: 'pos'
  },
  {
    text: 'pos.x',
    displayText: 'pos.x (float)',
    insertionText: 'pos.x',
    description: 'Local player X world coordinate.',
    category: 'pos'
  },
  {
    text: 'pos.y',
    displayText: 'pos.y (float)',
    insertionText: 'pos.y',
    description: 'Local player Y (elevation) world coordinate.',
    category: 'pos'
  },
  {
    text: 'pos.z',
    displayText: 'pos.z (float)',
    insertionText: 'pos.z',
    description: 'Local player Z world coordinate.',
    category: 'pos'
  },
  {
    text: 'pos.set',
    displayText: 'pos.set(float x, float y, float z)',
    insertionText: 'pos.set(120f, 64f, -40f);',
    description: 'Teleport local player directly to world coordinates (x, y, z).',
    category: 'pos'
  },
  {
    text: 'pos.add',
    displayText: 'pos.add(float dx, float dy, float dz)',
    insertionText: 'pos.add(0f, 10f, 0f);',
    description: 'Offset the local player position smoothly by (dx, dy, dz).',
    category: 'pos'
  },
  {
    text: 'pos.forward',
    displayText: 'pos.forward(float distance)',
    insertionText: 'pos.forward(15f);',
    description: 'Blink or nudge the player forward along the current camera look direction.',
    category: 'pos'
  },
  {
    text: 'pos.toScreen',
    displayText: 'pos.toScreen()',
    insertionText: 'var screen = pos.toScreen();',
    description: 'Project the player world position onto 2D viewport screen coordinates.',
    category: 'pos'
  },
  // camera keyword
  {
    text: 'camera',
    displayText: 'camera (Active game camera)',
    insertionText: 'camera',
    description: 'Shorthand for active game camera (camera.pos, camera.fov, camera.yaw, camera.pitch, camera.worldToScreen, camera.freeCam).',
    category: 'camera'
  },
  {
    text: 'camera.fov',
    displayText: 'camera.fov (float degrees)',
    insertionText: 'camera.fov = 95f;',
    description: 'Read or override the camera vertical field of view in degrees.',
    category: 'camera'
  },
  {
    text: 'camera.pos',
    displayText: 'camera.pos (Vec3)',
    insertionText: 'camera.pos',
    description: 'Current world position of the active camera.',
    category: 'camera'
  },
  {
    text: 'camera.yaw',
    displayText: 'camera.yaw (float degrees)',
    insertionText: 'camera.yaw',
    description: 'Active camera horizontal yaw angle in degrees.',
    category: 'camera'
  },
  {
    text: 'camera.pitch',
    displayText: 'camera.pitch (float degrees)',
    insertionText: 'camera.pitch',
    description: 'Active camera vertical pitch angle in degrees.',
    category: 'camera'
  },
  {
    text: 'camera.freeCam',
    displayText: 'camera.freeCam(bool enabled)',
    insertionText: 'camera.freeCam(true);',
    description: 'Detach or re-attach the game camera for free movement.',
    category: 'camera'
  },
  {
    text: 'camera.lookAt',
    displayText: 'camera.lookAt(Vec3 target)',
    insertionText: 'camera.lookAt(pos);',
    description: 'Aim the active camera toward a target world position.',
    category: 'camera'
  },
  {
    text: 'camera.worldToScreen',
    displayText: 'camera.worldToScreen(Vec3 worldPos)',
    insertionText: 'var pt = camera.worldToScreen(target.pos);',
    description: 'Project any 3D world position to 2D internal overlay screen coordinates.',
    category: 'camera'
  },
  // draw keyword (improved internal drawing)
  {
    text: 'draw',
    displayText: 'draw (Internal GPU/Overlay Drawing API)',
    insertionText: 'draw',
    description: 'Fast internal drawing API with ESP corner boxes, health bars, tracers, crosshairs, badges, and 3D-to-2D projection.',
    category: 'draw'
  },
  {
    text: 'draw.box',
    displayText: 'draw.box(x, y, width, height, color, thickness = 1.5f, filled = false)',
    insertionText: 'draw.box(120, 90, 80, 120, "#38BDF8", 2f);',
    description: 'Draw a rectangle in screen coordinates.',
    category: 'draw'
  },
  {
    text: 'draw.cornerBox',
    displayText: 'draw.cornerBox(x, y, width, height, color, thickness = 2f)',
    insertionText: 'draw.cornerBox(240, 110, 74, 116, "#22C55E", 2f);',
    description: 'Draw tactical ESP corner brackets around a target bounding box.',
    category: 'draw'
  },
  {
    text: 'draw.healthBar',
    displayText: 'draw.healthBar(x, y, width, height, current, max)',
    insertionText: 'draw.healthBar(240, 100, 74, 6, 85, 100);',
    description: 'Draw an auto-colored proportional health/resource bar (green -> amber -> red).',
    category: 'draw'
  },
  {
    text: 'draw.line',
    displayText: 'draw.line(x1, y1, x2, y2, color, thickness = 1.5f)',
    insertionText: 'draw.line(320, 360, 277, 226, "#38BDF8", 1.5f);',
    description: 'Draw a crisp anti-aliased line between two screen points.',
    category: 'draw'
  },
  {
    text: 'draw.tracer',
    displayText: 'draw.tracer(targetPos, color = "#38BDF8")',
    insertionText: 'draw.tracer(target.pos, "#38BDF8");',
    description: 'Draw a screen-bottom snapline tracer to a projected 3D world position.',
    category: 'draw'
  },
  {
    text: 'draw.circle',
    displayText: 'draw.circle(x, y, radius, color, thickness = 1.5f, filled = false)',
    insertionText: 'draw.circle(320, 180, 42, "#F59E0B", 1.5f);',
    description: 'Draw an FOV ring or radial marker in screen coordinates.',
    category: 'draw'
  },
  {
    text: 'draw.crosshair',
    displayText: 'draw.crosshair(size = 10, color = "#22C55E", gap = 4)',
    insertionText: 'draw.crosshair(10, "#22C55E", 4);',
    description: 'Draw a crisp center-screen tactical crosshair with dark outline contrast.',
    category: 'draw'
  },
  {
    text: 'draw.text',
    displayText: 'draw.text(x, y, label, color = "#F8FAFC", fontSize = 13, background = "#0B0F17CC")',
    insertionText: 'draw.text(16, 16, $"POS {pos.x:F1}, {pos.y:F1}, {pos.z:F1}", "#F8FAFC", 13);',
    description: 'Draw crisp HUD text with optional contrast pill backdrop and shadow.',
    category: 'draw'
  },
  {
    text: 'draw.esp',
    displayText: 'draw.esp(entity, color = "#EF4444", showHealth = true, showTracer = true)',
    insertionText: 'draw.esp(target, "#EF4444", showHealth: true, showTracer: true);',
    description: 'One-line projected 3D ESP box, distance label, health bar, and optional tracer.',
    category: 'draw'
  },
  {
    text: 'draw.clear',
    displayText: 'draw.clear()',
    insertionText: 'draw.clear();',
    description: 'Clear active internal drawing commands for this script.',
    category: 'draw'
  },
  // player & world shorthand keywords
  {
    text: 'player',
    displayText: 'player (Local player shortcut)',
    insertionText: 'player',
    description: 'Concise alias for local player stats (player.hp, player.maxHp, player.mana, player.speed, player.heal()).',
    category: 'player'
  },
  {
    text: 'world',
    displayText: 'world (Nearby entities & environment)',
    insertionText: 'world',
    description: 'Access world.entities, world.nearest("enemy"), world.time, and world.gravity.',
    category: 'world'
  },
  // concise input shorthand
  {
    text: 'slider',
    displayText: 'slider(key, defaultValue, min, max, step = 1, label = null)',
    insertionText: 'var amount = slider("amount", 100, 10, 500, 10, "Amount");',
    description: 'Concise shorthand for Inputs.Slider<int>(...).',
    category: 'input'
  },
  {
    text: 'toggle',
    displayText: 'toggle(key, defaultValue = true, label = null)',
    insertionText: 'var showEsp = toggle("esp", true, "Show ESP");',
    description: 'Concise shorthand for Inputs.Toggle(...).',
    category: 'input'
  },
  {
    text: 'number',
    displayText: 'number(key, defaultValue, label = null)',
    insertionText: 'var speed = number("speed", 2, "Speed multiplier");',
    description: 'Concise shorthand for Inputs.Number<int>(...).',
    category: 'input'
  },
  {
    text: 'choice',
    displayText: 'choice(key, defaultValue, choices, label = null)',
    insertionText: 'var mode = choice("mode", "Standard", new[] { "Standard", "Tactical", "Minimal" }, "HUD preset");',
    description: 'Concise shorthand for Inputs.Choice(...).',
    category: 'input'
  }
];

export function createDefaultCameraState(): CameraState {
  return {
    pos: { x: 0, y: 1.8, z: -10 },
    yawDeg: 0,
    pitchDeg: -4,
    fovDeg: 75,
    freeCam: false
  };
}

export function createDefaultPlayerPos(): Vec3 {
  return { x: 124.5, y: 64.0, z: -38.2 };
}

export function createSampleWorldEntities(playerPos: Vec3): SimulatedEntity[] {
  return [
    {
      id: 'ent-1',
      name: 'Sentinel Alpha',
      tag: 'enemy',
      pos: { x: playerPos.x - 8.2, y: playerPos.y + 0.6, z: playerPos.z + 15.5 },
      hp: 82,
      maxHp: 100
    },
    {
      id: 'ent-2',
      name: 'Heavy Striker',
      tag: 'enemy',
      pos: { x: playerPos.x + 9.4, y: playerPos.y + 0.3, z: playerPos.z + 19.5 },
      hp: 34,
      maxHp: 120
    },
    {
      id: 'ent-3',
      name: 'Supply Cache',
      tag: 'loot',
      pos: { x: playerPos.x + 0.4, y: playerPos.y - 1.1, z: playerPos.z + 12.2 },
      hp: 100,
      maxHp: 100
    }
  ];
}

export function distance3D(a: Vec3, b: Vec3): number {
  const dx = a.x - b.x;
  const dy = a.y - b.y;
  const dz = a.z - b.z;
  return Math.sqrt(dx * dx + dy * dy + dz * dz);
}

/**
 * Pure 3D world-to-screen perspective projection used by `camera.worldToScreen(pos)`
 * and `draw.esp(...)` / `draw.tracer(...)`.
 */
export function projectWorldToScreen(
  worldPos: Vec3,
  camera: CameraState,
  viewportWidth = 640,
  viewportHeight = 360
): ScreenProjection {
  const dx = worldPos.x - camera.pos.x;
  const dy = worldPos.y - camera.pos.y;
  const dz = worldPos.z - camera.pos.z;

  const yaw = (camera.yawDeg * Math.PI) / 180;
  const pitch = (camera.pitchDeg * Math.PI) / 180;
  const cosY = Math.cos(-yaw);
  const sinY = Math.sin(-yaw);
  const cosP = Math.cos(-pitch);
  const sinP = Math.sin(-pitch);

  // Rotate around Y (yaw)
  const rx = dx * cosY - dz * sinY;
  const rz1 = dx * sinY + dz * cosY;

  // Rotate around X (pitch)
  const ry = dy * cosP - rz1 * sinP;
  const rz = dy * sinP + rz1 * cosP;

  if (rz <= 0.1) {
    return { x: -999, y: -999, depth: rz, visible: false };
  }

  const fovRad = (Math.max(30, Math.min(130, camera.fovDeg || 75)) * Math.PI) / 180;
  const focal = (viewportHeight * 0.5) / Math.tan(fovRad * 0.5);
  const sx = viewportWidth * 0.5 + (rx / rz) * focal;
  const sy = viewportHeight * 0.5 - (ry / rz) * focal;

  return {
    x: Number(sx.toFixed(1)),
    y: Number(sy.toFixed(1)),
    depth: Number(rz.toFixed(2)),
    visible: sx >= -120 && sx <= viewportWidth + 120 && sy >= -120 && sy <= viewportHeight + 120
  };
}

/**
 * Expands concise shorthand scripting style (`slider(...)`, `toggle(...)`, `number(...)`, `choice(...)`, `text(...)`)
 * into canonical `Inputs.*` calls so our input parser, compiler, and C# runtime share one unified pipeline.
 */
export function expandShorthandScript(code: string): string {
  if (!code) return '';
  const shorthandMap: Record<string, string> = {
    slider: 'Inputs.Slider<int>',
    number: 'Inputs.Number<int>',
    toggle: 'Inputs.Toggle',
    choice: 'Inputs.Choice',
    textInput: 'Inputs.Text'
  };

  let out = '';
  let i = 0;
  while (i < code.length) {
    const ch = code[i];
    const next = code[i + 1];

    // Line comment
    if (ch === '/' && next === '/') {
      const start = i;
      while (i < code.length && code[i] !== '\n') i++;
      out += code.slice(start, i);
      continue;
    }

    // Block comment
    if (ch === '/' && next === '*') {
      const start = i;
      i += 2;
      while (i < code.length && !(code[i] === '*' && code[i + 1] === '/')) i++;
      if (i < code.length) i += 2;
      out += code.slice(start, i);
      continue;
    }

    // String literal (regular, interpolated $, verbatim @, $@, @$)
    const isVerbatim = (ch === '@' && next === '"') || (ch === '$' && next === '@' && code[i + 2] === '"') || (ch === '@' && next === '$' && code[i + 2] === '"');
    const isInterpolated = ch === '$' && next === '"';
    if (ch === '"' || isVerbatim || isInterpolated) {
      const start = i;
      if (isVerbatim) {
        i += (code[i + 1] === '"' ? 2 : 3);
        while (i < code.length) {
          if (code[i] === '"' && code[i + 1] === '"') {
            i += 2;
            continue;
          }
          if (code[i] === '"') {
            i++;
            break;
          }
          i++;
        }
      } else {
        i += isInterpolated ? 2 : 1;
        while (i < code.length) {
          if (code[i] === '\\' && i + 1 < code.length) {
            i += 2;
            continue;
          }
          if (code[i] === '"') {
            i++;
            break;
          }
          i++;
        }
      }
      out += code.slice(start, i);
      continue;
    }

    // Identifier candidate
    if (/[A-Za-z_]/.test(ch)) {
      const start = i;
      while (i < code.length && /[A-Za-z0-9_]/.test(code[i])) i++;
      const ident = code.slice(start, i);
      const prevChar = start > 0 ? code[start - 1] : '';
      let lookahead = i;
      while (lookahead < code.length && /\s/.test(code[lookahead])) lookahead++;
      if (prevChar !== '.' && Object.hasOwn(shorthandMap, ident) && code[lookahead] === '(') {
        out += shorthandMap[ident];
      } else {
        out += ident;
      }
      continue;
    }

    out += ch;
    i++;
  }

  return out;
}

/**
 * Formats and cleans up a C# / shorthand trainer script for easy reading.
 */
export function formatTrainerScript(code: string): string {
  const lines = String(code || '').replace(/\r\n/g, '\n').split('\n');
  let indent = 0;
  const formatted: string[] = [];

  for (const rawLine of lines) {
    const trimmed = rawLine.trim();
    if (!trimmed) {
      if (formatted.length > 0 && formatted[formatted.length - 1] !== '') {
        formatted.push('');
      }
      continue;
    }
    if (trimmed.startsWith('}') || trimmed.startsWith('else')) {
      if (trimmed.startsWith('}')) indent = Math.max(0, indent - 1);
    }
    formatted.push(`${'    '.repeat(indent)}${trimmed}`);
    const opens = (trimmed.match(/\{/g) || []).length;
    const closes = (trimmed.match(/\}/g) || []).length;
    if (trimmed.startsWith('}')) {
      indent = Math.max(0, indent + Math.max(0, opens - Math.max(0, closes - 1)));
    } else {
      indent = Math.max(0, indent + opens - closes);
    }
  }

  return formatted.join('\n').trimEnd() + '\n';
}

function parseNumberArg(raw: string | undefined, fallback: number, vars: Record<string, string>): number {
  if (!raw) return fallback;
  const trimmed = raw.trim().replace(/[fFdDmM]+$/, '');
  if (Object.hasOwn(vars, trimmed)) {
    const parsedVar = Number(vars[trimmed]);
    if (Number.isFinite(parsedVar)) return parsedVar;
  }
  const direct = Number(trimmed);
  return Number.isFinite(direct) ? direct : fallback;
}

function parseColorArg(raw: string | undefined, fallback: string): string {
  if (!raw) return fallback;
  const unquoted = raw.trim().replace(/^["']|["']$/g, '');
  if (/^#[0-9a-f]{6}([0-9a-f]{2})?$/i.test(unquoted)) return unquoted;
  const named: Record<string, string> = {
    red: '#EF4444',
    green: '#22C55E',
    blue: '#38BDF8',
    cyan: '#06B6D4',
    amber: '#F59E0B',
    yellow: '#EAB308',
    white: '#F8FAFC',
    purple: '#A855F7'
  };
  return named[unquoted.toLowerCase()] || fallback;
}

function parseStringArg(raw: string | undefined, fallback: string, vars: Record<string, string>): string {
  if (!raw) return fallback;
  const trimmed = raw.trim();
  const unquoted = trimmed.replace(/^(?:\$@|@\$|\$|@)?"([\s\S]*)"$/, '$1');
  return unquoted.replace(/\{([A-Za-z0-9_.]+)(?::[^}]+)?\}/g, (_m, key) => vars[key] ?? key);
}

function splitSimpleArgs(argsText: string): string[] {
  const result: string[] = [];
  let cur = '';
  let depth = 0;
  let inStr = false;
  for (let i = 0; i < argsText.length; i++) {
    const ch = argsText[i];
    if (inStr) {
      cur += ch;
      if (ch === '\\' && i + 1 < argsText.length) {
        cur += argsText[++i];
      } else if (ch === '"') {
        inStr = false;
      }
      continue;
    }
    if (ch === '"') {
      inStr = true;
      cur += ch;
      continue;
    }
    if (ch === '(' || ch === '{' || ch === '[') depth++;
    else if (ch === ')' || ch === '}' || ch === ']') depth = Math.max(0, depth - 1);
    if (ch === ',' && depth === 0) {
      result.push(cur.trim());
      cur = '';
    } else {
      cur += ch;
    }
  }
  if (cur.trim()) result.push(cur.trim());
  return result;
}

/**
 * Evaluates `pos.*`, `camera.*`, and `draw.*` calls from a script so both live and offline runs
 * mutate spatial state and emit a full internal drawing frame for the Trainer Maker canvas preview.
 */
export function evaluateSpatialAndDrawingCalls(options: {
  code: string;
  vars: Record<string, string>;
  playerPos: Vec3;
  camera: CameraState;
  renderer?: string;
  mode?: string;
}): {
  commands: DrawCommand[];
  logs: string[];
  mutatedSpatial: boolean;
  frame: DrawingFramePayload | null;
} {
  const { code, vars, playerPos, camera, renderer = 'auto', mode = 'auto' } = options;
  const commands: DrawCommand[] = [];
  const logs: string[] = [];
  let mutatedSpatial = false;

  // Keep camera synced relative to player unless freeCam is active
  const syncCameraToPlayer = () => {
    if (!camera.freeCam) {
      camera.pos = { x: playerPos.x, y: playerPos.y + 1.8, z: playerPos.z - 8.5 };
    }
  };
  syncCameraToPlayer();

  // 1. Evaluate `pos.set(x, y, z)`, `pos.add(dx, dy, dz)`, `pos.forward(dist)`
  for (const m of code.matchAll(/\bpos\s*\.\s*(set|add|forward)\s*\(([^)]*)\)/g)) {
    const fn = m[1];
    const args = splitSimpleArgs(m[2]);
    if (fn === 'set') {
      playerPos.x = parseNumberArg(args[0], playerPos.x, vars);
      playerPos.y = parseNumberArg(args[1], playerPos.y, vars);
      playerPos.z = parseNumberArg(args[2], playerPos.z, vars);
      mutatedSpatial = true;
      syncCameraToPlayer();
      logs.push(`Teleported pos -> (${playerPos.x.toFixed(1)}, ${playerPos.y.toFixed(1)}, ${playerPos.z.toFixed(1)})`);
    } else if (fn === 'add') {
      const dx = parseNumberArg(args[0], 0, vars);
      const dy = parseNumberArg(args[1], 0, vars);
      const dz = parseNumberArg(args[2], 0, vars);
      playerPos.x = Number((playerPos.x + dx).toFixed(2));
      playerPos.y = Number((playerPos.y + dy).toFixed(2));
      playerPos.z = Number((playerPos.z + dz).toFixed(2));
      mutatedSpatial = true;
      syncCameraToPlayer();
      logs.push(`Moved pos by (${dx}, ${dy}, ${dz}) -> (${playerPos.x.toFixed(1)}, ${playerPos.y.toFixed(1)}, ${playerPos.z.toFixed(1)})`);
    } else if (fn === 'forward') {
      const dist = parseNumberArg(args[0], 10, vars);
      const yawRad = (camera.yawDeg * Math.PI) / 180;
      playerPos.x = Number((playerPos.x + Math.sin(yawRad) * dist).toFixed(2));
      playerPos.z = Number((playerPos.z + Math.cos(yawRad) * dist).toFixed(2));
      mutatedSpatial = true;
      syncCameraToPlayer();
      logs.push(`Stepped forward ${dist}m -> (${playerPos.x.toFixed(1)}, ${playerPos.y.toFixed(1)}, ${playerPos.z.toFixed(1)})`);
    }
  }

  // 2. Evaluate `camera.fov = ...`, `camera.yaw = ...`, `camera.pitch = ...`, `camera.freeCam(bool)`
  for (const m of code.matchAll(/\bcamera\s*\.\s*(fov|yaw|pitch)\s*=\s*([^;\n]+)/g)) {
    const prop = m[1];
    const value = parseNumberArg(m[2], prop === 'fov' ? 75 : 0, vars);
    if (prop === 'fov') camera.fovDeg = Math.max(30, Math.min(130, value));
    if (prop === 'yaw') camera.yawDeg = value;
    if (prop === 'pitch') camera.pitchDeg = Math.max(-89, Math.min(89, value));
    mutatedSpatial = true;
    logs.push(`Set camera.${prop} = ${value}`);
  }
  for (const m of code.matchAll(/\bcamera\s*\.\s*freeCam\s*\(([^)]*)\)/g)) {
    const arg = m[1].trim().toLowerCase();
    const resolved = vars[arg] ?? arg;
    camera.freeCam = resolved === 'true' || resolved === '1';
    mutatedSpatial = true;
    logs.push(`FreeCam ${camera.freeCam ? 'enabled' : 'disabled'}.`);
  }

  const enrichedVars: Record<string, string> = {
    ...vars,
    'pos.x': playerPos.x.toFixed(1),
    'pos.y': playerPos.y.toFixed(1),
    'pos.z': playerPos.z.toFixed(1),
    'camera.fov': camera.fovDeg.toFixed(0),
    'camera.yaw': camera.yawDeg.toFixed(1),
    'camera.pitch': camera.pitchDeg.toFixed(1),
    'camera.pos.x': camera.pos.x.toFixed(1),
    'camera.pos.y': camera.pos.y.toFixed(1),
    'camera.pos.z': camera.pos.z.toFixed(1)
  };

  // 3. Evaluate `draw.*` commands
  const width = 640;
  const height = 360;
  const entities = createSampleWorldEntities(playerPos);

  const drawStartRegex = /\b(?:draw|Draw)\s*\.\s*(box|cornerBox|line|tracer|circle|crosshair|text|healthBar|esp|clear)\s*\(/g;
  let match: RegExpExecArray | null;
  while ((match = drawStartRegex.exec(code)) !== null) {
    const fn = match[1];
    const openIdx = match.index + match[0].length - 1;
    let depth = 0;
    let inStr = false;
    let endIdx = -1;
    for (let i = openIdx; i < code.length; i++) {
      const ch = code[i];
      if (inStr) {
        if (ch === '\\' && i + 1 < code.length) { i++; continue; }
        if (ch === '"') inStr = false;
        continue;
      }
      if (ch === '"') { inStr = true; continue; }
      if (ch === '(') depth++;
      else if (ch === ')') {
        depth--;
        if (depth === 0) { endIdx = i; break; }
      }
    }
    if (endIdx < 0) continue;
    drawStartRegex.lastIndex = endIdx + 1;
    const rawArgsText = code.slice(openIdx + 1, endIdx);
    const args = splitSimpleArgs(rawArgsText);

    if (fn === 'clear') {
      commands.length = 0;
      continue;
    }

    if (fn === 'crosshair') {
      const size = parseNumberArg(args[0], 10, enrichedVars);
      const color = parseColorArg(args[1], '#22C55E');
      const gap = parseNumberArg(args[2], 4, enrichedVars);
      commands.push({
        kind: 'crosshair',
        x: width / 2,
        y: height / 2,
        radius: size,
        gap,
        color,
        thickness: 2,
        outline: true
      });
    } else if (fn === 'box' || fn === 'cornerBox') {
      const x = parseNumberArg(args[0], 240, enrichedVars);
      const y = parseNumberArg(args[1], 100, enrichedVars);
      const w = parseNumberArg(args[2], 74, enrichedVars);
      const h = parseNumberArg(args[3], 116, enrichedVars);
      const color = parseColorArg(args[4], '#38BDF8');
      const thickness = parseNumberArg(args[5], 2, enrichedVars);
      const filled = (args[6] || '').trim().toLowerCase() === 'true';
      commands.push({
        kind: fn === 'cornerBox' ? 'cornerBox' : 'box',
        x,
        y,
        width: w,
        height: h,
        color,
        thickness,
        filled,
        cornerLength: Math.max(8, Math.round(Math.min(w, h) * 0.24))
      });
    } else if (fn === 'line') {
      commands.push({
        kind: 'line',
        x: parseNumberArg(args[0], width / 2, enrichedVars),
        y: parseNumberArg(args[1], height, enrichedVars),
        x2: parseNumberArg(args[2], width / 2, enrichedVars),
        y2: parseNumberArg(args[3], height / 2, enrichedVars),
        color: parseColorArg(args[4], '#38BDF8'),
        thickness: parseNumberArg(args[5], 1.5, enrichedVars)
      });
    } else if (fn === 'circle') {
      commands.push({
        kind: 'circle',
        x: parseNumberArg(args[0], width / 2, enrichedVars),
        y: parseNumberArg(args[1], height / 2, enrichedVars),
        radius: parseNumberArg(args[2], 42, enrichedVars),
        color: parseColorArg(args[3], '#F59E0B'),
        thickness: parseNumberArg(args[4], 1.5, enrichedVars),
        filled: (args[5] || '').trim().toLowerCase() === 'true'
      });
    } else if (fn === 'healthBar') {
      commands.push({
        kind: 'healthBar',
        x: parseNumberArg(args[0], 240, enrichedVars),
        y: parseNumberArg(args[1], 92, enrichedVars),
        width: parseNumberArg(args[2], 74, enrichedVars),
        height: parseNumberArg(args[3], 6, enrichedVars),
        current: parseNumberArg(args[4], 80, enrichedVars),
        max: parseNumberArg(args[5], 100, enrichedVars),
        color: '#22C55E',
        thickness: 1
      });
    } else if (fn === 'text') {
      const x = parseNumberArg(args[0], 16, enrichedVars);
      const y = parseNumberArg(args[1], 16, enrichedVars);
      const text = parseStringArg(args[2], 'HUD', enrichedVars);
      const color = parseColorArg(args[3], '#F8FAFC');
      const fontSize = parseNumberArg(args[4], 13, enrichedVars);
      const background = args[5] ? parseColorArg(args[5], '#0B0F17CC') : '#0B0F17CC';
      commands.push({
        kind: 'text',
        x,
        y,
        text,
        color,
        fontSize,
        background,
        outline: true
      });
    } else if (fn === 'tracer') {
      const color = parseColorArg(args[1], '#38BDF8');
      for (const ent of entities.filter(e => e.tag === 'enemy')) {
        const pt = projectWorldToScreen(ent.pos, camera, width, height);
        if (pt.visible) {
          commands.push({
            kind: 'line',
            x: width / 2,
            y: height - 6,
            x2: pt.x,
            y2: pt.y + 34,
            color,
            thickness: 1.5
          });
        }
      }
    } else if (fn === 'esp') {
      const baseColor = parseColorArg(args[1], '#EF4444');
      const showHealth = !rawArgsText.includes('showHealth: false');
      const showTracer = !rawArgsText.includes('showTracer: false');
      for (const ent of entities) {
        const pt = projectWorldToScreen(ent.pos, camera, width, height);
        if (!pt.visible) continue;
        const dist = distance3D(playerPos, ent.pos);
        const boxH = Math.max(44, Math.min(132, Math.round(1450 / Math.max(4, pt.depth))));
        const boxW = Math.round(boxH * 0.58);
        const left = Math.round(pt.x - boxW / 2);
        const top = Math.round(pt.y - boxH / 2);
        const color = ent.tag === 'loot' ? '#F59E0B' : baseColor;

        commands.push({
          kind: 'cornerBox',
          x: left,
          y: top,
          width: boxW,
          height: boxH,
          color,
          thickness: 2,
          cornerLength: Math.max(8, Math.round(boxW * 0.28))
        });

        if (showHealth && ent.tag !== 'loot') {
          commands.push({
            kind: 'healthBar',
            x: left,
            y: top - 10,
            width: boxW,
            height: 5,
            current: ent.hp,
            max: ent.maxHp,
            color: '#22C55E',
            thickness: 1
          });
        }

        commands.push({
          kind: 'text',
          x: left,
          y: top + boxH + 4,
          text: `${ent.name} · ${dist.toFixed(0)}m`,
          color: '#F8FAFC',
          fontSize: 11,
          background: '#0B0F17CC',
          outline: true
        });

        if (showTracer && ent.tag === 'enemy') {
          commands.push({
            kind: 'line',
            x: width / 2,
            y: height - 4,
            x2: Math.round(pt.x),
            y2: top + boxH,
            color: `${color}B8`,
            thickness: 1.25
          });
        }
      }
    }
  }

  // If the script references camera/pos without explicit draw calls, still emit a clean spatial HUD frame when drawing is invoked
  const frame: DrawingFramePayload | null =
    commands.length > 0
      ? {
          width,
          height,
          lifetimeMilliseconds: 2000,
          renderer,
          mode,
          commands,
          camera: structuredClone(camera),
          playerPos: structuredClone(playerPos)
        }
      : null;

  return { commands, logs, mutatedSpatial, frame };
}
