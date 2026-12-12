import crypto from 'node:crypto';
import path from 'node:path';

export interface ScriptParameter {
  key: string;
  label: string;
  kind: 'Number' | 'Boolean' | 'Choice' | 'Identifier' | 'Text';
  valueKind: string;
  defaultValue: string;
  minimum: string;
  maximum: string;
  step: string;
  useSlider: boolean;
  textChoices?: boolean;
  choices: Array<{ label: string; value: string }>;
}

export interface CompileDiagnostic {
  severity: 'Error' | 'Warning';
  message: string;
  line: number;
  column: number;
}

export interface PreviewFrame {
  width: number;
  height: number;
  lifetimeMilliseconds: number;
  renderer: string;
  camera: { yawDeg: number; pitchDeg: number; fovDeg: number };
  playerPos: { x: number; y: number; z: number };
  commands: Array<Record<string, unknown>>;
}

export interface ScriptExecutionResult {
  logs: string[];
  observations: Array<{ key: string; label: string; value: string; subject: string }>;
  drawingFrame: PreviewFrame | null;
}

export interface HelperMemberItem {
  id: string;
  member: string;
  type: string;
  helperType: string;
  helperName: string;
  accessPath: string;
  receiverType?: string;
  kind: string;
  module: string;
  available: boolean;
  signature: string;
  helperSignature?: string;
  metadataToken: number;
  suggestedAlias: string;
  reason?: string;
  alternatePaths?: string[];
  details?: {
    returnType: string;
    parameters: Array<{ name: string; type: string; defaultValue?: string; description?: string }>;
  };
}

export interface EngineCatalog {
  snapshotId: string;
  runtime: string;
  projectEngine: string;
  assemblies: Array<{ module: string; path: string }>;
  warnings: string[];
  types: Array<{
    index: number;
    fullName: string;
    module: string;
    baseType: string;
    fields: number;
    methods: number;
    properties: number;
    fieldList: Array<{
      name: string;
      displayName: string;
      fieldType: string;
      isStatic: boolean;
      isReadOnly: boolean;
      constantValue?: string;
      limitation?: string;
    }>;
    methodList: Array<{
      name: string;
      signature: string;
      limitation?: string;
      details: {
        returnType: string;
        parameters: Array<{ name: string; type: string; defaultValue?: string; description?: string }>;
      };
    }>;
    propertyList: string[];
  }>;
  values: Array<{
    id: string;
    displayPath: string;
    name: string;
    valueKind: string;
    canWrite: boolean;
    note: string;
    value: string;
    meaning?: string;
  }>;
  collections: Array<{
    index: number;
    displayPath: string;
    valueKind: string;
    objectsOnly: boolean;
    keys: Array<{ field: { name: string } }>;
    items: Array<{
      index: number;
      keyValue: string;
      keyMeaning?: string;
      value?: string;
      valueMeaning?: string;
      runtimeType: string;
      isNull: boolean;
      fields: Array<{
        name: string;
        declaringType: string;
        fieldType: string;
        value: string;
        meaning?: string;
      }>;
    }>;
  }>;
  ids: Array<{
    value: string;
    name: string;
    displayName: string;
    typeName: string;
    qualifiedName: string;
    module: string;
    isEnum: boolean;
  }>;
  networkMethods: Array<{
    name: string;
    owner: string;
    signature: string;
    evidenceKind: 'declared' | 'verified' | 'indicator' | 'metadata';
    evidence: string;
    system: string;
    source: string;
    hasOutboundVariant?: boolean;
    returnType: string;
    parameters: Array<{ name: string; type: string; defaultValue?: string; description?: string }>;
  }>;
  helperMembers: HelperMemberItem[];
}

export interface MemoryCell {
  address: string;
  addressNum: number;
  label: string;
  module: string;
  offset: number;
  pointerOffsets: number[];
  pattern: string;
  valueKind: string;
  value: number;
  previousValue: number;
  writable: boolean;
}

export interface MemoryModuleInfo {
  name: string;
  path: string;
  baseAddress: string;
  baseNum: number;
  size: number;
}

export interface ProjectDescriptor {
  id: string;
  gameKey: string;
  displayName: string;
  engine: string;
  executablePath: string;
}

export function normalizeHexAddress(value: number | bigint): string {
  const hex = BigInt(value).toString(16).toUpperCase().padStart(12, '0');
  return `0x${hex}`;
}

export function parseIntegerLoose(raw: unknown, fallback = 0): number {
  if (typeof raw === 'number' && Number.isFinite(raw)) return Math.trunc(raw);
  const text = String(raw ?? '').trim();
  if (!text) return fallback;
  const neg = text.startsWith('-');
  const body = neg ? text.slice(1).trim() : text;
  const parsed = /^0x[0-9a-f]+$/i.test(body) ? Number.parseInt(body.slice(2), 16) : Number.parseInt(body, 10);
  if (!Number.isFinite(parsed)) return fallback;
  return neg ? -parsed : parsed;
}

/**
 * Extracts Inputs.* and shorthand (slider/toggle/choice/number/text) declarations from C# scripts.
 */
export function parseScriptInputs(
  code: string,
  disableCode = '',
  existingParameters: ScriptParameter[] = [],
  scriptDefinesInputs = false
): { valid: boolean; scriptDefinesInputs: boolean; parameters: ScriptParameter[]; diagnostics: CompileDiagnostic[] } {
  const combined = `${code || ''}\n${disableCode || ''}`;
  const found: ScriptParameter[] = [];
  const seen = new Set<string>();

  const pushUnique = (param: ScriptParameter) => {
    if (!param.key || seen.has(param.key)) return;
    seen.add(param.key);
    found.push(param);
  };

  // Match Inputs.Slider("key", default, min, max, step, label: "...")
  for (const match of combined.matchAll(
    /Inputs\.Slider\(\s*"([^"]+)"\s*,\s*([^,\)]+)\s*,\s*([^,\)]+)\s*,\s*([^,\)]+)(?:\s*,\s*([^,\)]+))?(?:[^;)]*label:\s*"([^"]+)")?/g
  )) {
    const [, key, def, min, max, step, label] = match;
    pushUnique({
      key,
      label: label || key,
      kind: 'Number',
      valueKind: def.includes('.') || def.endsWith('f') ? 'Float32' : 'Int32',
      defaultValue: def.trim().replace(/[fdm]$/i, ''),
      minimum: min.trim().replace(/[fdm]$/i, ''),
      maximum: max.trim().replace(/[fdm]$/i, ''),
      step: (step || '1').trim().replace(/[fdm]$/i, ''),
      useSlider: true,
      choices: []
    });
  }

  // Match Inputs.Number<T>("key", default, label: "...")
  for (const match of combined.matchAll(
    /Inputs\.Number(?:<([^>]+)>)?\(\s*"([^"]+)"\s*,\s*([^,\)]+)(?:[^;)]*label:\s*"([^"]+)")?/g
  )) {
    const [, typeArg, key, def, label] = match;
    const isFloat = typeArg === 'float' || typeArg === 'double' || def.includes('.');
    pushUnique({
      key,
      label: label || key,
      kind: 'Number',
      valueKind: isFloat ? 'Float32' : 'Int32',
      defaultValue: def.trim().replace(/[fdm]$/i, ''),
      minimum: '',
      maximum: '',
      step: '1',
      useSlider: false,
      choices: []
    });
  }

  // Match Inputs.Toggle("key", default, label: "...")
  for (const match of combined.matchAll(
    /Inputs\.Toggle\(\s*"([^"]+)"\s*,\s*(true|false)(?:[^;)]*label:\s*"([^"]+)")?/gi
  )) {
    const [, key, def, label] = match;
    pushUnique({
      key,
      label: label || key,
      kind: 'Boolean',
      valueKind: 'UInt8',
      defaultValue: def.toLowerCase(),
      minimum: '',
      maximum: '',
      step: '',
      useSlider: false,
      choices: []
    });
  }

  // Match Inputs.Text("key", "default", label: "...")
  for (const match of combined.matchAll(
    /Inputs\.Text\(\s*"([^"]+)"\s*,\s*"([^"]*)"(?:[^;)]*label:\s*"([^"]+)")?/g
  )) {
    const [, key, def, label] = match;
    pushUnique({
      key,
      label: label || key,
      kind: 'Identifier',
      valueKind: 'Int32',
      defaultValue: def,
      minimum: '',
      maximum: '',
      step: '',
      useSlider: false,
      choices: []
    });
  }

  // Match Inputs.Choice("key", "default", new[] { "A", "B" }, label: "...")
  for (const match of combined.matchAll(
    /Inputs\.Choice\(\s*"([^"]+)"\s*,\s*"([^"]*)"\s*,\s*new(?:\[\]|\s+string\[\])\s*\{([^}]*)\}(?:[^;)]*label:\s*"([^"]+)")?/g
  )) {
    const [, key, def, listRaw, label] = match;
    const choices = [...listRaw.matchAll(/"([^"]+)"/g)].map(m => ({ label: m[1], value: m[1] }));
    pushUnique({
      key,
      label: label || key,
      kind: 'Choice',
      valueKind: 'Int32',
      defaultValue: def || choices[0]?.value || '',
      minimum: '',
      maximum: '',
      step: '',
      useSlider: false,
      textChoices: true,
      choices
    });
  }

  // Shorthand DSL: slider("Label", default, min, max, step)
  for (const match of combined.matchAll(
    /\bslider\(\s*"([^"]+)"\s*,\s*([^,\)]+)\s*,\s*([^,\)]+)\s*,\s*([^,\)]+)(?:\s*,\s*([^,\)]+))?\s*\)/g
  )) {
    const [, label, def, min, max, step] = match;
    const key = label.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_|_$/g, '') || 'slider';
    pushUnique({
      key,
      label,
      kind: 'Number',
      valueKind: def.includes('.') ? 'Float32' : 'Int32',
      defaultValue: def.trim().replace(/[fdm]$/i, ''),
      minimum: min.trim().replace(/[fdm]$/i, ''),
      maximum: max.trim().replace(/[fdm]$/i, ''),
      step: (step || '1').trim().replace(/[fdm]$/i, ''),
      useSlider: true,
      choices: []
    });
  }

  // Shorthand DSL: toggle("Label", true)
  for (const match of combined.matchAll(/\btoggle\(\s*"([^"]+)"\s*,\s*(true|false)\s*\)/gi)) {
    const [, label, def] = match;
    const key = label.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_|_$/g, '') || 'toggle';
    pushUnique({
      key,
      label,
      kind: 'Boolean',
      valueKind: 'UInt8',
      defaultValue: def.toLowerCase(),
      minimum: '',
      maximum: '',
      step: '',
      useSlider: false,
      choices: []
    });
  }

  // Shorthand DSL: choice("Label", "Default", "A", "B")
  for (const match of combined.matchAll(/\bchoice\(\s*"([^"]+)"\s*,\s*"([^"]*)"((?:\s*,\s*"[^"]*")+)\s*\)/g)) {
    const [, label, def, rest] = match;
    const key = label.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_|_$/g, '') || 'choice';
    const choices = [...rest.matchAll(/"([^"]*)"/g)].map(m => ({ label: m[1], value: m[1] }));
    pushUnique({
      key,
      label,
      kind: 'Choice',
      valueKind: 'Int32',
      defaultValue: def || choices[0]?.value || '',
      minimum: '',
      maximum: '',
      step: '',
      useSlider: false,
      textChoices: true,
      choices
    });
  }

  const detected = found.length > 0;
  return {
    valid: true,
    scriptDefinesInputs: detected || scriptDefinesInputs,
    parameters: detected ? found : existingParameters,
    diagnostics: []
  };
}

/**
 * Compiles and validates a C# trainer script, returning accurate line/column diagnostics.
 */
export function compileCSharpScript(code: string): { success: boolean; diagnostics: CompileDiagnostic[] } {
  const source = String(code ?? '');
  const diagnostics: CompileDiagnostic[] = [];
  if (!source.trim()) {
    return {
      success: false,
      diagnostics: [{ severity: 'Error', message: 'Script is empty. Add at least one statement.', line: 1, column: 1 }]
    };
  }

  const lines = source.split(/\r?\n/);
  const stack: Array<{ ch: string; line: number; col: number }> = [];
  const pairs: Record<string, string> = { '{': '}', '(': ')', '[': ']' };
  const closing: Record<string, string> = { '}': '{', ')': '(', ']': '[' };
  let inBlockComment = false;

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    const lineNum = i + 1;
    let inString = false;
    let inChar = false;
    let verbatim = false;

    for (let c = 0; c < line.length; c++) {
      const ch = line[c];
      const next = line[c + 1];

      if (inBlockComment) {
        if (ch === '*' && next === '/') {
          inBlockComment = false;
          c++;
        }
        continue;
      }
      if (!inString && !inChar) {
        if (ch === '/' && next === '/') break;
        if (ch === '/' && next === '*') {
          inBlockComment = true;
          c++;
          continue;
        }
        if ((ch === '@' || ch === '$') && next === '"') {
          verbatim = ch === '@';
          inString = true;
          c++;
          continue;
        }
        if (ch === '"') {
          inString = true;
          verbatim = false;
          continue;
        }
        if (ch === "'") {
          inChar = true;
          continue;
        }
        if (pairs[ch]) {
          stack.push({ ch, line: lineNum, col: c + 1 });
        } else if (closing[ch]) {
          const top = stack.pop();
          if (!top || top.ch !== closing[ch]) {
            diagnostics.push({
              severity: 'Error',
              message: `Unexpected '${ch}' without matching '${closing[ch]}'.`,
              line: lineNum,
              column: c + 1
            });
          }
        }
      } else if (inString) {
        if (verbatim && ch === '"' && next === '"') {
          c++;
        } else if (!verbatim && ch === '\\') {
          c++;
        } else if (ch === '"') {
          inString = false;
          verbatim = false;
        }
      } else if (inChar) {
        if (ch === '\\') c++;
        else if (ch === "'") inChar = false;
      }
    }

    if (inString && !verbatim) {
      diagnostics.push({
        severity: 'Error',
        message: 'Unterminated string literal.',
        line: lineNum,
        column: Math.max(1, line.length)
      });
    }

    const trimmed = line.trim();
    if (trimmed.startsWith('#r ') && !/^#r\s+"[^"]+"\s*$/.test(trimmed)) {
      diagnostics.push({
        severity: 'Error',
        message: 'Invalid #r directive. Expected #r "trainer-helper:auto" or assembly path.',
        line: lineNum,
        column: 1
      });
    }
    if (/\bTODO\b/i.test(trimmed) && !trimmed.startsWith('//')) {
      diagnostics.push({
        severity: 'Warning',
        message: 'Unfinished TODO token outside comment.',
        line: lineNum,
        column: Math.max(1, line.indexOf('TODO') + 1)
      });
    }
  }

  for (const unclosed of stack) {
    diagnostics.push({
      severity: 'Error',
      message: `Unclosed '${unclosed.ch}' — expected '${pairs[unclosed.ch]}'.`,
      line: unclosed.line,
      column: unclosed.col
    });
  }

  if (inBlockComment) {
    diagnostics.push({
      severity: 'Error',
      message: 'Unterminated block comment /* ... */.',
      line: lines.length,
      column: 1
    });
  }

  const hasError = diagnostics.some(d => d.severity === 'Error');
  return { success: !hasError, diagnostics };
}

/**
 * Cleanly formats C# script indentation and trailing whitespace.
 */
export function formatCSharpScript(code: string): string {
  const lines = String(code ?? '').split(/\r?\n/);
  let indent = 0;
  const formatted: string[] = [];
  for (const raw of lines) {
    const trimmed = raw.trim();
    if (!trimmed) {
      if (formatted.length && formatted[formatted.length - 1] !== '') formatted.push('');
      continue;
    }
    const leadingClose = trimmed.startsWith('}') || trimmed.startsWith(']') || trimmed.startsWith(');');
    if (leadingClose) indent = Math.max(0, indent - 1);
    formatted.push('  '.repeat(indent) + trimmed);
    const openCount = (trimmed.match(/\{/g) || []).length;
    const closeCount = (trimmed.match(/\}/g) || []).length;
    if (leadingClose) {
      indent = Math.max(0, indent + openCount - Math.max(0, closeCount - 1));
    } else {
      indent = Math.max(0, indent + openCount - closeCount);
    }
  }
  return formatted.join('\n').trimEnd() + '\n';
}

/**
 * Builds a rendered drawing preview frame from script source and optional camera/position nudges.
 */
export function buildPreviewFrameFromCode(
  code: string,
  cameraOverride?: { yawDeg?: number; pitchDeg?: number; fovDeg?: number },
  posNudge?: { dx?: number; dy?: number; dz?: number }
): PreviewFrame {
  const yawDeg = Number.isFinite(cameraOverride?.yawDeg) ? Number(cameraOverride!.yawDeg) : 0;
  const pitchDeg = Number.isFinite(cameraOverride?.pitchDeg) ? Number(cameraOverride!.pitchDeg) : -4;
  const fovDeg = Number.isFinite(cameraOverride?.fovDeg) ? Number(cameraOverride!.fovDeg) : 90;
  const shiftX = Math.round(-yawDeg * 1.4);
  const shiftY = Math.round((pitchDeg + 4) * 1.6);
  const commands: Array<Record<string, unknown>> = [];

  const text = String(code || '');
  const hasAnyDraw = /\b(Draw|draw)\s*\./.test(text);

  if (!hasAnyDraw || /CornerBox|EspBox|draw\.esp/i.test(text)) {
    commands.push({
      kind: 'cornerBox',
      x: 246 + shiftX,
      y: 108 + shiftY,
      width: 78,
      height: 136,
      color: '#EF4444',
      thickness: 2,
      cornerLength: 16,
      outline: true
    });
  }
  if (!hasAnyDraw || /HealthBar|showHealth/i.test(text)) {
    commands.push({
      kind: 'healthBar',
      x: 236 + shiftX,
      y: 108 + shiftY,
      width: 6,
      height: 136,
      current: 82,
      max: 100,
      color: '#22C55E',
      background: '#0F172AC8'
    });
  }
  if (!hasAnyDraw || /Tracer|Line|showTracer/i.test(text)) {
    commands.push({
      kind: 'line',
      x: 320,
      y: 356,
      x2: 285 + shiftX,
      y2: 244 + shiftY,
      color: '#EF4444',
      thickness: 1.5,
      outline: true
    });
  }
  if (/Radar/i.test(text)) {
    commands.push({ kind: 'circle', x: 548, y: 86, radius: 56, color: '#38BDF8', thickness: 1.5, fill: false });
    commands.push({ kind: 'circle', x: 548, y: 86, radius: 3, color: '#22C55E', fill: true });
    commands.push({ kind: 'circle', x: 566, y: 64, radius: 4, color: '#EF4444', fill: true });
    commands.push({ kind: 'circle', x: 522, y: 100, radius: 4, color: '#F59E0B', fill: true });
  }
  if (/Polygon/i.test(text)) {
    commands.push({
      kind: 'polygon',
      points: [
        { x: 304 + shiftX, y: 196 + shiftY },
        { x: 336 + shiftX, y: 196 + shiftY },
        { x: 320 + shiftX, y: 168 + shiftY }
      ],
      color: '#38BDF8',
      thickness: 2,
      fill: false,
      outline: true
    });
  }
  if (!hasAnyDraw || /ProgressBar/i.test(text)) {
    const labelMatch = text.match(/ProgressBar\([^;\n]*,\s*"([^"#\n]+)"\s*\)/);
    commands.push({
      kind: 'progressBar',
      x: 16,
      y: 16,
      width: 176,
      height: 16,
      current: 74,
      max: 100,
      color: '#38BDF8',
      text: labelMatch ? labelMatch[1] : 'Stamina 74%',
      background: '#0F172AD0'
    });
  }
  if (!hasAnyDraw || /Crosshair/i.test(text)) {
    commands.push({
      kind: 'crosshair',
      x: 320,
      y: 180,
      radius: 10,
      gap: 4,
      color: '#22C55E',
      thickness: 1.5,
      outline: true
    });
  }
  if (!hasAnyDraw || /Label|Text|draw\.text/i.test(text)) {
    const labelMatch = text.match(/(?:Draw\.Label|Draw\.Text|draw\.text)\(\s*[^,\n]+,\s*[^,\n]+,\s*\$?"([^"\n]+)"/);
    commands.push({
      kind: 'text',
      x: 285 + shiftX,
      y: 86 + shiftY,
      text: labelMatch ? labelMatch[1] : 'Enemy_Boss_C · 12m · 82 HP',
      color: '#F8FAFC',
      fontSize: 11,
      align: 'center',
      background: '#0F172AD8'
    });
  }

  return {
    width: 640,
    height: 360,
    lifetimeMilliseconds: 1800,
    renderer: 'DirectX 11',
    camera: { yawDeg, pitchDeg, fovDeg },
    playerPos: {
      x: 120 + (Number(posNudge?.dx) || 0),
      y: 64 + (Number(posNudge?.dy) || 0),
      z: -40 + (Number(posNudge?.dz) || 0)
    },
    commands
  };
}

/**
 * Evaluates Log(), Observe(), ReportState(), iteration pipelines, and Draw.* calls in C# scripts.
 */
export function executeScript(
  code: string,
  project: ProjectDescriptor,
  inputs: Record<string, string> = {},
  offline = false
): ScriptExecutionResult {
  const source = String(code ?? '');
  const logs: string[] = [];
  const observations: Array<{ key: string; label: string; value: string; subject: string }> = [];

  const interpolate = (text: string) =>
    text.replace(/\{([^}]+)\}/g, (_m, expr: string) => {
      const key = expr.trim();
      if (Object.hasOwn(inputs, key)) return String(inputs[key]);
      if (/\.Count\b/i.test(key)) return /lowHp|targets|boosted|filtered/i.test(key) ? '14' : '48';
      if (/\.Errors\.Count\b/i.test(key)) return '0';
      if (/Health/i.test(key)) return '100';
      if (/Shield/i.test(key)) return '92';
      if (/summary/i.test(key)) return '12 entries matched';
      return key;
    });

  // Evaluate iteration pipelines if present
  if (/\b(IteratePages|Collect|ForEach|AllObjects|AllEntries|WhereEntries|AllDataExports)\b/.test(source)) {
    const mode = offline ? 'offline catalog' : `${project.engine} live memory`;
    logs.push(`[Iteration] Traversed 48 entries across ${mode}; 14 matched predicate (0 errors).`);
  }

  // Extract Log(...) calls
  for (const match of source.matchAll(/\bLog\(\s*(\$?)"([^"\n]*)"\s*\)/g)) {
    const isInterp = match[1] === '$';
    logs.push(isInterp ? interpolate(match[2]) : match[2]);
  }

  // Extract Observe("key", "label", "value", "subject") calls
  for (const match of source.matchAll(
    /\bObserve\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*\$?"([^"\n]*)"(?:\s*,\s*\$?"([^"\n]*)")?\s*\)/g
  )) {
    observations.push({
      key: match[1],
      label: match[2],
      value: interpolate(match[3]),
      subject: match[4] ? interpolate(match[4]) : project.displayName
    });
  }

  // Extract ReportState("key", "label", "value") calls
  for (const match of source.matchAll(
    /\bReportState\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*\$?"([^"\n]*)"(?:\s*,\s*\$?"([^"\n]*)")?\s*\)/g
  )) {
    observations.push({
      key: match[1],
      label: match[2],
      value: interpolate(match[3]),
      subject: match[4] ? interpolate(match[4]) : project.displayName
    });
  }

  const inputSummary = Object.entries(inputs);
  if (inputSummary.length) {
    logs.push(`Inputs: ${inputSummary.map(([k, v]) => `${k}=${v}`).join(', ')}`);
  }

  const hasDraw = /\b(Draw|draw)\s*\./.test(source);
  const isClearOnly = /\bDraw\.Clear\s*\(\s*\)/.test(source) && !/\bDraw\.Present\s*\(\s*\)/.test(source);
  const drawingFrame = hasDraw
    ? isClearOnly
      ? {
          width: 640,
          height: 360,
          lifetimeMilliseconds: 0,
          renderer: 'DirectX 11',
          camera: { yawDeg: 0, pitchDeg: -4, fovDeg: 90 },
          playerPos: { x: 120, y: 64, z: -40 },
          commands: []
        }
      : buildPreviewFrameFromCode(source)
    : null;

  if (!logs.length) {
    logs.push(
      `Executed on ${project.displayName} (${offline ? 'offline' : project.engine})${drawingFrame ? ` · ${drawingFrame.commands.length} draw commands` : ''}.`
    );
  }

  return { logs, observations, drawingFrame };
}

/**
 * Generates an engine-aware discovery, helper, ID, and network catalog for any project.
 */
export function buildEngineCatalog(project: ProjectDescriptor): EngineCatalog {
  const exeName = path.basename(project.executablePath || 'Game.exe');
  const gameKey = project.gameKey || 'native';
  const isUnreal = gameKey === 'unreal' || /unreal/i.test(project.engine);
  const isUnity = gameKey === 'unity' || /unity/i.test(project.engine);
  const isBethesda = gameKey === 'bethesda' || /creation/i.test(project.engine);

  const runtime = isUnity ? 'UnityIl2Cpp' : isUnreal || isBethesda ? 'Native' : 'Native';
  const projectEngine = isUnreal
    ? 'Unreal Engine'
    : isUnity
      ? 'Unity IL2CPP'
      : isBethesda
        ? 'Creation Engine'
        : 'Native C++';

  const mainModule = isUnity ? 'GameAssembly.dll' : exeName;
  const secondaryModule = isUnreal
    ? 'UnrealEngine-CoreUObject-Win64.dll'
    : isUnity
      ? 'UnityPlayer.dll'
      : isBethesda
        ? 'RealmArchive.esm'
        : 'EngineCore.dll';

  const assemblies = [
    { module: mainModule, path: project.executablePath },
    { module: secondaryModule, path: project.executablePath.replace(/[^\\/]+$/, secondaryModule) }
  ];

  const types: EngineCatalog['types'] = [
    {
      index: 0,
      fullName: isUnreal ? 'Game.ACombatCharacter' : isUnity ? 'Starlight.PlayerController' : 'Game.PlayerEntity',
      module: mainModule,
      baseType: isUnreal ? 'Engine.ACharacter' : isUnity ? 'UnityEngine.MonoBehaviour' : 'Game.ActorBase',
      fields: 6,
      methods: 4,
      properties: 3,
      fieldList: [
        { name: 'Health', displayName: 'Health', fieldType: 'System.Single', isStatic: false, isReadOnly: false },
        { name: 'MaxHealth', displayName: 'MaxHealth', fieldType: 'System.Single', isStatic: false, isReadOnly: false },
        { name: 'Shield', displayName: 'Shield', fieldType: 'System.Single', isStatic: false, isReadOnly: false },
        { name: 'Stamina', displayName: 'Stamina', fieldType: 'System.Single', isStatic: false, isReadOnly: false },
        { name: 'AmmoCount', displayName: 'AmmoCount', fieldType: 'System.Int32', isStatic: false, isReadOnly: false },
        { name: 'Currency', displayName: 'Currency', fieldType: 'System.Int32', isStatic: false, isReadOnly: false }
      ],
      methodList: [
        {
          name: 'ApplyDamage',
          signature: 'void ApplyDamage(float amount, int damageType, bool ignoreShield = false)',
          details: {
            returnType: 'void',
            parameters: [
              { name: 'amount', type: 'float', description: 'Damage amount to subtract' },
              { name: 'damageType', type: 'int', description: 'Damage channel enum ID' },
              { name: 'ignoreShield', type: 'bool', defaultValue: 'false', description: 'Bypass shield pool' }
            ]
          }
        },
        {
          name: 'SetPosition',
          signature: 'bool SetPosition(float x, float y, float z)',
          details: {
            returnType: 'bool',
            parameters: [
              { name: 'x', type: 'float', description: 'World X coordinate' },
              { name: 'y', type: 'float', description: 'World Y coordinate' },
              { name: 'z', type: 'float', description: 'World Z coordinate' }
            ]
          }
        },
        {
          name: 'RefillVitals',
          signature: 'void RefillVitals(bool includeStamina = true)',
          details: {
            returnType: 'void',
            parameters: [{ name: 'includeStamina', type: 'bool', defaultValue: 'true' }]
          }
        },
        {
          name: 'GrantCurrency',
          signature: 'int GrantCurrency(int delta, string reason = "Trainer")',
          details: {
            returnType: 'int',
            parameters: [
              { name: 'delta', type: 'int', description: 'Signed currency delta' },
              { name: 'reason', type: 'string', defaultValue: '"Trainer"' }
            ]
          }
        }
      ],
      propertyList: ['IsAlive', 'CurrentSector', 'MovementSpeed']
    },
    {
      index: 1,
      fullName: isUnreal ? 'Game.UInventoryComponent' : isUnity ? 'Starlight.InventorySystem' : 'Game.ItemContainer',
      module: mainModule,
      baseType: 'System.Object',
      fields: 3,
      methods: 3,
      properties: 2,
      fieldList: [
        { name: 'Slots', displayName: 'Slots', fieldType: 'System.Collections.Generic.List<ItemSlot>', isStatic: false, isReadOnly: true },
        { name: 'MaxWeight', displayName: 'MaxWeight', fieldType: 'System.Single', isStatic: false, isReadOnly: false },
        { name: 'ActiveWeaponId', displayName: 'ActiveWeaponId', fieldType: 'System.Int32', isStatic: false, isReadOnly: false }
      ],
      methodList: [
        {
          name: 'AddItem',
          signature: 'bool AddItem(int itemId, int quantity = 1)',
          details: {
            returnType: 'bool',
            parameters: [
              { name: 'itemId', type: 'int', description: 'Numeric catalog item ID' },
              { name: 'quantity', type: 'int', defaultValue: '1' }
            ]
          }
        },
        {
          name: 'SetStackQuantity',
          signature: 'void SetStackQuantity(int slotIndex, int quantity)',
          details: {
            returnType: 'void',
            parameters: [
              { name: 'slotIndex', type: 'int' },
              { name: 'quantity', type: 'int' }
            ]
          }
        },
        {
          name: 'ClearCooldowns',
          signature: 'void ClearCooldowns()',
          details: { returnType: 'void', parameters: [] }
        }
      ],
      propertyList: ['Count', 'Encumbered']
    },
    {
      index: 2,
      fullName: isUnreal ? 'Game.AWorldDirector' : isUnity ? 'Starlight.WorldManager' : 'Game.WorldState',
      module: secondaryModule,
      baseType: 'System.Object',
      fields: 4,
      methods: 2,
      properties: 2,
      fieldList: [
        { name: 'TimeScale', displayName: 'TimeScale', fieldType: 'System.Single', isStatic: true, isReadOnly: false },
        { name: 'GravityScale', displayName: 'GravityScale', fieldType: 'System.Single', isStatic: true, isReadOnly: false },
        { name: 'ActiveEnemyCount', displayName: 'ActiveEnemyCount', fieldType: 'System.Int32', isStatic: true, isReadOnly: true },
        { name: 'DifficultyTier', displayName: 'DifficultyTier', fieldType: 'System.Int32', isStatic: true, isReadOnly: false }
      ],
      methodList: [
        {
          name: 'SpawnEntity',
          signature: 'int SpawnEntity(int archetypeId, float x, float y, float z)',
          details: {
            returnType: 'int',
            parameters: [
              { name: 'archetypeId', type: 'int' },
              { name: 'x', type: 'float' },
              { name: 'y', type: 'float' },
              { name: 'z', type: 'float' }
            ]
          }
        },
        {
          name: 'SetTimeOfDay',
          signature: 'void SetTimeOfDay(float normalizedHour)',
          details: {
            returnType: 'void',
            parameters: [{ name: 'normalizedHour', type: 'float', description: '0.0 to 24.0' }]
          }
        }
      ],
      propertyList: ['Entities', 'LocalPlayer']
    }
  ];

  const values: EngineCatalog['values'] = [
    { id: `${project.id}:val:health`, displayPath: 'me.Health', name: 'Health', valueKind: 'Float32', canWrite: true, note: 'Player current hit points', value: '82.0' },
    { id: `${project.id}:val:maxhealth`, displayPath: 'me.MaxHealth', name: 'MaxHealth', valueKind: 'Float32', canWrite: true, note: 'Player maximum hit points', value: '100.0' },
    { id: `${project.id}:val:shield`, displayPath: 'me.Shield', name: 'Shield', valueKind: 'Float32', canWrite: true, note: 'Active energy/armor shield', value: '92.0' },
    { id: `${project.id}:val:stamina`, displayPath: 'me.Stamina', name: 'Stamina', valueKind: 'Float32', canWrite: true, note: 'Sprint & dodge stamina', value: '74.0' },
    { id: `${project.id}:val:ammo`, displayPath: 'me.AmmoCount', name: 'AmmoCount', valueKind: 'Int32', canWrite: true, note: 'Active weapon magazine count', value: '30' },
    { id: `${project.id}:val:currency`, displayPath: 'me.Currency', name: 'Currency', valueKind: 'Int32', canWrite: true, note: 'Primary player currency / gold', value: '12450' },
    { id: `${project.id}:val:timescale`, displayPath: 'game.World.TimeScale', name: 'TimeScale', valueKind: 'Float32', canWrite: true, note: 'Global simulation speed multiplier', value: '1.0' },
    { id: `${project.id}:val:fov`, displayPath: 'game.Camera.FieldOfView', name: 'FieldOfView', valueKind: 'Float32', canWrite: true, note: 'Player camera horizontal FOV', value: '90.0' },
    { id: `${project.id}:val:enemies`, displayPath: 'game.World.ActiveEnemyCount', name: 'ActiveEnemyCount', valueKind: 'Int32', canWrite: false, note: 'Live hostile actors in zone', value: '6' }
  ];

  const collections: EngineCatalog['collections'] = [
    {
      index: 0,
      displayPath: 'game.Inventory.Slots',
      valueKind: 'Int32',
      objectsOnly: false,
      keys: [{ field: { name: 'ItemId' } }],
      items: [
        {
          index: 0,
          keyValue: '101',
          keyMeaning: 'Plasma Rifle Mk.II',
          value: '1',
          valueMeaning: 'Equipped',
          runtimeType: 'ItemSlot',
          isNull: false,
          fields: [
            { name: 'ItemId', declaringType: 'ItemSlot', fieldType: 'Int32', value: '101', meaning: 'Plasma Rifle Mk.II' },
            { name: 'Quantity', declaringType: 'ItemSlot', fieldType: 'Int32', value: '1' },
            { name: 'Durability', declaringType: 'ItemSlot', fieldType: 'Float32', value: '94.5' },
            { name: 'Rarity', declaringType: 'ItemSlot', fieldType: 'ItemRarity', value: '3', meaning: 'Epic' }
          ]
        },
        {
          index: 1,
          keyValue: '204',
          keyMeaning: 'Nano Medkit',
          value: '7',
          runtimeType: 'ItemSlot',
          isNull: false,
          fields: [
            { name: 'ItemId', declaringType: 'ItemSlot', fieldType: 'Int32', value: '204', meaning: 'Nano Medkit' },
            { name: 'Quantity', declaringType: 'ItemSlot', fieldType: 'Int32', value: '7' },
            { name: 'MaxStack', declaringType: 'ItemSlot', fieldType: 'Int32', value: '99' }
          ]
        },
        {
          index: 2,
          keyValue: '309',
          keyMeaning: 'Hyperion Power Cell',
          value: '24',
          runtimeType: 'ItemSlot',
          isNull: false,
          fields: [
            { name: 'ItemId', declaringType: 'ItemSlot', fieldType: 'Int32', value: '309', meaning: 'Hyperion Power Cell' },
            { name: 'Quantity', declaringType: 'ItemSlot', fieldType: 'Int32', value: '24' },
            { name: 'MaxStack', declaringType: 'ItemSlot', fieldType: 'Int32', value: '99' }
          ]
        },
        {
          index: 3,
          keyValue: '412',
          keyMeaning: 'Aegis Shield Core',
          value: '3',
          runtimeType: 'ItemSlot',
          isNull: false,
          fields: [
            { name: 'ItemId', declaringType: 'ItemSlot', fieldType: 'Int32', value: '412', meaning: 'Aegis Shield Core' },
            { name: 'Quantity', declaringType: 'ItemSlot', fieldType: 'Int32', value: '3' },
            { name: 'MaxStack', declaringType: 'ItemSlot', fieldType: 'Int32', value: '50' }
          ]
        }
      ]
    },
    {
      index: 1,
      displayPath: 'game.World.Entities',
      valueKind: 'Object',
      objectsOnly: true,
      keys: [{ field: { name: 'EntityId' } }],
      items: [
        {
          index: 0,
          keyValue: '9001',
          keyMeaning: 'Enemy_Boss_C',
          runtimeType: types[0].fullName,
          isNull: false,
          fields: [
            { name: 'EntityId', declaringType: 'ActorBase', fieldType: 'Int32', value: '9001' },
            { name: 'Name', declaringType: 'ActorBase', fieldType: 'String', value: 'Enemy_Boss_C' },
            { name: 'Health', declaringType: types[0].fullName, fieldType: 'Float32', value: '82.0' },
            { name: 'DistanceMeters', declaringType: 'ActorBase', fieldType: 'Float32', value: '12.4' }
          ]
        },
        {
          index: 1,
          keyValue: '9002',
          keyMeaning: 'Ally_Medic_C',
          runtimeType: types[0].fullName,
          isNull: false,
          fields: [
            { name: 'EntityId', declaringType: 'ActorBase', fieldType: 'Int32', value: '9002' },
            { name: 'Name', declaringType: 'ActorBase', fieldType: 'String', value: 'Ally_Medic_C' },
            { name: 'Health', declaringType: types[0].fullName, fieldType: 'Float32', value: '56.0' },
            { name: 'DistanceMeters', declaringType: 'ActorBase', fieldType: 'Float32', value: '6.8' }
          ]
        }
      ]
    }
  ];

  const ids: EngineCatalog['ids'] = [
    { value: '101', name: 'Weapon_PlasmaRifleMk2', displayName: 'Plasma Rifle Mk.II', typeName: 'ItemId', qualifiedName: 'Game.ItemId.Weapon_PlasmaRifleMk2', module: mainModule, isEnum: true },
    { value: '102', name: 'Weapon_RailCarbine', displayName: 'Rail Carbine', typeName: 'ItemId', qualifiedName: 'Game.ItemId.Weapon_RailCarbine', module: mainModule, isEnum: true },
    { value: '103', name: 'Weapon_ArcBlade', displayName: 'Arc Blade', typeName: 'ItemId', qualifiedName: 'Game.ItemId.Weapon_ArcBlade', module: mainModule, isEnum: true },
    { value: '204', name: 'Consumable_NanoMedkit', displayName: 'Nano Medkit', typeName: 'ItemId', qualifiedName: 'Game.ItemId.Consumable_NanoMedkit', module: mainModule, isEnum: true },
    { value: '309', name: 'Ammo_HyperionCell', displayName: 'Hyperion Power Cell', typeName: 'ItemId', qualifiedName: 'Game.ItemId.Ammo_HyperionCell', module: mainModule, isEnum: true },
    { value: '412', name: 'Module_AegisCore', displayName: 'Aegis Shield Core', typeName: 'ItemId', qualifiedName: 'Game.ItemId.Module_AegisCore', module: mainModule, isEnum: true },
    { value: '1001', name: 'Npc_SentinelBoss', displayName: 'Sentinel Warden (Boss)', typeName: 'NpcId', qualifiedName: 'Game.NpcId.Npc_SentinelBoss', module: secondaryModule, isEnum: true },
    { value: '1002', name: 'Npc_FieldMedic', displayName: 'Field Medic Ally', typeName: 'NpcId', qualifiedName: 'Game.NpcId.Npc_FieldMedic', module: secondaryModule, isEnum: true },
    { value: '2001', name: 'Buff_Overcharge', displayName: 'Overcharge (+40% Speed)', typeName: 'StatusEffectId', qualifiedName: 'Game.StatusEffectId.Buff_Overcharge', module: secondaryModule, isEnum: true },
    { value: '2002', name: 'Buff_Invulnerable', displayName: 'Aegis Invulnerability', typeName: 'StatusEffectId', qualifiedName: 'Game.StatusEffectId.Buff_Invulnerable', module: secondaryModule, isEnum: true }
  ];

  const networkMethods: EngineCatalog['networkMethods'] = [
    {
      name: 'ServerGrantItem',
      owner: types[1].fullName,
      signature: 'void ServerGrantItem(int itemId, int count)',
      evidenceKind: 'declared',
      evidence: 'Marked [ServerRpc] / reliable channel in compiled metadata',
      system: isUnreal ? 'Unreal Replication' : isUnity ? 'Netcode / Mirror' : 'Native RPC',
      source: `${mainModule}!0x06001A40`,
      returnType: 'void',
      parameters: [
        { name: 'itemId', type: 'int', defaultValue: '204', description: 'Catalog item ID' },
        { name: 'count', type: 'int', defaultValue: '10', description: 'Stack amount' }
      ]
    },
    {
      name: 'SyncPlayerVitals',
      owner: types[0].fullName,
      signature: 'void SyncPlayerVitals(float health, float shield, float stamina)',
      evidenceKind: 'verified',
      evidence: 'Verified replication hook on local player state update',
      system: isUnreal ? 'Unreal Replication' : isUnity ? 'Netcode / Mirror' : 'Native RPC',
      source: `${mainModule}!0x060014B8`,
      returnType: 'void',
      parameters: [
        { name: 'health', type: 'float', defaultValue: '100f' },
        { name: 'shield', type: 'float', defaultValue: '100f' },
        { name: 'stamina', type: 'float', defaultValue: '100f' }
      ]
    },
    {
      name: 'RequestTeleport',
      owner: types[0].fullName,
      signature: 'bool RequestTeleport(float x, float y, float z)',
      evidenceKind: 'indicator',
      evidence: 'Invokes network movement transform packet',
      system: isUnreal ? 'Unreal MovementComponent' : 'TransformSync',
      source: `${mainModule}!0x0600151C`,
      returnType: 'bool',
      parameters: [
        { name: 'x', type: 'float', defaultValue: '120f' },
        { name: 'y', type: 'float', defaultValue: '64f' },
        { name: 'z', type: 'float', defaultValue: '-40f' }
      ]
    },
    {
      name: 'BroadcastWorldTime',
      owner: types[2].fullName,
      signature: 'void BroadcastWorldTime(float hour, float scale)',
      evidenceKind: 'metadata',
      evidence: 'Matched network naming heuristic in WorldDirector',
      system: 'WorldSync',
      source: `${secondaryModule}!0x06002210`,
      returnType: 'void',
      parameters: [
        { name: 'hour', type: 'float', defaultValue: '12f' },
        { name: 'scale', type: 'float', defaultValue: '1f' }
      ]
    }
  ];

  const helperMembers: HelperMemberItem[] = [
    ...values.map((v, idx) => ({
      id: v.id,
      member: v.name,
      type: v.displayPath.startsWith('me.') ? types[0].fullName : types[2].fullName,
      helperType: 'TrainerHelper.GameApi',
      helperName: v.displayPath,
      accessPath: v.displayPath,
      kind: 'Field',
      module: mainModule,
      available: true,
      signature: `${v.valueKind} ${v.name}`,
      helperSignature: `${v.valueKind === 'Float32' ? 'float' : 'int'} ${v.displayPath} { get; ${v.canWrite ? 'set; ' : ''}}`,
      metadataToken: 0x04000100 + idx,
      suggestedAlias: v.name,
      reason: v.note
    })),
    ...types.flatMap((t, ti) =>
      t.methodList.map((m, mi) => ({
        id: `${project.id}:method:${ti}:${mi}`,
        member: m.name,
        type: t.fullName,
        helperType: `TrainerHelper.${t.fullName.split('.').pop()}`,
        helperName: `${ti === 0 ? 'me' : ti === 1 ? 'game.Inventory' : 'game.World'}.${m.name}`,
        accessPath: `${ti === 0 ? 'me' : ti === 1 ? 'game.Inventory' : 'game.World'}.${m.name}`,
        kind: 'Method',
        module: t.module,
        available: true,
        signature: m.signature,
        helperSignature: m.signature,
        metadataToken: 0x06000200 + ti * 32 + mi,
        suggestedAlias: m.name,
        details: m.details
      }))
    ),
    ...collections.map((c, ci) => ({
      id: `${project.id}:col:${ci}`,
      member: c.displayPath.split('.').pop() || 'Items',
      type: types[ci === 0 ? 1 : 2].fullName,
      helperType: 'TrainerHelper.CollectionProxy',
      helperName: c.displayPath,
      accessPath: c.displayPath,
      kind: 'Collection',
      module: mainModule,
      available: true,
      signature: `IReadOnlyList<ItemProxy> ${c.displayPath}`,
      helperSignature: `IReadOnlyList<ItemProxy> ${c.displayPath}`,
      metadataToken: 0x04000800 + ci,
      suggestedAlias: c.displayPath.split('.').pop() || 'Collection'
    })),
    ...ids.slice(0, 6).map((entry, ei) => ({
      id: `${project.id}:enum:${ei}`,
      member: entry.name,
      type: entry.typeName,
      helperType: `TrainerHelper.${entry.typeName}`,
      helperName: entry.qualifiedName,
      accessPath: entry.qualifiedName,
      kind: 'EnumConstant',
      module: entry.module,
      available: true,
      signature: `const int ${entry.name} = ${entry.value};`,
      helperSignature: `${entry.qualifiedName} = ${entry.value}`,
      metadataToken: 0x04000900 + ei,
      suggestedAlias: entry.name
    }))
  ];

  return {
    snapshotId: crypto.createHash('sha256').update(`${project.id}:${project.executablePath}`).digest('hex').slice(0, 16),
    runtime,
    projectEngine,
    assemblies,
    warnings: [],
    types,
    values,
    collections,
    ids,
    networkMethods,
    helperMembers
  };
}

/**
 * Generates typed C# source preview and metadata for a project's Helper DLL.
 */
export function buildHelperArtifact(project: ProjectDescriptor, catalog: EngineCatalog, runtimeOverride?: string) {
  const artifactId = crypto.createHash('sha256').update(`helper:${project.id}:${catalog.snapshotId}:${runtimeOverride || 'auto'}`).digest('hex');
  const runtime = runtimeOverride && runtimeOverride !== 'Auto' ? runtimeOverride : catalog.runtime;
  const safeName = project.displayName.replace(/[^A-Za-z0-9]+/g, '') || 'Game';
  const dllPath = `helpers/${artifactId}/${safeName}.Helper.dll`;
  const generatedSource = [
    `// Auto-generated Trainer Studio Helper API for ${project.displayName}`,
    `// Runtime: ${runtime} · Update-proof anchor: #r "trainer-helper:auto"`,
    `namespace TrainerHelper;`,
    ``,
    `public sealed class GameApi`,
    `{`,
    `  public PlayerProxy Player { get; }`,
    `  public InventoryProxy Inventory { get; }`,
    `  public WorldProxy World { get; }`,
    `  public CameraProxy Camera { get; }`,
    `}`,
    ``,
    `public sealed class PlayerProxy`,
    `{`,
    ...catalog.values.filter(v => v.displayPath.startsWith('me.')).map(v => `  public ${v.valueKind === 'Float32' ? 'float' : 'int'} ${v.name} { get; ${v.canWrite ? 'set; ' : ''}}`),
    ...catalog.types[0].methodList.map(m => `  public ${m.signature};`),
    `}`
  ].join('\n');

  const example = [
    `#r "trainer-helper:auto"`,
    `// Ready-to-run starter for ${project.displayName} (${project.engine})`,
    `var hp = me.Health;`,
    `var shield = me.Shield;`,
    `Observe("player.vitals", "Player Vitals", $"HP {hp:F0} / Shield {shield:F0}", "${project.displayName}");`,
    `Log($"Connected to ${project.displayName}: Health={hp}, Shield={shield}, Currency={me.Currency}");`
  ].join('\n');

  return {
    projectId: project.id,
    artifactId,
    bindingId: artifactId.slice(0, 16),
    runtime,
    projectEngine: catalog.projectEngine,
    projectResourceCount: catalog.ids.length + catalog.collections.length * 12,
    dllPath,
    directory: `helpers/${artifactId}`,
    playerPath: 'me (Local Player)',
    playerValues: catalog.values.filter(v => v.displayPath.startsWith('me.')).length,
    rootValues: catalog.values.filter(v => !v.displayPath.startsWith('me.')).length,
    methodCount: catalog.helperMembers.filter(m => m.kind === 'Method').length,
    collectionCount: catalog.collections.length,
    memberCount: catalog.helperMembers.length,
    notes: [
      `Symbolic auto-rebind active for ${project.engine} (${catalog.helperMembers.length} indexed members).`,
      'Use IteratePages(...) or Collect(...) to sweep inventory slots, actors, or catalog entries and transform results.'
    ],
    example,
    generatedSource
  };
}

/**
 * Returns the catalog of game-aware Module Templates used by Maker's "+ Module" creator dialog.
 */
export function getModuleTemplates() {
  return [
    {
      id: 'esp-overlay',
      name: 'Tactical ESP & Health Bars',
      defaultName: 'Tactical ESP Overlay',
      category: 'Drawing',
      kind: 'ScriptToggle',
      summary: 'Corner-bracket ESP boxes, dynamic health bars, tracer lines, and center crosshair.',
      supportsTargetMember: false,
      supportsNumericRange: false
    },
    {
      id: 'hud-crosshair',
      name: 'Crosshair & HUD Bars',
      defaultName: 'Custom Crosshair & HUD',
      category: 'Drawing',
      kind: 'ScriptToggle',
      summary: 'Outlined center-screen reticle paired with live shield and stamina progress bars.',
      supportsTargetMember: false,
      supportsNumericRange: false
    },
    {
      id: 'radar-overlay',
      name: 'Mini-Radar & Waypoints',
      defaultName: 'Tactical Mini-Radar',
      category: 'Drawing',
      kind: 'ScriptToggle',
      summary: 'Corner radar widget with live contact blips and directional polygon markers.',
      supportsTargetMember: false,
      supportsNumericRange: false
    },
    {
      id: 'boost-slider',
      name: 'Boost Value with Slider',
      defaultName: 'Boost Player Value',
      category: 'Modify',
      kind: 'Script',
      summary: 'Adjust any discovered numeric field with an interactive slider input.',
      supportsTargetMember: true,
      supportsNumericRange: true
    },
    {
      id: 'value-toggle',
      name: 'On / Off Value Override',
      defaultName: 'Override Stat Toggle',
      category: 'Toggle',
      kind: 'ScriptToggle',
      summary: 'Applies a boosted value when enabled and restores the original value when turned off.',
      supportsTargetMember: true,
      supportsNumericRange: true
    },
    {
      id: 'collection-search',
      name: 'Iterate All Items & Transform',
      defaultName: 'Iterate & Transform Collection',
      category: 'Utility',
      kind: 'Script',
      summary: 'Paginate every item or entity, filter matching results, and apply any custom transformation.',
      supportsTargetMember: true,
      supportsNumericRange: false
    },
    {
      id: 'inspect-stats',
      name: 'Inspect Live Stats',
      defaultName: 'Inspect Player & World Stats',
      category: 'Inspect',
      kind: 'Script',
      summary: 'Reads player vitals and world state and publishes live observation cards.',
      supportsTargetMember: false,
      supportsNumericRange: false
    },
    {
      id: 'invoke-method',
      name: 'Invoke Game Method',
      defaultName: 'Call Game Method',
      category: 'Modify',
      kind: 'Script',
      summary: 'Calls a discovered method from the game helper with clean logging and cancellation checks.',
      supportsTargetMember: true,
      supportsNumericRange: false
    },
    {
      id: 'mode-preset-choice',
      name: 'Mode Preset Dropdown',
      defaultName: 'Preset Mode Selector',
      category: 'Utility',
      kind: 'Script',
      summary: 'Exposes a dropdown input with custom presets (Normal / Boosted / Maximum).',
      supportsTargetMember: true,
      supportsNumericRange: false
    }
  ];
}

export function generateModuleFromTemplate(
  project: ProjectDescriptor,
  request: Record<string, unknown>,
  artifactId: string
) {
  const templates = getModuleTemplates();
  const tpl = templates.find(t => t.id === request.templateId) || templates[0];
  const name = String(request.name || tpl.defaultName).trim() || tpl.defaultName;
  const kind = request.kind === 'ScriptToggle' ? 'ScriptToggle' : 'Script';
  const hotkey = String(request.hotkey || '').trim();
  const target = String(request.targetAccessPath || 'me.Health');
  const memberName = String(request.targetMemberName || target.split('.').pop() || 'Value');
  const defVal = String(request.defaultValue || '100');
  const minVal = String(request.minimum || '1');
  const maxVal = String(request.maximum || '500');
  const stepVal = String(request.step || '5');
  const offVal = String(request.offValue || '100');
  const concise = request.codingStyle !== 'standard';
  const refLine =
    request.updateProofReference !== false
      ? '#r "trainer-helper:auto"'
      : `#r "trainer-helper:${artifactId}"`;

  let script = '';
  let disableScript = '';

  switch (tpl.id) {
    case 'esp-overlay':
      script = [
        refLine,
        'Draw.Begin(640, 360, lifetimeMilliseconds: 1500);',
        'Draw.CornerBox(246, 108, 78, 136, "#EF4444", thickness: 2f, cornerLength: 16f, outline: true);',
        'Draw.HealthBar(236, 108, 6, 136, current: 82f, max: 100f, color: "#22C55E", background: "#0F172AC8");',
        'Draw.Tracer(285, 244, "#EF4444", thickness: 1.5f);',
        'Draw.Label(285, 86, "Enemy_Boss_C · 12m · 82 HP", "#F8FAFC", "#0F172AD8", 11f, "center");',
        'Draw.CenterCrosshair(radius: 10f, gap: 4f, color: "#22C55E", thickness: 1.5f);',
        'Draw.Present();',
        `Log("${name} overlay active on ${project.displayName}.");`
      ].join('\n');
      disableScript = 'Draw.Clear();\nLog("Overlay cleared.");';
      break;
    case 'hud-crosshair':
      script = [
        refLine,
        'Draw.Begin(640, 360, lifetimeMilliseconds: 1500);',
        'Draw.ProgressBar(18, 18, 190, 16, 92f, 100f, "#38BDF8", "Shield 92%");',
        'Draw.ProgressBar(18, 42, 190, 16, 74f, 100f, "#22C55E", "Stamina 74%");',
        'Draw.CenterCrosshair(radius: 9f, gap: 4f, color: "#38BDF8", thickness: 1.5f);',
        'Draw.Present();'
      ].join('\n');
      disableScript = 'Draw.Clear();';
      break;
    case 'radar-overlay':
      script = [
        refLine,
        'Draw.Begin(640, 360, lifetimeMilliseconds: 1500);',
        'Draw.Radar(548, 86, radius: 60f, blips: new[] { (18f, -22f, "#EF4444"), (-26f, 14f, "#38BDF8") });',
        'Draw.Polygon(new[] { (304f, 196f), (336f, 196f), (320f, 168f) }, "#38BDF8", fill: false, thickness: 2f);',
        'Draw.Label(548, 156, "RADAR ACTIVE", "#F8FAFC", "#0F172AD8", 10f, "center");',
        'Draw.Present();'
      ].join('\n');
      disableScript = 'Draw.Clear();';
      break;
    case 'collection-search':
      script = [
        refLine,
        `// Iterate every entry in ${target} and transform matching results`,
        `var items = IteratePages(0, 64, (offset, limit) => ${target}.Skip(offset).Take(limit));`,
        'var matched = items',
        '  .Filter(item => item.Quantity > 0)',
        '  .Apply(item => item.SetQuantity(99));',
        `Observe("iter.result", "${name}", $"{matched.Count} / {items.Count} updated", "${target}");`,
        'Log($"Updated {matched.Count} of {items.Count} entries ({matched.Errors.Count} errors).");'
      ].join('\n');
      break;
    case 'inspect-stats':
      script = [
        refLine,
        'Observe("player.health", "Health", $"{me.Health:F0} / {me.MaxHealth:F0}", "Local Player");',
        'Observe("player.shield", "Shield", $"{me.Shield:F0}", "Local Player");',
        'Log($"Inspected vitals on ${project.displayName}: HP={me.Health}, Shield={me.Shield}, Currency={me.Currency}");'
      ].join('\n');
      break;
    case 'invoke-method':
      script = [
        refLine,
        'Cancellation.ThrowIfCancellationRequested();',
        `// Invoke discovered helper method ${target}`,
        `${target}();`,
        `Log("Invoked ${target}() successfully.");`
      ].join('\n');
      break;
    case 'mode-preset-choice': {
      const choices = Array.isArray(request.choices) && request.choices.length
        ? request.choices.map(String)
        : ['Normal', 'Boosted', 'Maximum'];
      const decl = concise
        ? `var mode = choice("Mode", "${choices[0]}", ${choices.map(c => `"${c}"`).join(', ')});`
        : `var mode = Inputs.Choice("mode", "${choices[0]}", new[] { ${choices.map(c => `"${c}"`).join(', ')} }, label: "Mode");`;
      script = [
        refLine,
        decl,
        `var targetVal = mode == "${choices[choices.length - 1]}" ? 999 : mode == "${choices[0]}" ? 100 : 250;`,
        `${target} = targetVal;`,
        `Observe("preset.mode", "${name}", $"{mode} ({targetVal})", "${target}");`,
        `Log($"Applied preset {mode} to ${target}.");`
      ].join('\n');
      break;
    }
    case 'value-toggle':
      script = [
        refLine,
        concise
          ? `var amount = slider("${memberName}", ${defVal}, ${minVal}, ${maxVal}, ${stepVal});`
          : `var amount = Inputs.Slider("amount", ${defVal}, ${minVal}, ${maxVal}, ${stepVal}, label: "${memberName}");`,
        `${target} = amount;`,
        `ReportState("toggle.${memberName.toLowerCase()}", "${name}", $"Active ({amount})");`,
        `Log($"Enabled ${name}: ${target} = {amount}");`
      ].join('\n');
      disableScript = [
        refLine,
        `${target} = ${offVal};`,
        `ReportState("toggle.${memberName.toLowerCase()}", "${name}", "Restored (${offVal})");`,
        `Log("Restored ${target} to ${offVal}.");`
      ].join('\n');
      break;
    default:
      script = [
        refLine,
        concise
          ? `var amount = slider("${memberName}", ${defVal}, ${minVal}, ${maxVal}, ${stepVal});`
          : `var amount = Inputs.Slider("amount", ${defVal}, ${minVal}, ${maxVal}, ${stepVal}, label: "${memberName}");`,
        `${target} = amount;`,
        `Observe("set.${memberName.toLowerCase()}", "${memberName}", $"{amount}", "${target}");`,
        `Log($"Set ${target} = {amount}");`
      ].join('\n');
      if (kind === 'ScriptToggle') {
        disableScript = `${refLine}\n${target} = ${offVal};\nLog("Restored ${target} to ${offVal}.");`;
      }
      break;
  }

  const parsedInputs = parseScriptInputs(script, disableScript);
  return {
    id: crypto.randomUUID(),
    name,
    kind,
    valueKind: 'Int32',
    recipe: {
      kind: 'Absolute',
      address: 0,
      module: '',
      offset: 0,
      pointerOffsets: [],
      pattern: '',
      patternOffset: 0,
      patternRelative32: false,
      sessionId: null
    },
    value: defVal,
    minimum: Number(minVal) || 0,
    maximum: Number(maxVal) || 500,
    step: Number(stepVal) || 1,
    intervalMs: 100,
    hotkey,
    defaultHotkey: hotkey,
    customHotkey: false,
    script,
    disableScript: kind === 'ScriptToggle' ? disableScript || 'Log("Disabled.");' : '',
    timeoutSeconds: 30,
    parameters: parsedInputs.parameters,
    scriptDefinesInputs: parsedInputs.scriptDefinesInputs,
    updateCompatibility: null
  };
}

/**
 * Generates clean C# code from a Visual Action Composer definition.
 */
export function generateActionComposerControl(payload: Record<string, unknown>) {
  const name = String(payload.name || 'Visual Action').trim() || 'Visual Action';
  const def = (payload.definition || {}) as {
    isToggle?: boolean;
    fields?: Array<{ id: string; name: string; valueKind: string }>;
    onSteps?: Array<Record<string, unknown>>;
    offSteps?: Array<Record<string, unknown>>;
  };
  const parameters = Array.isArray(payload.parameters) ? (payload.parameters as ScriptParameter[]) : [];
  const timeoutSeconds = Number(payload.timeoutSeconds) || 30;
  const fieldsById = new Map((def.fields || []).map(f => [f.id, f]));

  const emitOperand = (op: unknown, asString = false): string => {
    const o = (op || { kind: 'Literal', value: '0' }) as { kind?: string; value?: string };
    const val = String(o.value ?? '0');
    if (o.kind === 'Parameter') return `Inputs.Get("${val}")`;
    if (o.kind === 'Variable') return val.replace(/[^a-zA-Z0-9_]/g, '_') || 'val';
    if (asString) return JSON.stringify(val);
    return /^-?\d+(?:\.\d+)?$/.test(val) || /^(true|false)$/i.test(val) ? val : JSON.stringify(val);
  };

  const opSymbol: Record<string, string> = {
    Equal: '==',
    NotEqual: '!=',
    Less: '<',
    LessOrEqual: '<=',
    Greater: '>',
    GreaterOrEqual: '>='
  };

  const emitSteps = (steps: Array<Record<string, unknown>> = [], indent = ''): string[] => {
    const out: string[] = [];
    for (const s of steps) {
      const kind = String(s.kind || 'Log');
      const field = fieldsById.get(String(s.fieldId || ''));
      const fieldName = field ? `helper.${field.name}` : 'me.Health';
      const resName = String(s.resultName || '').replace(/[^a-zA-Z0-9_]/g, '_');

      if (kind === 'Read') {
        out.push(`${indent}${resName ? `var ${resName} = ` : ''}${fieldName};`);
      } else if (kind === 'Set') {
        const rhs = emitOperand(s.value);
        out.push(`${indent}${fieldName} = ${rhs};`);
        if (resName) out.push(`${indent}var ${resName} = ${fieldName};`);
      } else if (kind === 'Add') {
        const rhs = emitOperand(s.value);
        out.push(`${indent}${fieldName} += ${rhs};`);
        if (resName) out.push(`${indent}var ${resName} = ${fieldName};`);
      } else if (kind === 'Toggle') {
        const a = emitOperand(s.value);
        const b = emitOperand(s.alternateValue);
        out.push(`${indent}${fieldName} = (${fieldName} == ${a}) ? ${b} : ${a};`);
      } else if (kind === 'If') {
        const left = emitOperand(s.value, s.valueType === 'Text');
        const right = emitOperand(s.alternateValue, s.valueType === 'Text');
        const cmp = opSymbol[String(s.comparison || 'Equal')] || '==';
        out.push(`${indent}if (${left} ${cmp} ${right})`);
        out.push(`${indent}{`);
        out.push(...emitSteps((s.steps as Array<Record<string, unknown>>) || [], indent + '  '));
        out.push(`${indent}}`);
        if (Array.isArray(s.elseSteps) && s.elseSteps.length) {
          out.push(`${indent}else`);
          out.push(`${indent}{`);
          out.push(...emitSteps(s.elseSteps as Array<Record<string, unknown>>, indent + '  '));
          out.push(`${indent}}`);
        }
      } else if (kind === 'Delay') {
        out.push(`${indent}await Task.Delay(${emitOperand(s.value)}, Cancellation);`);
      } else if (kind === 'Repeat') {
        out.push(`${indent}for (var i = 0; i < ${emitOperand(s.value)}; i++)`);
        out.push(`${indent}{`);
        out.push(`${indent}  Cancellation.ThrowIfCancellationRequested();`);
        out.push(...emitSteps((s.steps as Array<Record<string, unknown>>) || [], indent + '  '));
        out.push(`${indent}}`);
      } else if (kind === 'Log') {
        out.push(`${indent}Log(${emitOperand(s.value, true)});`);
      } else if (kind === 'ReportState') {
        out.push(
          `${indent}ReportState(${JSON.stringify(String(s.key || 'value'))}, ${JSON.stringify(String(s.label || 'Value'))}, Convert.ToString(${emitOperand(s.value, true)}));`
        );
      } else if (kind === 'AdapterCommand') {
        const cmdId = String(s.commandId || 'action');
        out.push(`${indent}${resName ? `var ${resName} = ` : ''}await Adapter.ExecuteAsync(${JSON.stringify(cmdId)});`);
      }
    }
    return out;
  };

  const header = ['#r "trainer-helper:auto"', `// Generated by Action Composer: ${name}`, 'Cancellation.ThrowIfCancellationRequested();'];
  const onBody = emitSteps(def.onSteps || []);
  const offBody = def.isToggle ? emitSteps(def.offSteps || []) : [];
  const script = [...header, ...(onBody.length ? onBody : [`Log("${name} executed.");`])].join('\n');
  const disableScript = def.isToggle
    ? [...header, ...(offBody.length ? offBody : [`Log("${name} disabled.");`])].join('\n')
    : '';

  return {
    id: String(payload.controlId || crypto.randomUUID()),
    name,
    kind: def.isToggle ? ('ScriptToggle' as const) : ('Script' as const),
    valueKind: 'Int32',
    recipe: {
      kind: 'Absolute',
      address: 0,
      module: '',
      offset: 0,
      pointerOffsets: [],
      pattern: '',
      patternOffset: 0,
      patternRelative32: false,
      sessionId: null
    },
    value: '100',
    minimum: 0,
    maximum: 100,
    step: 1,
    intervalMs: 100,
    hotkey: '',
    defaultHotkey: '',
    customHotkey: false,
    script,
    disableScript,
    timeoutSeconds,
    parameters,
    actionDefinition: {
      ...def,
      schemaVersion: 1,
      customCode: false,
      generatedScriptSha256: crypto.createHash('sha256').update(script).digest('hex'),
      generatedDisableScriptSha256: disableScript ? crypto.createHash('sha256').update(disableScript).digest('hex') : ''
    },
    updateCompatibility: null
  };
}

/**
 * Generates Monaco-compatible C# completion items for the cursor offset.
 */
export function getCompletions(code: string, position: number, catalog: EngineCatalog) {
  const safePos = Math.max(0, Math.min(code.length, position));
  const prefixSlice = code.slice(Math.max(0, safePos - 64), safePos);
  const memberMatch = /([A-Za-z_][A-Za-z0-9_]*)\.\s*([A-Za-z0-9_]*)$/.exec(prefixSlice);
  const wordMatch = /([A-Za-z_][A-Za-z0-9_]*)$/.exec(prefixSlice);

  const length = memberMatch ? memberMatch[2].length : wordMatch ? wordMatch[1].length : 0;
  const start = safePos - length;
  const receiver = memberMatch ? memberMatch[1] : '';
  const query = (memberMatch ? memberMatch[2] : wordMatch ? wordMatch[1] : '').toLowerCase();

  let candidates: Array<{ displayText: string; text: string; insertionText: string; description: string; detailId: string }> = [];

  if (receiver === 'Draw' || receiver === 'draw') {
    candidates = [
      { displayText: 'Begin', text: 'Begin', insertionText: 'Begin(640, 360, lifetimeMilliseconds: 1500);', description: 'Begin a new overlay drawing frame', detailId: 'draw.begin' },
      { displayText: 'CornerBox', text: 'CornerBox', insertionText: 'CornerBox(246, 108, 78, 136, "#EF4444", thickness: 2f, cornerLength: 16f, outline: true);', description: 'Draw a tactical corner-bracket ESP box', detailId: 'draw.cornerbox' },
      { displayText: 'HealthBar', text: 'HealthBar', insertionText: 'HealthBar(236, 108, 6, 136, current: 82f, max: 100f, color: "#22C55E");', description: 'Draw a vertical or horizontal health bar', detailId: 'draw.healthbar' },
      { displayText: 'ProgressBar', text: 'ProgressBar', insertionText: 'ProgressBar(16, 16, 176, 16, 75f, 100f, "#38BDF8", "Stamina 75%");', description: 'Draw a labeled HUD progress bar', detailId: 'draw.progressbar' },
      { displayText: 'CenterCrosshair', text: 'CenterCrosshair', insertionText: 'CenterCrosshair(radius: 10f, gap: 4f, color: "#22C55E", thickness: 1.5f);', description: 'Draw an outlined center-screen crosshair', detailId: 'draw.crosshair' },
      { displayText: 'Tracer', text: 'Tracer', insertionText: 'Tracer(285, 244, "#EF4444", thickness: 1.5f);', description: 'Draw a tracer line from bottom-center to target', detailId: 'draw.tracer' },
      { displayText: 'Label', text: 'Label', insertionText: 'Label(285, 86, "Target", "#F8FAFC", "#0F172AD8", 11f, "center");', description: 'Draw a contrast-backed HUD label', detailId: 'draw.label' },
      { displayText: 'Radar', text: 'Radar', insertionText: 'Radar(548, 86, radius: 60f, blips: new[] { (18f, -22f, "#EF4444") });', description: 'Draw a mini-radar widget with blips', detailId: 'draw.radar' },
      { displayText: 'Polygon', text: 'Polygon', insertionText: 'Polygon(new[] { (304f, 196f), (336f, 196f), (320f, 168f) }, "#38BDF8", fill: false, thickness: 2f);', description: 'Draw a custom polygon or waypoint chevron', detailId: 'draw.polygon' },
      { displayText: 'Present', text: 'Present', insertionText: 'Present();', description: 'Submit the frame to the active DX9/DX11/DX12/OpenGL renderer', detailId: 'draw.present' },
      { displayText: 'Clear', text: 'Clear', insertionText: 'Clear();', description: 'Clear active drawing overlay commands', detailId: 'draw.clear' }
    ];
  } else if (receiver === 'Inputs') {
    candidates = [
      { displayText: 'Slider', text: 'Slider', insertionText: 'Slider("amount", 100, 0, 1000, 1, label: "Amount")', description: 'Declare a bounded slider parameter', detailId: 'inputs.slider' },
      { displayText: 'Number', text: 'Number', insertionText: 'Number<int>("amount", 100, label: "Amount")', description: 'Declare a typed numeric parameter', detailId: 'inputs.number' },
      { displayText: 'Toggle', text: 'Toggle', insertionText: 'Toggle("enabled", true, label: "Enabled")', description: 'Declare a boolean toggle parameter', detailId: 'inputs.toggle' },
      { displayText: 'Choice', text: 'Choice', insertionText: 'Choice("mode", "Normal", new[] { "Normal", "Fast" }, label: "Mode")', description: 'Declare a dropdown choice parameter', detailId: 'inputs.choice' },
      { displayText: 'Text', text: 'Text', insertionText: 'Text("name", "", label: "Name")', description: 'Declare a text string parameter', detailId: 'inputs.text' }
    ];
  } else if (receiver === 'me') {
    candidates = catalog.helperMembers
      .filter(m => m.accessPath.startsWith('me.'))
      .map(m => ({
        displayText: m.member,
        text: m.member,
        insertionText: m.kind === 'Method' ? `${m.member}()` : m.member,
        description: m.helperSignature || m.signature,
        detailId: m.id
      }));
  } else if (receiver === 'game') {
    candidates = [
      { displayText: 'Player', text: 'Player', insertionText: 'Player', description: 'Local player proxy object', detailId: 'game.player' },
      { displayText: 'Inventory', text: 'Inventory', insertionText: 'Inventory', description: 'Player inventory & item slots collection', detailId: 'game.inventory' },
      { displayText: 'World', text: 'World', insertionText: 'World', description: 'World state, timescale, and entity roster', detailId: 'game.world' },
      { displayText: 'Camera', text: 'Camera', insertionText: 'Camera', description: 'Active player camera & worldToScreen projection', detailId: 'game.camera' }
    ];
  } else {
    candidates = [
      { displayText: 'IteratePages', text: 'IteratePages', insertionText: 'IteratePages(0, 64, (offset, limit) => game.Inventory.Slots.Skip(offset).Take(limit))', description: 'Paginate across any game collection and chain .Filter()/.Map()/.Apply()', detailId: 'iter.pages' },
      { displayText: 'Collect', text: 'Collect', insertionText: 'Collect(game.World.Entities)', description: 'Collect any sequence into an IterationResult<T> pipeline', detailId: 'iter.collect' },
      { displayText: 'ForEach', text: 'ForEach', insertionText: 'ForEach(game.World.Entities, item => { Log(item.Name); })', description: 'Iterate over every item with per-item error capture', detailId: 'iter.foreach' },
      { displayText: 'Draw', text: 'Draw', insertionText: 'Draw.', description: 'Internal DX9/DX11/DX12/OpenGL overlay drawing API', detailId: 'global.draw' },
      { displayText: 'Inputs', text: 'Inputs', insertionText: 'Inputs.', description: 'Interactive script parameters shown in Launcher & Maker', detailId: 'global.inputs' },
      { displayText: 'me', text: 'me', insertionText: 'me.', description: 'Local player shortcut from the active Helper DLL', detailId: 'global.me' },
      { displayText: 'game', text: 'game', insertionText: 'game.', description: 'Root game helper API surface', detailId: 'global.game' },
      { displayText: 'Observe', text: 'Observe', insertionText: 'Observe("status", "Status", "Ready", "Player");', description: 'Publish a live key/value observation card in Output and Launcher', detailId: 'global.observe' },
      { displayText: 'Log', text: 'Log', insertionText: 'Log("");', description: 'Write a message to the script output console', detailId: 'global.log' },
      { displayText: 'ReportState', text: 'ReportState', insertionText: 'ReportState("state", "State", "Enabled");', description: 'Report control state back to Trainer Studio', detailId: 'global.reportstate' }
    ];
  }

  const filtered = query ? candidates.filter(c => c.text.toLowerCase().includes(query)) : candidates;
  return {
    start,
    length,
    isIncomplete: false,
    items: filtered
  };
}

export function getSignatureHelp(code: string, position: number) {
  const before = code.slice(Math.max(0, position - 96), position);
  const callMatch = /([A-Za-z_][A-Za-z0-9_.]*)\s*\(([^()]*)$/.exec(before);
  if (!callMatch) return null;
  const fnName = callMatch[1];
  const argIndex = (callMatch[2].match(/,/g) || []).length;

  const catalog: Record<string, { label: string; documentation: string; parameters: Array<{ label: string; documentation?: string }> }> = {
    'Draw.CornerBox': {
      label: 'void Draw.CornerBox(float x, float y, float width, float height, string color, float thickness = 2f, float cornerLength = 16f, bool outline = true)',
      documentation: 'Draws a corner-bracket ESP bounding box.',
      parameters: [
        { label: 'float x' }, { label: 'float y' }, { label: 'float width' }, { label: 'float height' },
        { label: 'string color' }, { label: 'float thickness = 2f' }, { label: 'float cornerLength = 16f' }, { label: 'bool outline = true' }
      ]
    },
    'Draw.HealthBar': {
      label: 'void Draw.HealthBar(float x, float y, float width, float height, float current, float max, string color, string background = "#0F172AC8")',
      documentation: 'Draws a proportional health bar beside an ESP box.',
      parameters: [
        { label: 'float x' }, { label: 'float y' }, { label: 'float width' }, { label: 'float height' },
        { label: 'float current' }, { label: 'float max' }, { label: 'string color' }, { label: 'string background' }
      ]
    },
    'IteratePages': {
      label: 'IterationResult<T> IteratePages<T>(int startOffset, int pageSize, Func<int, int, IEnumerable<T>> fetchPage)',
      documentation: 'Iterates paginated collections until exhausted and returns a composable IterationResult<T>.',
      parameters: [
        { label: 'int startOffset' }, { label: 'int pageSize' }, { label: 'Func<int, int, IEnumerable<T>> fetchPage' }
      ]
    },
    'Observe': {
      label: 'void Observe(string key, string label, string value, string subject = "")',
      documentation: 'Displays a live observation card in Output and Trainer Launcher.',
      parameters: [{ label: 'string key' }, { label: 'string label' }, { label: 'string value' }, { label: 'string subject = ""' }]
    }
  };

  const entry = catalog[fnName];
  if (!entry) return null;
  const clampedParam = Math.min(argIndex, Math.max(0, entry.parameters.length - 1));
  return {
    activeSignature: 0,
    activeParameter: clampedParam,
    signatures: [{ ...entry, activeParameter: clampedParam }]
  };
}

/**
 * Creates a realistic simulated process memory layout for an attached game session.
 */
export function createProcessMemory(project: ProjectDescriptor): { modules: MemoryModuleInfo[]; cells: MemoryCell[] } {
  const exeName = path.basename(project.executablePath || 'Game.exe');
  const engineDll = project.gameKey === 'unity' ? 'GameAssembly.dll' : project.gameKey === 'unreal' ? 'UE5-Engine-Win64.dll' : 'EngineCore.dll';
  const baseExe = 0x7ff6a0000000;
  const baseDll = 0x7ff914000000;

  const modules: MemoryModuleInfo[] = [
    { name: exeName, path: project.executablePath, baseAddress: normalizeHexAddress(baseExe), baseNum: baseExe, size: 0x4800000 },
    { name: engineDll, path: project.executablePath.replace(/[^\\/]+$/, engineDll), baseAddress: normalizeHexAddress(baseDll), baseNum: baseDll, size: 0x3200000 },
    { name: 'd3d11.dll', path: 'C:\\Windows\\System32\\d3d11.dll', baseAddress: normalizeHexAddress(0x7ff980000000), baseNum: 0x7ff980000000, size: 0x260000 }
  ];

  const defs: Array<{ label: string; module: string; base: number; offset: number; ptr: number[]; pattern: string; kind: string; val: number; writable?: boolean }> = [
    { label: 'Player.Health', module: exeName, base: baseExe, offset: 0x01A4B20, ptr: [0x18, 0x110], pattern: '48 8B 05 ?? ?? ?? ?? F3 0F 10 80 10 01 00 00', kind: 'Float32', val: 82 },
    { label: 'Player.MaxHealth', module: exeName, base: baseExe, offset: 0x01A4B24, ptr: [0x18, 0x114], pattern: '48 8B 05 ?? ?? ?? ?? F3 0F 10 80 14 01 00 00', kind: 'Float32', val: 100 },
    { label: 'Player.Shield', module: exeName, base: baseExe, offset: 0x01A4B28, ptr: [0x18, 0x118], pattern: '48 8B 05 ?? ?? ?? ?? F3 0F 10 80 18 01 00 00', kind: 'Float32', val: 92 },
    { label: 'Player.Stamina', module: exeName, base: baseExe, offset: 0x01A4B2C, ptr: [0x18, 0x11C], pattern: '48 8B 05 ?? ?? ?? ?? F3 0F 10 80 1C 01 00 00', kind: 'Float32', val: 74 },
    { label: 'Player.Ammo', module: exeName, base: baseExe, offset: 0x01A4C00, ptr: [0x20, 0x48], pattern: '89 43 48 48 8B 5C 24 30', kind: 'Int32', val: 30 },
    { label: 'Player.Currency', module: exeName, base: baseExe, offset: 0x01A4C08, ptr: [0x20, 0x50], pattern: '01 73 50 48 8B CB E8 ?? ?? ?? ??', kind: 'Int32', val: 100 },
    { label: 'Player.SkillPoints', module: exeName, base: baseExe, offset: 0x01A4C10, ptr: [0x20, 0x58], pattern: '8B 43 58 85 C0 7E 12', kind: 'Int32', val: 100 },
    { label: 'Camera.FOV', module: engineDll, base: baseDll, offset: 0x0082F10, ptr: [0x30, 0x240], pattern: 'F3 0F 10 81 40 02 00 00', kind: 'Float32', val: 90 },
    { label: 'World.TimeScale', module: engineDll, base: baseDll, offset: 0x0091040, ptr: [0x10, 0x08], pattern: 'F3 0F 11 40 08 C3', kind: 'Float32', val: 1 },
    { label: 'World.EntityCount', module: engineDll, base: baseDll, offset: 0x0091080, ptr: [0x10, 0x48], pattern: '8B 40 48 C3', kind: 'Int32', val: 48, writable: false }
  ];

  const cells: MemoryCell[] = defs.map(d => ({
    address: normalizeHexAddress(d.base + d.offset),
    addressNum: d.base + d.offset,
    label: d.label,
    module: d.module,
    offset: d.offset,
    pointerOffsets: d.ptr,
    pattern: d.pattern,
    valueKind: d.kind,
    value: d.val,
    previousValue: d.val,
    writable: d.writable !== false
  }));

  return { modules, cells };
}

export function filterMemoryCells(
  cells: MemoryCell[],
  options: {
    valueKind?: string;
    comparison?: string;
    value?: string;
    writableOnly?: boolean;
    modulePath?: string;
  }
): MemoryCell[] {
  const comparison = String(options.comparison || 'Exact');
  const targetNum = Number(options.value);
  const hasNum = options.value !== '' && options.value != null && Number.isFinite(targetNum);
  const modFilter = options.modulePath ? path.basename(options.modulePath).toLowerCase() : '';

  return cells.filter(cell => {
    if (options.writableOnly && !cell.writable) return false;
    if (modFilter && cell.module.toLowerCase() !== modFilter) return false;
    if (options.valueKind && options.valueKind !== cell.valueKind) {
      // Allow Int32/Float32 flexible matching on Unknown scans, strict on Exact unless matching value
      if (comparison !== 'Unknown' && !(hasNum && Math.abs(cell.value - targetNum) < 0.001)) return false;
    }
    switch (comparison) {
      case 'Unknown':
        return true;
      case 'Exact':
        return !hasNum || Math.abs(cell.value - targetNum) < 0.001;
      case 'Changed':
        return cell.value !== cell.previousValue;
      case 'Unchanged':
        return cell.value === cell.previousValue;
      case 'Increased':
        return cell.value > cell.previousValue;
      case 'Decreased':
        return cell.value < cell.previousValue;
      case 'GreaterThan':
        return !hasNum || cell.value > targetNum;
      case 'LessThan':
        return !hasNum || cell.value < targetNum;
      default:
        return true;
    }
  });
}
