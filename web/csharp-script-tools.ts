import type { ScriptParameter, ScriptParameterChoice } from './catalog-loader.ts';
import {
  SHORTHAND_COMPLETIONS,
  createDefaultCameraState,
  createDefaultPlayerPos,
  evaluateSpatialAndDrawingCalls,
  expandShorthandScript,
  type CameraState,
  type DrawingFramePayload,
  type Vec3
} from './script-dsl.ts';

export interface CompileDiagnostic {
  severity: 'Error' | 'Warning';
  line: number;
  column: number;
  message: string;
}

export interface CompileResult {
  success: boolean;
  diagnostics: CompileDiagnostic[];
}

export interface InputPreviewResult {
  parameters: ScriptParameter[];
  scriptDefinesInputs: boolean;
}

export interface SimulatedObservation {
  key: string;
  label: string;
  value: string;
  subject: string;
}

export interface SimulatedExecutionResult {
  logs: string[];
  observations: SimulatedObservation[];
  drawingFrame?: DrawingFramePayload | null;
}

export interface GameRuntimeSimulationState {
  life: number;
  lifeMax: number;
  baseLife: number;
  mana: number;
  manaMax: number;
  baseMana: number;
  reachX: number;
  reachY: number;
  worldTime: string;
  cash: number;
  lives: number;
  shield: number;
  round: number;
  vitality: number;
  oxygen: number;
  marks: number;
  gold: number;
  lunarCoins: number;
  altitudeMeters: number;
  propellantPercent: number;
  p1Health: number;
  p2Health: number;
  hitmanStoriesUnlocked: Record<number, string>;
  hitmanChallengesCompleted: Record<number, boolean>;
  hitmanItemsCarried: Record<number, number>;
  hunterHealth: number;
  playerPos: Vec3;
  camera: CameraState;
  activeToggles: Record<string, boolean>;
}

export function createInitialGameSimulationState(): GameRuntimeSimulationState {
  return {
    life: 400,
    lifeMax: 420,
    baseLife: 400,
    mana: 200,
    manaMax: 220,
    baseMana: 200,
    reachX: 5,
    reachY: 4,
    worldTime: '07:30 AM (Day)',
    cash: 2500,
    lives: 150,
    shield: 50,
    round: 40,
    vitality: 100,
    oxygen: 100,
    marks: 5000,
    gold: 1250,
    lunarCoins: 32,
    altitudeMeters: 78450,
    propellantPercent: 100,
    p1Health: 1500,
    p2Health: 1500,
    hitmanStoriesUnlocked: {
      1: 'Unlocked',
      2: 'Locked',
      3: 'Unlocked',
      4: 'Completed'
    },
    hitmanChallengesCompleted: {
      1: false,
      2: true,
      3: false
    },
    hitmanItemsCarried: {
      1: 1,
      2: 0,
      3: 0,
      4: 2
    },
    hunterHealth: 100,
    playerPos: createDefaultPlayerPos(),
    camera: createDefaultCameraState(),
    activeToggles: {}
  };
}

function stripCommentsPreserveLines(code: string): string {
  let out = '';
  let i = 0;
  let inString = false;
  let verbatim = false;
  let inChar = false;

  while (i < code.length) {
    const ch = code[i];
    const next = code[i + 1];

    if (inString) {
      out += ch;
      if (verbatim) {
        if (ch === '"' && next === '"') {
          out += next;
          i += 2;
          continue;
        }
        if (ch === '"') {
          inString = false;
          verbatim = false;
        }
      } else {
        if (ch === '\\' && next !== undefined) {
          out += next;
          i += 2;
          continue;
        }
        if (ch === '"') {
          inString = false;
        }
      }
      i++;
      continue;
    }

    if (inChar) {
      out += ch;
      if (ch === '\\' && next !== undefined) {
        out += next;
        i += 2;
        continue;
      }
      if (ch === "'") inChar = false;
      i++;
      continue;
    }

    if (ch === '/' && next === '/') {
      while (i < code.length && code[i] !== '\n') {
        out += ' ';
        i++;
      }
      continue;
    }

    if (ch === '/' && next === '*') {
      out += '  ';
      i += 2;
      while (i < code.length && !(code[i] === '*' && code[i + 1] === '/')) {
        out += code[i] === '\n' ? '\n' : ' ';
        i++;
      }
      if (i < code.length) {
        out += '  ';
        i += 2;
      }
      continue;
    }

    if ((ch === '@' && next === '"') || (ch === '$' && next === '@' && code[i + 2] === '"') || (ch === '@' && next === '$' && code[i + 2] === '"')) {
      const len = code[i + 2] === '"' && (next === '@' || next === '$') ? 3 : 2;
      out += code.slice(i, i + len);
      i += len;
      inString = true;
      verbatim = true;
      continue;
    }

    if (ch === '"') {
      out += ch;
      inString = true;
      verbatim = false;
      i++;
      continue;
    }

    if (ch === "'") {
      out += ch;
      inChar = true;
      i++;
      continue;
    }

    out += ch;
    i++;
  }

  return out;
}

function splitTopLevelArgs(argList: string): string[] {
  const args: string[] = [];
  let current = '';
  let depthParen = 0;
  let depthBrace = 0;
  let depthBracket = 0;
  let inString = false;

  for (let i = 0; i < argList.length; i++) {
    const ch = argList[i];
    if (inString) {
      current += ch;
      if (ch === '\\' && i + 1 < argList.length) {
        current += argList[++i];
        continue;
      }
      if (ch === '"') inString = false;
      continue;
    }
    if (ch === '"') {
      inString = true;
      current += ch;
      continue;
    }
    if (ch === '(') depthParen++;
    else if (ch === ')') depthParen = Math.max(0, depthParen - 1);
    else if (ch === '{') depthBrace++;
    else if (ch === '}') depthBrace = Math.max(0, depthBrace - 1);
    else if (ch === '[') depthBracket++;
    else if (ch === ']') depthBracket = Math.max(0, depthBracket - 1);

    if (ch === ',' && depthParen === 0 && depthBrace === 0 && depthBracket === 0) {
      args.push(current.trim());
      current = '';
    } else {
      current += ch;
    }
  }
  if (current.trim()) args.push(current.trim());
  return args;
}

function unquoteCSharpString(expr: string | undefined): string {
  if (!expr) return '';
  const trimmed = expr.trim();
  const m = trimmed.match(/^(?:@|\$@|@\$|\$)?\"([\s\S]*)\"$/);
  if (!m) return trimmed;
  return m[1].replace(/\\"/g, '"').replace(/\\\\/g, '\\').replace(/\\n/g, '\n');
}

function mapCSharpTypeToValueKind(typeArg: string | undefined, method: string): string {
  const t = (typeArg || '').trim().toLowerCase();
  if (method === 'Text') return 'String';
  if (method === 'Toggle') return 'Boolean';
  if (!t) {
    return method === 'Choice' ? 'String' : 'Int32';
  }
  if (t === 'float' || t === 'single') return 'Float32';
  if (t === 'double') return 'Float64';
  if (t === 'long' || t === 'int64') return 'Int64';
  if (t === 'ulong' || t === 'uint64') return 'UInt64';
  if (t === 'uint' || t === 'uint32') return 'UInt32';
  if (t === 'short' || t === 'int16') return 'Int16';
  if (t === 'ushort' || t === 'uint16') return 'UInt16';
  if (t === 'byte') return 'UInt8';
  if (t === 'sbyte') return 'Int8';
  if (t === 'string') return 'String';
  if (t === 'bool' || t === 'boolean') return 'Boolean';
  return 'Int32';
}

function parseCSharpChoices(expr: string | undefined): ScriptParameterChoice[] {
  if (!expr) return [];
  const braceStart = expr.indexOf('{');
  const braceEnd = expr.lastIndexOf('}');
  if (braceStart < 0 || braceEnd <= braceStart) return [];
  const items = splitTopLevelArgs(expr.slice(braceStart + 1, braceEnd));
  const choices: ScriptParameterChoice[] = [];
  for (const item of items) {
    if (!item) continue;
    if (item.startsWith('(') && item.endsWith(')')) {
      const tupleParts = splitTopLevelArgs(item.slice(1, -1));
      if (tupleParts.length >= 2) {
        choices.push({
          value: unquoteCSharpString(tupleParts[0]),
          label: unquoteCSharpString(tupleParts[1])
        });
        continue;
      }
    }
    const val = unquoteCSharpString(item);
    choices.push({ value: val, label: val });
  }
  return choices;
}

function extractBalancedCallArgs(source: string, openParenIndex: number): { argsText: string; endIndex: number } | null {
  let depth = 0;
  let inString = false;
  for (let i = openParenIndex; i < source.length; i++) {
    const ch = source[i];
    if (inString) {
      if (ch === '\\' && i + 1 < source.length) {
        i++;
        continue;
      }
      if (ch === '"') inString = false;
      continue;
    }
    if (ch === '"') {
      inString = true;
      continue;
    }
    if (ch === '(') depth++;
    else if (ch === ')') {
      depth--;
      if (depth === 0) {
        return {
          argsText: source.slice(openParenIndex + 1, i),
          endIndex: i
        };
      }
    }
  }
  return null;
}

export function parseCSharpInputDeclarations(
  code: string,
  disableCode = '',
  fallbackParameters: ScriptParameter[] = [],
  existingDefinesInputs = false
): InputPreviewResult {
  const combined = expandShorthandScript(`${code || ''}\n${disableCode || ''}`);
  const cleaned = stripCommentsPreserveLines(combined);
  const pattern = /\bInputs\s*\.\s*(Text|Number|Slider|Toggle|Choice)\s*(?:<\s*([^>]+)\s*>)?\s*\(/g;

  const byKey = new Map<string, ScriptParameter>();
  let foundAny = false;
  let match: RegExpExecArray | null;

  while ((match = pattern.exec(cleaned)) !== null) {
    foundAny = true;
    const method = match[1];
    const typeArg = match[2];
    const openParenIndex = match.index + match[0].length - 1;
    const extracted = extractBalancedCallArgs(cleaned, openParenIndex);
    if (!extracted) {
      throw new Error(`Unterminated Inputs.${method} declaration.`);
    }

    const rawArgs = splitTopLevelArgs(extracted.argsText);
    const positional: string[] = [];
    const named: Record<string, string> = {};

    for (const arg of rawArgs) {
      const namedMatch = arg.match(/^([A-Za-z_][A-Za-z0-9_]*)\s*:\s*([\s\S]+)$/);
      if (namedMatch) {
        named[namedMatch[1]] = namedMatch[2].trim();
      } else {
        positional.push(arg);
      }
    }

    const key = unquoteCSharpString(named.key || named.name || positional[0]);
    if (!key || !/^[A-Za-z0-9_.-]+$/.test(key)) {
      throw new Error(`Inputs.${method} requires a non-empty string key as its first argument.`);
    }

    const valueKind = mapCSharpTypeToValueKind(typeArg, method);
    let parameter: ScriptParameter;

    if (method === 'Text') {
      const defaultValue = unquoteCSharpString(named.defaultValue ?? positional[1] ?? '""');
      const label = unquoteCSharpString(named.label ?? positional[2] ?? `"${key}"`);
      parameter = {
        key,
        label: label || key,
        kind: 'Text',
        valueKind: 'String',
        defaultValue,
        choices: []
      };
    } else if (method === 'Toggle') {
      const rawDefault = (named.defaultValue ?? positional[1] ?? 'true').trim().toLowerCase();
      const label = unquoteCSharpString(named.label ?? positional[2] ?? `"${key}"`);
      parameter = {
        key,
        label: label || key,
        kind: 'Boolean',
        valueKind: 'Boolean',
        defaultValue: rawDefault === 'false' ? 'false' : 'true',
        choices: []
      };
    } else if (method === 'Choice') {
      const defaultValue = unquoteCSharpString(named.defaultValue ?? positional[1] ?? '');
      const choices = parseCSharpChoices(named.choices ?? named.options ?? positional[2]);
      if (choices.length === 0) {
        throw new Error(`Inputs.Choice("${key}", ...) must provide at least one choice.`);
      }
      const label = unquoteCSharpString(named.label ?? positional[3] ?? `"${key}"`);
      parameter = {
        key,
        label: label || key,
        kind: 'Choice',
        valueKind,
        defaultValue: defaultValue || choices[0].value,
        textChoices: valueKind === 'String',
        choices
      };
    } else if (method === 'Slider') {
      const defaultValue = unquoteCSharpString(named.defaultValue ?? positional[1] ?? '0').replace(/[fFdDmMLuU]+$/, '');
      const minimum = unquoteCSharpString(named.minimum ?? named.min ?? positional[2] ?? '0').replace(/[fFdDmMLuU]+$/, '');
      const maximum = unquoteCSharpString(named.maximum ?? named.max ?? positional[3] ?? '100').replace(/[fFdDmMLuU]+$/, '');
      const step = unquoteCSharpString(named.step ?? positional[4] ?? '1').replace(/[fFdDmMLuU]+$/, '');
      const label = unquoteCSharpString(named.label ?? positional[5] ?? `"${key}"`);
      parameter = {
        key,
        label: label || key,
        kind: 'Number',
        valueKind,
        defaultValue,
        minimum,
        maximum,
        step,
        useSlider: true,
        choices: []
      };
    } else {
      // Inputs.Number
      const defaultValue = unquoteCSharpString(named.defaultValue ?? positional[1] ?? '0').replace(/[fFdDmMLuU]+$/, '');
      const label = unquoteCSharpString(named.label ?? positional[2] ?? `"${key}"`);
      parameter = {
        key,
        label: label || key,
        kind: 'Number',
        valueKind,
        defaultValue,
        minimum: named.minimum ? unquoteCSharpString(named.minimum) : undefined,
        maximum: named.maximum ? unquoteCSharpString(named.maximum) : undefined,
        useSlider: false,
        choices: []
      };
    }

    const existing = byKey.get(key);
    if (existing && existing.kind !== parameter.kind) {
      throw new Error(`Input "${key}" is declared with conflicting kinds (${existing.kind} vs ${parameter.kind}).`);
    }
    if (!existing) {
      byKey.set(key, parameter);
    }
  }

  if (!foundAny && !existingDefinesInputs) {
    return {
      parameters: structuredClone(fallbackParameters),
      scriptDefinesInputs: false
    };
  }

  return {
    parameters: Array.from(byKey.values()),
    scriptDefinesInputs: foundAny
  };
}

function lineAndColumnAt(source: string, index: number): { line: number; column: number } {
  let line = 1;
  let lastNewline = -1;
  for (let i = 0; i < index && i < source.length; i++) {
    if (source[i] === '\n') {
      line++;
      lastNewline = i;
    }
  }
  return { line, column: index - lastNewline };
}

export function compileCSharpScript(code: string): CompileResult {
  const diagnostics: CompileDiagnostic[] = [];
  const text = String(code ?? '');

  if (!text.trim()) {
    diagnostics.push({
      severity: 'Error',
      line: 1,
      column: 1,
      message: 'Script is empty. Add C# statements before compiling.'
    });
    return { success: false, diagnostics };
  }

  const stack: Array<{ char: string; expected: string; index: number }> = [];
  const pairs: Record<string, string> = { '(': ')', '{': '}', '[': ']' };
  const closers = new Set([')', '}', ']']);

  let i = 0;
  let inString = false;
  let verbatim = false;
  let stringStart = 0;
  let inChar = false;

  while (i < text.length) {
    const ch = text[i];
    const next = text[i + 1];

    if (inString) {
      if (verbatim) {
        if (ch === '"' && next === '"') {
          i += 2;
          continue;
        }
        if (ch === '"') {
          inString = false;
          verbatim = false;
        }
      } else {
        if (ch === '\\' && next !== undefined) {
          i += 2;
          continue;
        }
        if (ch === '\n') {
          const pos = lineAndColumnAt(text, stringStart);
          diagnostics.push({
            severity: 'Error',
            line: pos.line,
            column: pos.column,
            message: 'Unterminated string literal.'
          });
          inString = false;
        } else if (ch === '"') {
          inString = false;
        }
      }
      i++;
      continue;
    }

    if (inChar) {
      if (ch === '\\' && next !== undefined) {
        i += 2;
        continue;
      }
      if (ch === "'" || ch === '\n') inChar = false;
      i++;
      continue;
    }

    if (ch === '/' && next === '/') {
      while (i < text.length && text[i] !== '\n') i++;
      continue;
    }

    if (ch === '/' && next === '*') {
      const start = i;
      i += 2;
      let closed = false;
      while (i < text.length) {
        if (text[i] === '*' && text[i + 1] === '/') {
          closed = true;
          i += 2;
          break;
        }
        i++;
      }
      if (!closed) {
        const pos = lineAndColumnAt(text, start);
        diagnostics.push({
          severity: 'Error',
          line: pos.line,
          column: pos.column,
          message: 'Unterminated block comment (missing */).'
        });
      }
      continue;
    }

    if ((ch === '@' && next === '"') || (ch === '$' && next === '@' && text[i + 2] === '"') || (ch === '@' && next === '$' && text[i + 2] === '"')) {
      stringStart = i;
      inString = true;
      verbatim = true;
      i += text[i + 2] === '"' && (next === '@' || next === '$') ? 3 : 2;
      continue;
    }

    if (ch === '"') {
      stringStart = i;
      inString = true;
      verbatim = false;
      i++;
      continue;
    }

    if (ch === "'") {
      inChar = true;
      i++;
      continue;
    }

    if (pairs[ch]) {
      stack.push({ char: ch, expected: pairs[ch], index: i });
    } else if (closers.has(ch)) {
      const top = stack.pop();
      if (!top || top.expected !== ch) {
        const pos = lineAndColumnAt(text, i);
        diagnostics.push({
          severity: 'Error',
          line: pos.line,
          column: pos.column,
          message: top ? `Expected '${top.expected}' to match '${top.char}', but found '${ch}'.` : `Unexpected closing '${ch}'.`
        });
      }
    }
    i++;
  }

  if (inString) {
    const pos = lineAndColumnAt(text, stringStart);
    diagnostics.push({
      severity: 'Error',
      line: pos.line,
      column: pos.column,
      message: 'Unterminated string literal.'
    });
  }

  for (const unclosed of stack) {
    const pos = lineAndColumnAt(text, unclosed.index);
    diagnostics.push({
      severity: 'Error',
      line: pos.line,
      column: pos.column,
      message: `Unclosed '${unclosed.char}'; expected '${unclosed.expected}'.`
    });
  }

  try {
    parseCSharpInputDeclarations(text);
  } catch (error) {
    diagnostics.push({
      severity: 'Error',
      line: 1,
      column: 1,
      message: error instanceof Error ? error.message : String(error)
    });
  }

  return {
    success: diagnostics.filter(d => d.severity === 'Error').length === 0,
    diagnostics
  };
}

function evaluateInterpolationHole(hole: string, vars: Record<string, string>): string {
  let trimmed = hole.trim();
  if (trimmed.startsWith('(') && trimmed.endsWith(')')) {
    trimmed = trimmed.slice(1, -1).trim();
  }

  // Handle top-level ternary expression: condition ? whenTrue : whenFalse
  let depth = 0;
  let inQuotes = false;
  let qIndex = -1;
  let cIndex = -1;
  for (let i = 0; i < trimmed.length; i++) {
    const ch = trimmed[i];
    if (ch === '"' && trimmed[i - 1] !== '\\') {
      inQuotes = !inQuotes;
      continue;
    }
    if (inQuotes) continue;
    if (ch === '(' || ch === '[') depth++;
    else if (ch === ')' || ch === ']') depth = Math.max(0, depth - 1);
    else if (depth === 0 && ch === '?' && trimmed[i + 1] !== '?' && trimmed[i + 1] !== '.' && qIndex === -1) {
      qIndex = i;
    } else if (depth === 0 && ch === ':' && qIndex !== -1 && cIndex === -1) {
      cIndex = i;
      break;
    }
  }

  if (qIndex !== -1 && cIndex !== -1) {
    const cond = trimmed.slice(0, qIndex).trim();
    const whenTrue = trimmed.slice(qIndex + 1, cIndex).trim();
    const whenFalse = trimmed.slice(cIndex + 1).trim();
    let truthy = false;
    if (Object.hasOwn(vars, cond)) {
      truthy = vars[cond] === 'true' || (vars[cond] !== 'false' && vars[cond] !== '0' && vars[cond] !== '');
    } else {
      const cmp = cond.match(/^([A-Za-z_][A-Za-z0-9_]*)(?:\s*\+\s*([A-Za-z0-9_.-]+))?\s*(>|>=|<|<=|==|!=)\s*([A-Za-z0-9_.-]+)$/);
      if (cmp) {
        const leftBase = Number(vars[cmp[1]] ?? NaN);
        const leftAdd = cmp[2] ? Number(vars[cmp[2]] ?? cmp[2]) : 0;
        const rightVal = Number(vars[cmp[4]] ?? cmp[4]);
        const leftVal = leftBase + leftAdd;
        if (!Number.isNaN(leftVal) && !Number.isNaN(rightVal)) {
          if (cmp[3] === '>') truthy = leftVal > rightVal;
          else if (cmp[3] === '>=') truthy = leftVal >= rightVal;
          else if (cmp[3] === '<') truthy = leftVal < rightVal;
          else if (cmp[3] === '<=') truthy = leftVal <= rightVal;
          else if (cmp[3] === '==') truthy = leftVal === rightVal;
          else if (cmp[3] === '!=') truthy = leftVal !== rightVal;
        }
      }
    }
    const branch = truthy ? whenTrue : whenFalse;
    if (branch === '""' || branch === 'string.Empty' || branch === 'String.Empty') return '';
    return interpolateTemplate(branch, vars);
  }

  // Strip top-level format specifier like :F1 or :0.## when not a ternary
  const colonIdx = trimmed.indexOf(':');
  if (colonIdx > 0 && !trimmed.includes('"')) {
    trimmed = trimmed.slice(0, colonIdx).trim();
  }

  if (Object.hasOwn(vars, trimmed)) return vars[trimmed];

  const toStringCall = trimmed.match(/^([A-Za-z_][A-Za-z0-9_]*)\s*\.\s*ToString\s*\([^)]*\)$/);
  if (toStringCall && Object.hasOwn(vars, toStringCall[1])) {
    return vars[toStringCall[1]];
  }

  const simpleCall = trimmed.match(/^(?:Text|Format)\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)$/);
  if (simpleCall && Object.hasOwn(vars, simpleCall[1])) {
    return vars[simpleCall[1]];
  }

  return vars[trimmed] ?? trimmed;
}

function interpolateTemplate(rawExpr: string, vars: Record<string, string>): string {
  const trimmedExpr = rawExpr.trim();
  const isQuotedLiteral =
    trimmedExpr.startsWith('"') ||
    trimmedExpr.startsWith('$"') ||
    trimmedExpr.startsWith('@"') ||
    trimmedExpr.startsWith('$@"') ||
    trimmedExpr.startsWith('@$"');

  if (!isQuotedLiteral) {
    if (Object.hasOwn(vars, trimmedExpr)) return vars[trimmedExpr];
    const toStringCall = trimmedExpr.match(/^([A-Za-z_][A-Za-z0-9_]*)\s*\.\s*ToString\s*\([^)]*\)$/);
    if (toStringCall && Object.hasOwn(vars, toStringCall[1])) {
      return vars[toStringCall[1]];
    }
    const textCall = trimmedExpr.match(/^(?:Text|Format)\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)$/);
    if (textCall && Object.hasOwn(vars, textCall[1])) {
      return vars[textCall[1]];
    }
  }

  const unquoted = unquoteCSharpString(trimmedExpr);
  let out = '';
  let i = 0;
  while (i < unquoted.length) {
    const ch = unquoted[i];
    if (ch === '{') {
      if (unquoted[i + 1] === '{') {
        out += '{';
        i += 2;
        continue;
      }
      let depth = 1;
      let inQuotes = false;
      let j = i + 1;
      while (j < unquoted.length && depth > 0) {
        const cj = unquoted[j];
        if (cj === '"' && unquoted[j - 1] !== '\\') {
          inQuotes = !inQuotes;
        } else if (!inQuotes) {
          if (cj === '{') depth++;
          else if (cj === '}') depth--;
        }
        j++;
      }
      if (depth === 0) {
        const holeContent = unquoted.slice(i + 1, j - 1);
        out += evaluateInterpolationHole(holeContent, vars);
        i = j;
        continue;
      }
    } else if (ch === '}' && unquoted[i + 1] === '}') {
      out += '}';
      i += 2;
      continue;
    }
    out += ch;
    i++;
  }
  return out;
}

export function simulateCSharpScriptExecution(options: {
  gameKey: string;
  projectName: string;
  controlSlug?: string;
  controlName: string;
  code: string;
  parameters: ScriptParameter[];
  inputs?: Record<string, string>;
  gameState: GameRuntimeSimulationState;
  toggleEnabled?: boolean;
  offline?: boolean;
}): SimulatedExecutionResult {
  const {
    gameKey,
    projectName,
    controlSlug = '',
    controlName,
    code,
    parameters,
    inputs = {},
    gameState,
    toggleEnabled,
    offline = false
  } = options;

  const resolvedInputs: Record<string, string> = {};
  for (const param of parameters) {
    resolvedInputs[param.key] = Object.hasOwn(inputs, param.key) ? String(inputs[param.key]) : String(param.defaultValue ?? '');
  }
  for (const [k, v] of Object.entries(inputs)) {
    resolvedInputs[k] = String(v);
  }

  // Also map local C# variable names assigned from Inputs.* or shorthand slider/number/toggle/choice
  const cleaned = stripCommentsPreserveLines(expandShorthandScript(code));
  const varAssignRegex = /\b(?:var|int|float|double|long|string|bool)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*Inputs\s*\.\s*(?:Text|Number|Slider|Toggle|Choice|Get)(?:\s*<[^>]+>)?\s*\(\s*"([^"]+)"/g;
  let assignMatch: RegExpExecArray | null;
  const localVars: Record<string, string> = { ...resolvedInputs };
  while ((assignMatch = varAssignRegex.exec(cleaned)) !== null) {
    const varName = assignMatch[1];
    const keyName = assignMatch[2];
    if (Object.hasOwn(resolvedInputs, keyName)) {
      localVars[varName] = resolvedInputs[keyName];
    }
  }

  const logs: string[] = [];
  const observations: SimulatedObservation[] = [];
  let drawingFrame: DrawingFramePayload | null = null;
  const slugLower = `${controlSlug} ${controlName}`.toLowerCase();

  if (!gameState.playerPos) gameState.playerPos = createDefaultPlayerPos();
  if (!gameState.camera) gameState.camera = createDefaultCameraState();

  const spatialEval = evaluateSpatialAndDrawingCalls({
    code: cleaned,
    vars: localVars,
    playerPos: gameState.playerPos,
    camera: gameState.camera
  });
  if (spatialEval.logs.length > 0) {
    logs.push(...spatialEval.logs);
  }
  if (spatialEval.frame) {
    drawingFrame = spatialEval.frame;
    logs.push(`Internal drawing: rendered ${spatialEval.commands.length} primitive(s) at ${spatialEval.frame.width}x${spatialEval.frame.height}.`);
    observations.push({
      key: `${gameKey || 'project'}.drawing`,
      label: 'Internal drawing',
      value: `${spatialEval.commands.length} command(s) · FOV ${gameState.camera.fovDeg}°`,
      subject: `pos (${gameState.playerPos.x.toFixed(1)}, ${gameState.playerPos.y.toFixed(1)}, ${gameState.playerPos.z.toFixed(1)})`
    });
  } else if (spatialEval.mutatedSpatial) {
    observations.push({
      key: `${gameKey || 'project'}.spatial`,
      label: 'Position & Camera',
      value: `(${gameState.playerPos.x.toFixed(1)}, ${gameState.playerPos.y.toFixed(1)}, ${gameState.playerPos.z.toFixed(1)}) · FOV ${gameState.camera.fovDeg}°`,
      subject: gameState.camera.freeCam ? 'FreeCam Active' : 'Camera Locked'
    });
  }

  // Game-specific simulation updates so built-in modules behave authentically both in Launcher and offline Maker runs
  if (gameKey === 'terraria') {
    const amount = Number(resolvedInputs.amount ?? 20) || 20;
    if (slugLower.includes('add-max-life') || slugLower.includes('add max life') || code.includes('"terraria.maxlife"')) {
      const before = gameState.baseLife;
      const after = Math.min(500, Math.max(100, before + amount));
      gameState.baseLife = after;
      gameState.lifeMax = after + 20;
      gameState.life = Math.min(gameState.lifeMax, gameState.life + amount);
      logs.push(`Base max life ${before} -> ${after}${before + amount > 500 ? ' (capped at 500)' : ''}`);
      observations.push({ key: 'terraria.maxlife', label: 'Base max life', value: String(after), subject: 'Local player' });
    } else if (slugLower.includes('add-max-mana') || slugLower.includes('add max mana') || code.includes('"terraria.maxmana"')) {
      const before = gameState.baseMana;
      const after = Math.min(200, Math.max(20, before + amount));
      gameState.baseMana = after;
      gameState.manaMax = after + 20;
      gameState.mana = gameState.manaMax;
      logs.push(`Base max mana ${before} -> ${after}`);
      observations.push({ key: 'terraria.maxmana', label: 'Base max mana', value: String(after), subject: 'Local player' });
    } else if (slugLower.includes('heal') || slugLower.includes('refill') || (code.includes('statLife =') && code.includes('statMana ='))) {
      gameState.life = gameState.lifeMax;
      gameState.mana = gameState.manaMax;
      logs.push(`Restored player to ${gameState.life}/${gameState.lifeMax} life and ${gameState.mana}/${gameState.manaMax} mana.`);
      observations.push({ key: 'terraria.life', label: 'Life', value: `${gameState.life} / ${gameState.lifeMax}`, subject: 'Local player' });
    } else if (slugLower.includes('range-ext') || slugLower.includes('range ext') || (code.includes('"terraria.reach"') && !code.includes('"terraria.life"'))) {
      if (toggleEnabled === false) {
        gameState.reachX = 5;
        gameState.reachY = 4;
        logs.push('Tile reach bonus cleared (5x4 tiles).');
      } else {
        gameState.reachX = 5 + amount;
        gameState.reachY = 4 + amount;
        logs.push(`Extended tile reach by +${amount} (${gameState.reachX}x${gameState.reachY} tiles).`);
      }
      observations.push({ key: 'terraria.reach', label: 'Tile reach', value: `${gameState.reachX} x ${gameState.reachY}`, subject: 'Local player' });
    } else if (slugLower.includes('inspect') || (code.includes('"terraria.life"') && code.includes('"terraria.reach"'))) {
      logs.push(`Life ${gameState.life}/${gameState.lifeMax} (base ${gameState.baseLife}), mana ${gameState.mana}/${gameState.manaMax} (base ${gameState.baseMana}), reach ${gameState.reachX}x${gameState.reachY} tiles`);
      observations.push(
        { key: 'terraria.life', label: 'Life', value: `${gameState.life} / ${gameState.lifeMax}`, subject: 'Local player' },
        { key: 'terraria.mana', label: 'Mana', value: `${gameState.mana} / ${gameState.manaMax}`, subject: 'Local player' },
        { key: 'terraria.baseMax', label: 'Base max life / mana', value: `${gameState.baseLife} / ${gameState.baseMana}`, subject: 'Local player' },
        { key: 'terraria.reach', label: 'Tile reach', value: `${gameState.reachX} x ${gameState.reachY}`, subject: 'Local player' }
      );
    }
  } else if (gameKey === 'bloons') {
    const amount = Number(resolvedInputs.amount ?? resolvedInputs.cash ?? 500) || 500;
    if (slugLower.includes('cash') || code.includes('"bloons.cash"') || code.includes('AddCash')) {
      gameState.cash += amount;
      logs.push(`In-match cash updated to $${gameState.cash.toLocaleString()}.`);
      observations.push({ key: 'bloons.cash', label: 'Match cash', value: `$${gameState.cash.toLocaleString()}`, subject: 'In-game simulation' });
    } else if (slugLower.includes('health') || slugLower.includes('lives') || slugLower.includes('shield') || code.includes('"bloons.lives"')) {
      gameState.lives += amount;
      logs.push(`Match lives updated to ${gameState.lives} (shield ${gameState.shield}).`);
      observations.push({ key: 'bloons.lives', label: 'Lives', value: String(gameState.lives), subject: 'In-game simulation' });
    }
  } else if (gameKey === 'hitman' && code.includes('"hitman.story."')) {
    const slot = Number(resolvedInputs.slot ?? 0);
    if (slot >= 1 && slot <= 4) {
      gameState.hitmanStoriesUnlocked[slot] = resolvedInputs.action === '1' ? 'Completed' : 'Unlocked';
    }
    const storyNames = ['Showstopper', 'Lights Out', 'A Rare Scoop', '15 Seconds of Fame'];
    observations.push({ key: 'hitman.stories', label: 'Mission stories', value: '4', subject: 'Paris · The Showstopper' });
    storyNames.forEach((title, index) => {
      const idx = index + 1;
      observations.push({
        key: `hitman.story.${idx}`,
        label: title,
        value: gameState.hitmanStoriesUnlocked[idx] || 'Locked',
        subject: slot === idx ? 'Applied' : `tile:000000000000000${idx}`
      });
    });
    logs.push(slot > 0 ? `Updated mission story #${slot} (${storyNames[slot - 1]}).` : 'Listed 4 mission stories in Paris.');
  } else if (gameKey === 'hitman' && code.includes('"hitman.challenge."')) {
    const num = Number(resolvedInputs.challenge ?? 0);
    if (num >= 1 && num <= 3) gameState.hitmanChallengesCompleted[num] = true;
    const challenges = ['Piano Man', 'Silent Assassin', 'Suit Only'];
    observations.push({ key: 'hitman.challenges', label: 'Mission challenges', value: '3', subject: 'Paris · The Showstopper' });
    challenges.forEach((title, index) => {
      const idx = index + 1;
      observations.push({
        key: `hitman.challenge.${idx}`,
        label: title,
        value: gameState.hitmanChallengesCompleted[idx] ? 'Completed' : 'Incomplete',
        subject: `ctile:challenge_${idx};complete`
      });
    });
    logs.push(num > 0 ? `Completed challenge "${challenges[num - 1]}".` : 'Listed 3 mission challenges.');
  } else if (gameKey === 'hitman' && code.includes('"hitman.item."')) {
    const itemNum = Number(resolvedInputs.item ?? 0);
    if (itemNum >= 1 && itemNum <= 4) {
      gameState.hitmanItemsCarried[itemNum] = (gameState.hitmanItemsCarried[itemNum] || 0) + 1;
    }
    const items = ['ICA19 Silverballer', 'Lockpick Mk III', 'Coins', 'Fiber Wire'];
    observations.push({ key: 'hitman.items', label: 'Mission items', value: '4', subject: 'Agent 47 Inventory' });
    items.forEach((title, index) => {
      const idx = index + 1;
      const count = gameState.hitmanItemsCarried[idx] || 0;
      observations.push({
        key: `hitman.item.${idx}`,
        label: title,
        value: count > 0 ? `In inventory (${count})` : 'Available in mission',
        subject: `itile:00000000-0000-4000-8000-00000000000${idx}`
      });
    });
    logs.push(itemNum > 0 ? `Added ${items[itemNum - 1]} to Agent 47's inventory.` : 'Listed 4 mission items.');
  }

  Object.assign(localVars, {
    life: String(gameState.life),
    lifeMax: String(gameState.lifeMax),
    baseLife: String(gameState.baseLife),
    mana: String(gameState.mana),
    manaMax: String(gameState.manaMax),
    baseMana: String(gameState.baseMana),
    reachX: String(gameState.reachX),
    reachY: String(gameState.reachY),
    before: String(gameState.baseLife),
    after: String(gameState.baseLife),
    target: String(gameState.baseLife),
    'pos.x': gameState.playerPos.x.toFixed(1),
    'pos.y': gameState.playerPos.y.toFixed(1),
    'pos.z': gameState.playerPos.z.toFixed(1),
    'camera.fov': gameState.camera.fovDeg.toFixed(0),
    'camera.yaw': gameState.camera.yawDeg.toFixed(1),
    'camera.pitch': gameState.camera.pitchDeg.toFixed(1)
  });

  // If no special-case handler populated observations/logs, parse direct Log(...) and ReportState(...) calls from C#
  if (logs.length === 0 && observations.length === 0) {
    const logPattern = /\bLog\s*\(/g;
    let m: RegExpExecArray | null;
    while ((m = logPattern.exec(cleaned)) !== null) {
      const extracted = extractBalancedCallArgs(cleaned, m.index + m[0].length - 1);
      if (extracted && extracted.argsText.trim()) {
        logs.push(interpolateTemplate(extracted.argsText.trim(), localVars));
      }
    }

    const reportPattern = /\bReportState\s*\(/g;
    while ((m = reportPattern.exec(cleaned)) !== null) {
      const extracted = extractBalancedCallArgs(cleaned, m.index + m[0].length - 1);
      if (extracted) {
        const args = splitTopLevelArgs(extracted.argsText);
        if (args.length >= 3) {
          observations.push({
            key: interpolateTemplate(args[0], localVars),
            label: interpolateTemplate(args[1], localVars),
            value: interpolateTemplate(args[2], localVars),
            subject: args[3] ? interpolateTemplate(args[3], localVars) : projectName
          });
        }
      }
    }
  }

  // Always guarantee clear, informative feedback for any control run
  if (logs.length === 0) {
    const inputSummary = Object.entries(resolvedInputs)
      .map(([k, v]) => `${k}=${v}`)
      .join(', ');
    const toggleSuffix = typeof toggleEnabled === 'boolean' ? ` (${toggleEnabled ? 'On' : 'Off'})` : '';
    logs.push(
      `${offline ? '[Offline]' : '[Attached]'} Executed "${controlName}"${toggleSuffix} on ${projectName}${inputSummary ? ` with ${inputSummary}` : ''}.`
    );
  }

  if (observations.length === 0) {
    const firstInput = Object.entries(resolvedInputs)[0];
    observations.push({
      key: `${gameKey || 'project'}.${controlSlug || 'lastAction'}`,
      label: controlName,
      value: typeof toggleEnabled === 'boolean'
        ? (toggleEnabled ? 'Active (On)' : 'Restored (Off)')
        : firstInput
          ? `Applied (${firstInput[0]}: ${firstInput[1]})`
          : 'Verified',
      subject: offline ? `${projectName} · Offline check` : `${projectName} · Live session`
    });
  }

  return { logs, observations, drawingFrame };
}

export interface CompletionSuggestionItem {
  text: string;
  displayText: string;
  insertionText: string;
  description: string;
  detailId?: string;
}

const BASE_COMPLETIONS: CompletionSuggestionItem[] = [
  {
    text: 'Cancellation.ThrowIfCancellationRequested()',
    displayText: 'Cancellation.ThrowIfCancellationRequested()',
    insertionText: 'Cancellation.ThrowIfCancellationRequested();',
    description: 'Check if the user stopped the script or hit its deadline.'
  },
  {
    text: 'Log',
    displayText: 'Log(string message)',
    insertionText: 'Log("$1");',
    description: 'Write a status line to the Launcher and Maker script output log.'
  },
  {
    text: 'ReportState',
    displayText: 'ReportState(string key, string label, string value, string? subject = null)',
    insertionText: 'ReportState("player.health", "Health", "100 / 100", "Local player");',
    description: 'Publish a structured observation card to Launcher and Maker.'
  },
  {
    text: 'Inputs.Slider',
    displayText: 'Inputs.Slider<int>(key, defaultValue, min, max, step, label)',
    insertionText: 'Inputs.Slider<int>("amount", 100, 0, 1000, 1, label: "Amount")',
    description: 'Declare a numeric range slider input shown in Launcher and Maker.'
  },
  {
    text: 'Inputs.Number',
    displayText: 'Inputs.Number<int>(key, defaultValue, label)',
    insertionText: 'Inputs.Number<int>("amount", 100, label: "Amount")',
    description: 'Declare a typed numeric input field.'
  },
  {
    text: 'Inputs.Text',
    displayText: 'Inputs.Text(key, defaultValue, label)',
    insertionText: 'Inputs.Text("query", "", label: "Search text")',
    description: 'Declare a text input field.'
  },
  {
    text: 'Inputs.Toggle',
    displayText: 'Inputs.Toggle(key, defaultValue, label)',
    insertionText: 'Inputs.Toggle("enabled", true, label: "Enabled")',
    description: 'Declare a boolean checkbox input.'
  },
  {
    text: 'Inputs.Choice',
    displayText: 'Inputs.Choice(key, defaultValue, choices, label)',
    insertionText: 'Inputs.Choice("mode", "Normal", new[] { "Normal", "Fast" }, label: "Mode")',
    description: 'Declare a dropdown choice input.'
  },
  {
    text: 'game.Player',
    displayText: 'game.Player',
    insertionText: 'game.Player',
    description: 'Access the local player wrapper from the generated helper DLL.'
  },
  ...SHORTHAND_COMPLETIONS.map(item => ({
    text: item.text,
    displayText: item.displayText,
    insertionText: item.insertionText,
    description: item.description
  }))
];

export function completeCSharpScript(code: string, position: number, extraItems: CompletionSuggestionItem[] = []) {
  const safePos = Math.max(0, Math.min(code.length, Number(position) || 0));
  let start = safePos;
  while (start > 0 && /[A-Za-z0-9_.]/.test(code[start - 1])) {
    start--;
  }
  const prefix = code.slice(start, safePos).toLowerCase();
  const all = [...BASE_COMPLETIONS, ...extraItems];
  const items = all.filter(item => !prefix || item.text.toLowerCase().includes(prefix));
  return {
    start,
    length: safePos - start,
    isIncomplete: false,
    items
  };
}

export function signatureHelpCSharpScript(code: string, position: number) {
  const safePos = Math.max(0, Math.min(code.length, Number(position) || 0));
  const before = code.slice(Math.max(0, safePos - 160), safePos);
  const callMatch = before.match(/\b(ReportState|Log|Inputs\.Slider|Inputs\.Number|Inputs\.Text|Inputs\.Toggle|Inputs\.Choice|slider|number|toggle|choice|pos\.set|pos\.add|pos\.forward|camera\.worldToScreen|camera\.freeCam|draw\.box|draw\.cornerBox|draw\.healthBar|draw\.crosshair|draw\.text|draw\.esp|draw\.tracer)(?:<[^>]+>)?\s*\(([^()]*)$/);
  if (!callMatch) return null;

  const fn = callMatch[1];
  const activeParameter = Math.max(0, callMatch[2].split(',').length - 1);

  const signaturesByFn: Record<string, { label: string; documentation: string; parameters: Array<{ label: string; documentation: string }> }> = {
    ReportState: {
      label: 'void ReportState(string key, string label, string value, string? subject = null)',
      documentation: 'Report a named game observation to Launcher and Maker.',
      parameters: [
        { label: 'string key', documentation: 'Stable observation key (e.g. "terraria.life").' },
        { label: 'string label', documentation: 'Human-readable title.' },
        { label: 'string value', documentation: 'Formatted current value.' },
        { label: 'string? subject = null', documentation: 'Optional entity or context caption.' }
      ]
    },
    Log: {
      label: 'void Log(string message)',
      documentation: 'Append a line to the script output log.',
      parameters: [{ label: 'string message', documentation: 'Message text to record.' }]
    },
    'Inputs.Slider': {
      label: 'T Inputs.Slider<T>(string key, T defaultValue, T minimum, T maximum, T step, string? label = null)',
      documentation: 'Declare a slider parameter input.',
      parameters: [
        { label: 'string key', documentation: 'Unique input key.' },
        { label: 'T defaultValue', documentation: 'Initial value.' },
        { label: 'T minimum', documentation: 'Minimum slider value.' },
        { label: 'T maximum', documentation: 'Maximum slider value.' },
        { label: 'T step', documentation: 'Slider increment.' },
        { label: 'string? label = null', documentation: 'Visible label in UI.' }
      ]
    },
    'Inputs.Number': {
      label: 'T Inputs.Number<T>(string key, T defaultValue, string? label = null)',
      documentation: 'Declare a numeric parameter input.',
      parameters: [
        { label: 'string key', documentation: 'Unique input key.' },
        { label: 'T defaultValue', documentation: 'Initial numeric value.' },
        { label: 'string? label = null', documentation: 'Visible label in UI.' }
      ]
    },
    'Inputs.Text': {
      label: 'string Inputs.Text(string key, string defaultValue = "", string? label = null)',
      documentation: 'Declare a text parameter input.',
      parameters: [
        { label: 'string key', documentation: 'Unique input key.' },
        { label: 'string defaultValue', documentation: 'Initial string value.' },
        { label: 'string? label = null', documentation: 'Visible label in UI.' }
      ]
    },
    'Inputs.Toggle': {
      label: 'bool Inputs.Toggle(string key, bool defaultValue = false, string? label = null)',
      documentation: 'Declare a boolean checkbox parameter input.',
      parameters: [
        { label: 'string key', documentation: 'Unique input key.' },
        { label: 'bool defaultValue', documentation: 'Initial checked value.' },
        { label: 'string? label = null', documentation: 'Visible label in UI.' }
      ]
    },
    'Inputs.Choice': {
      label: 'T Inputs.Choice<T>(string key, T defaultValue, T[] choices, string? label = null)',
      documentation: 'Declare a dropdown choice parameter input.',
      parameters: [
        { label: 'string key', documentation: 'Unique input key.' },
        { label: 'T defaultValue', documentation: 'Initial selected option.' },
        { label: 'T[] choices', documentation: 'Array of selectable options.' },
        { label: 'string? label = null', documentation: 'Visible label in UI.' }
      ]
    },
    slider: {
      label: 'int slider(string key, int defaultValue, int min, int max, int step = 1, string? label = null)',
      documentation: 'Concise shorthand for declaring a numeric slider input.',
      parameters: [
        { label: 'string key', documentation: 'Unique input key.' },
        { label: 'int defaultValue', documentation: 'Initial value.' },
        { label: 'int min', documentation: 'Minimum value.' },
        { label: 'int max', documentation: 'Maximum value.' },
        { label: 'int step = 1', documentation: 'Slider step increment.' },
        { label: 'string? label = null', documentation: 'Display label.' }
      ]
    },
    'pos.set': {
      label: 'void pos.set(float x, float y, float z)',
      documentation: 'Teleport the local player directly to world coordinates (x, y, z).',
      parameters: [
        { label: 'float x', documentation: 'Target world X coordinate.' },
        { label: 'float y', documentation: 'Target world Y (height) coordinate.' },
        { label: 'float z', documentation: 'Target world Z coordinate.' }
      ]
    },
    'camera.worldToScreen': {
      label: 'ScreenPoint camera.worldToScreen(Vec3 worldPos)',
      documentation: 'Project a 3D world position onto 2D viewport screen coordinates.',
      parameters: [{ label: 'Vec3 worldPos', documentation: '3D world position to project.' }]
    },
    'draw.esp': {
      label: 'void draw.esp(Entity target, string color = "#EF4444", bool showHealth = true, bool showTracer = true)',
      documentation: 'Draw projected 3D ESP corner box, health bar, label, and snapline tracer.',
      parameters: [
        { label: 'Entity target', documentation: 'Target entity or world.entities loop item.' },
        { label: 'string color = "#EF4444"', documentation: 'Hex or named highlight color.' },
        { label: 'bool showHealth = true', documentation: 'Draw auto-colored health bar above target.' },
        { label: 'bool showTracer = true', documentation: 'Draw snapline from bottom-center.' }
      ]
    },
    'draw.cornerBox': {
      label: 'void draw.cornerBox(float x, float y, float width, float height, string color, float thickness = 2f)',
      documentation: 'Draw tactical ESP corner brackets around a 2D bounding box.',
      parameters: [
        { label: 'float x', documentation: 'Left X pixel.' },
        { label: 'float y', documentation: 'Top Y pixel.' },
        { label: 'float width', documentation: 'Box width.' },
        { label: 'float height', documentation: 'Box height.' },
        { label: 'string color', documentation: 'Hex color string.' },
        { label: 'float thickness = 2f', documentation: 'Stroke thickness.' }
      ]
    },
    'draw.healthBar': {
      label: 'void draw.healthBar(float x, float y, float width, float height, float current, float max)',
      documentation: 'Draw an auto-colored proportional health bar.',
      parameters: [
        { label: 'float x', documentation: 'Left X pixel.' },
        { label: 'float y', documentation: 'Top Y pixel.' },
        { label: 'float width', documentation: 'Bar width.' },
        { label: 'float height', documentation: 'Bar height.' },
        { label: 'float current', documentation: 'Current health value.' },
        { label: 'float max', documentation: 'Maximum health value.' }
      ]
    },
    'draw.crosshair': {
      label: 'void draw.crosshair(float size = 10, string color = "#22C55E", float gap = 4)',
      documentation: 'Draw a centered tactical crosshair reticle.',
      parameters: [
        { label: 'float size = 10', documentation: 'Arm length in pixels.' },
        { label: 'string color = "#22C55E"', documentation: 'Reticle color.' },
        { label: 'float gap = 4', documentation: 'Center gap in pixels.' }
      ]
    }
  };

  const sig = signaturesByFn[fn];
  if (!sig) return null;
  const clampedParam = Math.min(sig.parameters.length - 1, activeParameter);
  return {
    activeSignature: 0,
    activeParameter: clampedParam,
    signatures: [{ ...sig, activeParameter: clampedParam }]
  };
}
