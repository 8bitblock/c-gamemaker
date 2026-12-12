'use strict';
/* global monaco */
const api = window.maker;
const $ = id => document.getElementById(id);
const SCRIPT_KINDS = new Set(['Script', 'ScriptToggle']);
const state = {
  library: null, projectId: null, controlId: null, draft: null, saved: null, tab: 'on',
  status: null, helpers: new Map(), observations: new Map(), busy: false, activeTool: 'project', toolViews: new Map(), helperJob: null,
  libraryVisible: true, processes: []
};
let editor, models, quitAllowed = false, restoringDraft = false, editorBaselineFields = '', editorRevision = 0;
const helperLoads = new Map();
const projectIcons = new Map();
let processRefresh;
let statusRevision = 0, backendEpoch = 0, cancelProcessPicker;
let observationRun = null;
let offlineObservationRequest = null;
let inputPreviewTimer, inputPreviewRevision = 0, inputPreviewSignature = '';
// Helper generation reports fine-grained stages; group them into the steps a person sees.
const HELPER_STEPS = [
  { label: 'Check game files', stages: ['preserving', 'starting', 'detect'] },
  { label: 'Read game metadata', stages: ['reuse', 'discover', 'discovery', 'interop'] },
  { label: 'Compile the helper', stages: ['bridge', 'generate'] },
  { label: 'Check the starter', stages: ['compile'] },
  { label: 'Save', stages: ['save', 'saving'] }
];
let helperClock;
function helperStep(stage) { return Math.max(0, HELPER_STEPS.findIndex(step => step.stages.includes(stage))); }
function elapsedText(milliseconds) {
  const seconds = Math.max(0, Math.floor(milliseconds / 1000));
  return seconds < 60 ? `${seconds} s` : `${Math.floor(seconds / 60)} min ${String(seconds % 60).padStart(2, '0')} s`;
}

// ---------- helpers ----------
function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (key === 'class') node.className = value;
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (key.startsWith('data-') || key.startsWith('aria-') || key === 'role') node.setAttribute(key, String(value));
    else node[key] = value;
  }
  for (const child of children) if (child != null) node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  return node;
}
function uuid() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6] & 0x0f) | 0x40; bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = [...bytes].map(value => value.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}
let toastTimer;
function toast(message, bad = false) {
  const node = $('toast');
  node.textContent = message; node.classList.toggle('bad', bad); node.hidden = false;
  clearTimeout(toastTimer); toastTimer = setTimeout(() => { node.hidden = true; }, bad ? 7000 : 3500);
}
function log(message, kind = '') {
  const output = $('output');
  output.append(el('div', { class: kind }, `${new Date().toLocaleTimeString()}  ${message}`));
  while (output.childElementCount > 500) output.firstElementChild.remove();
  output.scrollTop = output.scrollHeight;
}
async function call(method, parameters, { quiet = false } = {}) {
  try { return await api.invoke(method, parameters); }
  catch (error) {
    const message = String(error?.message || error).replace(/^Error invoking remote method '[^']+': (Error: )?/, '');
    if (!quiet) { toast(message, true); log(message, 'error'); }
    throw new Error(message);
  }
}
async function busy(button, action) {
  if (state.busy) return;
  state.busy = true; const buttons = [...document.querySelectorAll('button,input,select,textarea')]; buttons.forEach(item => { item.dataset.wasDisabled = item.disabled; item.disabled = true; });
  editor?.updateOptions({ readOnly: true }); $('stop').disabled = false;
  const label = button?.textContent; if (button) button.textContent = label + '…';
  try { await action(); } catch (error) { toast(error?.message || String(error), true); }
  finally {
    if (button) button.textContent = label;
    buttons.forEach(item => { item.disabled = item.dataset.wasDisabled === 'true'; });
    state.busy = false; renderStatus(); renderEditorState(); renderHelperProgress();
    if (state.helperFocus) { state.helperFocus = false; editor?.focus?.(); }
  }
}
const project = () => state.library?.profiles.find(item => item.id === state.projectId) || null;
const isHustleProject = profile => String(profile?.launchExecutablePath || '').toLowerCase() === 'project-file:yomisession.exe' &&
  /(?:^|[\\/])YourOnlyMoveIsHUSTLE\.exe$/i.test(profile?.executablePath || '');
const memoryAttached = () => state.status?.memory?.attached === true && state.status?.projectId === state.projectId;
const attached = () => memoryAttached() && (!isHustleProject(project()) ||
  Boolean(hustle?.readyFor(state.status?.target?.processId ?? state.status?.memory?.processId, state.status?.target?.startTimeUtcTicks)));
const drawingSettings = window.createDrawingSettings(
  request => call('maker.drawingMode', request, { quiet: true }), error => toast(error.message, true));
const hustle = window.createHustleSession?.({
  inspect: projectId => call('maker.hustleSession', { projectId }, { quiet: true }),
  start: (projectId, options) => call('maker.startHustleSession', { projectId, ...options }),
  attach: (projectId, selected) => projectId === state.projectId && attach(selected),
  changed: () => { renderStatus(); renderEditorState(); }
});

// ---------- library and projects ----------
async function loadLibrary(method = 'maker.library', { resetEditor = false } = {}) {
  if (method === 'maker.reload') projectIcons.clear();
  const library = await call(method);
  const previousProject = project();
  state.library = library;
  if (previousProject?.executablePath !== project()?.executablePath) state.toolViews.delete(`${state.projectId}:ids`);
  if (previousProject?.executablePath !== project()?.executablePath || previousProject?.sourceRoot !== project()?.sourceRoot)
    state.toolViews.delete(`${state.projectId}:network`);
  if (resetEditor) {
    editorRevision++; clearTimeout(draftTimer);
    state.draft = state.saved = null; state.controlId = null; state.toolViews.clear();
    offlineObservationRequest = observationRun = null;
    state.observations.clear(); renderObservations(); $('diagnostics').replaceChildren();
  }
  if (state.projectId) state.toolViews.delete(`${state.projectId}:project`);
  if (state.projectId && (!project() || project().archived)) { state.projectId = null; state.controlId = null; state.draft = state.saved = null; state.libraryVisible = true; offlineObservationRequest = observationRun = null; }
  renderProjects(); renderProject();
  if (state.projectId) void restoreHelper(state.projectId);
}
function replaceProject(profile) {
  const index = state.library.profiles.findIndex(item => item.id === profile.id);
  if (index < 0) state.library.profiles.push(profile); else state.library.profiles[index] = profile;
}
function renderProjects() {
  renderLibrary();
}
function renderLibrary() {
  const query = $('project-search').value.trim().toLocaleLowerCase();
  const profiles = (state.library?.profiles || []).filter(item => ($('library-archived').checked || !item.archived) && item.displayName.toLocaleLowerCase().includes(query));
  const grid = $('project-grid');
  const focusedProject = grid.contains(document.activeElement) ? document.activeElement.dataset.projectId : null;
  grid.replaceChildren();
  for (const item of profiles) {
    const icon = el('span', { class: 'project-art', ariaHidden: 'true' }, item.displayName.trim().slice(0, 1).toUpperCase() || '?');
    const running = state.processes.some(process => process.executablePath?.replaceAll('\\', '/').toLowerCase() === item.executablePath.replaceAll('\\', '/').toLowerCase());
    const controlCountText = `${item.controls.length} ${item.controls.length === 1 ? 'control' : 'controls'}`;
    const metaParts = item.archived
      ? ['Archived', 'Restore project']
      : [item.engine || 'Trainer project', controlCountText, ...(running ? ['Running'] : [])];
    const card = el('button', { class: 'project-tile' + (item.archived ? ' archived' : ''), title: item.executablePath,
      onclick: async () => {
        if (state.busy || state.portableBuilding) return;
        if (item.archived) {
          try { await call('maker.project.restore', { projectId: item.id }); await loadLibrary(); } catch { }
        } else await selectProject(item.id);
      } }, icon, el('strong', {}, item.displayName), el('span', { class: 'project-meta' + (running && !item.archived ? ' is-running' : '') }, metaParts.join(' · ')));
    card.dataset.projectId = item.id; card.setAttribute('aria-label', item.archived ? `Restore ${item.displayName}` : item.displayName);
    grid.append(card);
    if (api.projectIcon) {
      const key = `${item.id}:${item.iconPath || item.executablePath}`;
      if (!projectIcons.has(key)) {
        if (projectIcons.size >= 128) projectIcons.delete(projectIcons.keys().next().value);
        const loading = Promise.resolve().then(() => api.projectIcon(item.id)).catch(() => null);
        projectIcons.set(key, loading);
        void loading.then(url => { if (!url && projectIcons.get(key) === loading) projectIcons.delete(key); });
      }
      void projectIcons.get(key).then(url => {
        if (icon.isConnected && typeof url === 'string' && /^data:image\/(png|jpeg|webp);base64,/.test(url)) icon.replaceChildren(el('img', { src: url, alt: '' }));
      });
    }
  }
  if (focusedProject) [...grid.children].find(card => card.dataset.projectId === focusedProject)?.focus();
  $('library-count').textContent = `${profiles.length} ${profiles.length === 1 ? 'project' : 'projects'}`;
  $('library-empty').hidden = profiles.length !== 0;
  $('library-empty-text').textContent = query ? 'No matching projects. Try another search.' : 'Use New project above to start building for a game or app.';
}
async function refreshLibraryProcesses() {
  if (processRefresh || !state.libraryVisible || document.hidden) return;
  processRefresh = (async () => {
    try {
      const processes = await call('maker.processes', undefined, { quiet: true });
      if (Array.isArray(processes)) {
        const recognized = items => (state.library?.profiles || []).map(profile => items.some(item =>
          item.executablePath?.replaceAll('\\', '/').toLowerCase() === profile.executablePath.replaceAll('\\', '/').toLowerCase())).join(',');
        const changed = recognized(processes) !== recognized(state.processes);
        state.processes = processes; if (changed) renderLibrary();
      }
    } catch { /* Process discovery must not prevent browsing saved projects. */ }
  })();
  try { await processRefresh; } finally { processRefresh = null; }
}
function showLibrary() {
  if (state.busy || state.portableBuilding) return;
  editorRevision++; state.libraryVisible = true;
  renderProjects(); renderProject(); void refreshLibraryProcesses();
}
function renderNavigation() {
  const current = project();
  const lookup = toolForProject('ids');
  if (lookup) {
    $('id-lookup').textContent = lookup.title; $('id-lookup').title = lookup.description;
    const navigation = $('tool-nav').querySelector('[data-tool="ids"]');
    if (navigation) { navigation.textContent = lookup.title; navigation.title = lookup.description; }
  }
  $('library-nav').classList.toggle('active', state.libraryVisible);
  $('library-nav').setAttribute('aria-current', state.libraryVisible ? 'page' : 'false');
  $('sidebar-profile').textContent = current?.displayName || 'Choose a project to get started.';
  $('tool-nav').hidden = !current;
  for (const button of $('tool-nav').querySelectorAll('[data-tool]')) {
    button.disabled = !current;
    const active = !state.libraryVisible && button.dataset.tool === state.activeTool;
    button.classList.toggle('active', active);
    button.setAttribute('aria-current', active ? 'page' : 'false');
    if (active && button.closest('details')) button.closest('details').open = true;
  }
}
function confirmDiscard() { return !isDirty() || confirm('Discard unsaved changes to this control?'); }
async function selectProject(id) {
  if (state.busy || state.portableBuilding || !state.library?.profiles.some(item => item.id === id && !item.archived)) return;
  if (id === state.projectId) { state.libraryVisible = false; state.activeTool = 'project'; renderProject(); return; }
  if (!(await prepareLeave())) return;
  const revision = ++editorRevision;
  state.projectId = id; state.controlId = null; state.draft = state.saved = null; state.libraryVisible = false; state.activeTool = 'project';
  offlineObservationRequest = observationRun = null;
  await updateHotkeys();
  if (state.projectId !== id) return;
  state.toolViews.clear();
  state.observations.clear(); renderObservations(); $('diagnostics').replaceChildren();
  renderProjects(); renderProject();
  void restoreHelper(id);
  const recovered = await call('maker.control.draftLoad', { projectId: id }, { quiet: true }).catch(() => null);
  // Opening a control or revisiting the project supersedes this recovery request.
  if (state.projectId === id && editorRevision === revision && recovered && confirm('Recover your unfinished control draft for this project?')) {
    restoreDraft(recovered);
  }
}
function renderProject() {
  const current = project();
  hustle?.select(!state.libraryVisible && isHustleProject(current) ? current.id : null);
  $('workspace').hidden = !current || state.libraryVisible; $('welcome').hidden = !!current && !state.libraryVisible;
  renderNavigation();
  if (!current) return;
  $('project-name').textContent = current.displayName;
  $('project-path').textContent = current.executablePath;
  renderControls(); renderHelper(); renderStatus(); renderEditorState();
  if (!state.libraryVisible) activateTool(state.activeTool);
}
function renderStatus() {
  const on = attached();
  const managed = !state.libraryVisible && isHustleProject(project());
  drawingSettings.bind(on ? state.projectId : null, state.status?.memory, state.busy);
  $('status-dot').classList.toggle('on', on);
  const target = state.status?.target;
  $('status-text').textContent = on ? `Attached · PID ${target?.processId} · ${state.status.memory.architecture}` :
    managed ? hustle?.status || 'HUSTLE session unavailable' : state.status?.memory?.attached ? 'Attached to another project' : 'Not attached';
  $('launch').textContent = managed ? hustle?.button || 'Check HUSTLE session' : 'Launch game';
  $('launch').hidden = managed && on; $('launch').disabled = state.busy || (managed && !hustle);
  $('launch').classList.toggle('primary', managed);
  const note = $('hustle-session-note');
  note.textContent = managed && !on ? hustle?.message || '' : ''; note.hidden = !note.textContent;
  $('attach').hidden = on || managed; $('detach').hidden = !memoryAttached();
  $('app-target').textContent = state.status?.memory?.attached ? `Attached · PID ${target?.processId}` : 'No process attached';
  $('app-target-detail').textContent = state.status?.memory?.attached ? (state.library?.profiles.find(item => item.id === state.status.projectId)?.displayName || 'Trainer session') : 'Choose a project or attach a process';
}

// ---------- controls ----------
function renderControls() {
  const list = $('controls'); list.replaceChildren();
  const current = project();
  const filterText = ($('control-search')?.value || '').trim().toLowerCase();
  const allControls = current?.controls || [];
  if ($('controls-count')) $('controls-count').textContent = String(allControls.length);
  const visibleControls = filterText
    ? allControls.filter(c => `${c.name} ${c.hotkey || ''} ${c.kind}`.toLowerCase().includes(filterText))
    : allControls;
  for (const control of visibleControls) {
    const kind = control.kind === 'ScriptToggle' ? 'toggle' : control.kind === 'Script' ? 'script' : control.kind.toLowerCase();
    list.append(el('li', { class: control.id === state.controlId ? 'active' : '', onclick: () => selectControl(control.id) },
      el('span', {}, control.name), el('span', { class: 'meta' }, control.hotkey ? `${kind} · ${control.hotkey}` : kind)));
  }
  if (filterText && visibleControls.length === 0) {
    list.append(el('li', { class: 'muted' }, el('span', {}, 'No matching modules')));
  }
  const helper = state.helpers.get(state.projectId);
  $('new-control').textContent = '+ Blank';
  $('new-control').title = helper ? 'New blank control starting from the helper example' : 'New blank script control';
}
function blankControl(script) {
  return { id: uuid(), name: 'New control', kind: 'Script', valueKind: 'Int32',
    recipe: { kind: 'Absolute', address: 0, module: '', offset: 0, pointerOffsets: [], pattern: '', patternOffset: 0, patternRelative32: false, sessionId: null },
    value: '100', minimum: 0, maximum: 100, step: 1, intervalMs: 100, hotkey: '', script, disableScript: '', timeoutSeconds: 30,
    parameters: [], updateCompatibility: null };
}
async function newControl() {
  if (state.busy || !(await prepareLeave())) return;
  const helper = state.helpers.get(state.projectId);
  const script = helper ? helper.example : 'Cancellation.ThrowIfCancellationRequested();\nLog("Hello from Trainer Maker");\n';
  const control = blankControl(script);
  if (helper) control.name = 'My first control';
  openDraft(control, null);
}
async function selectControl(id) {
  if (state.busy || id === state.controlId || !(await prepareLeave())) return;
  const control = project()?.controls.find(item => item.id === id);
  if (control) openDraft(structuredClone(control), control);
}
function openDraft(draft, saved) {
  editorRevision++;
  clearTimeout(inputPreviewTimer); inputPreviewRevision++; inputPreviewSignature = '';
  restoringDraft = true;
  clearTimeout(draftTimer);
  try {
  activateTool('studio');
  state.draft = draft; state.saved = saved ? structuredClone(saved) : null; state.controlId = draft.id; state.tab = 'on';
  $('control-name').value = draft.name; $('control-kind').value = SCRIPT_KINDS.has(draft.kind) ? draft.kind : 'Script';
  $('control-hotkey').value = draft.hotkey || ''; $('control-timeout').value = draft.timeoutSeconds || 30;
  models.on.setValue(draft.script || ''); models.off.setValue(draft.disableScript || '');
  setRecipeFields(draft); renderParameterInputs(draft.parameters || []);
  $('script-input-error').hidden = true; $('script-input-error').textContent = '';
  monaco.editor.setModelMarkers(models.on, 'maker', []); monaco.editor.setModelMarkers(models.off, 'maker', []);
  $('diagnostics').replaceChildren();
  setTab('on'); editorBaselineFields = JSON.stringify(captureRawFields()); renderControls(); renderEditorState();
  } finally { restoringDraft = false; }
  scheduleDraft(); scheduleInputPreview();
}
function editorKind() { return state.draft && !SCRIPT_KINDS.has(state.draft.kind) ? state.draft.kind : $('control-kind').value; }
function collectDraft() {
  if (!state.draft) return null;
  const result = { ...state.draft, name: $('control-name').value.trim() || 'Untitled control', kind: editorKind(),
    hotkey: $('control-hotkey').value.trim(), timeoutSeconds: Math.min(3600, Math.max(1, Number($('control-timeout').value) || 30)),
    script: models.on.getValue(), disableScript: models.off.getValue() };
  if (!SCRIPT_KINDS.has(result.kind)) { Object.assign(result, collectRecipe()); result.parameters = []; result.actionDefinition = null; }
  if (result.actionDefinition && (result.script !== state.draft.script || result.disableScript !== state.draft.disableScript || result.kind !== state.draft.kind))
    result.actionDefinition = { ...result.actionDefinition, isToggle: result.kind === 'ScriptToggle', customCode: true };
  return result;
}
function isDirty() {
  if (!state.draft) return false;
  if (!state.saved) return true;
  try { return JSON.stringify(captureRawFields()) !== editorBaselineFields || JSON.stringify(collectDraft()) !== JSON.stringify(state.saved); } catch { return true; }
}
function renderEditorState() {
  $('inspect-helper').disabled = state.busy || !state.helpers.has(state.projectId);
  const has = !!state.draft;
  $('editor-ui').hidden = !has; $('editor-empty').hidden = has;
  if (!has) return;
  const kind = editorKind(), scriptKind = SCRIPT_KINDS.has(kind);
  for (const id of ['compile', 'run', 'run-offline', 'stop']) $(id).hidden = !scriptKind;
  $('readonly-note').hidden = true;
  $('control-kind').disabled = state.busy;
  $('control-kind').hidden = !scriptKind;
  $('legacy-control-kind').hidden = scriptKind;
  $('legacy-control-kind').textContent = { Button: 'Write button', Toggle: 'Freeze toggle', Slider: 'Value slider', Watch: 'Value watch' }[kind] || kind;
  $('script-input-tools').hidden = !scriptKind;
  for (const id of [
    'insert-text-input', 'insert-number-input', 'insert-slider-input', 'insert-toggle-input', 'insert-choice-input',
    'insert-pos-keyword', 'insert-camera-keyword', 'insert-draw-esp', 'insert-draw-crosshair', 'insert-draw-text',
    'insert-iterate', 'insert-report-state', 'insert-log', 'format-script', 'toggle-drawing-preview'
  ]) {
    if ($(id)) $(id).disabled = state.busy || !scriptKind;
  }
  for (const input of $('parameter-inputs').querySelectorAll('input,select')) input.disabled = state.busy;
  $('recipe-editor').hidden = scriptKind; $('editor').hidden = !scriptKind;
  $('tab-on').hidden = !scriptKind;
  $('tab-off').hidden = kind !== 'ScriptToggle';
  $('tab-on').textContent = kind === 'ScriptToggle' ? 'On script' : 'Run script';
  if ($('tab-off').hidden && state.tab === 'off') setTab('on');
  editor.updateOptions({ readOnly: !scriptKind || state.busy });
  $('dirty').textContent = !state.saved ? 'Not saved yet' : isDirty() ? 'Unsaved changes' : 'Saved';
  if (!state.busy) {
    $('run').disabled = !scriptKind || !attached(); $('run-offline').disabled = !scriptKind; $('compile').disabled = !scriptKind;
    $('run').title = attached() ? '' : 'Attach the game first';
    $('delete').disabled = !state.saved;
  }
  const inputs = state.draft.parameters?.length || 0;
  $('run').textContent = inputs ? `▶ Run with inputs` : '▶ Run';
  scheduleDraft();
}
function setTab(tab) {
  state.tab = tab;
  $('tab-on').classList.toggle('active', tab === 'on'); $('tab-off').classList.toggle('active', tab === 'off');
  editor.setModel(tab === 'on' ? models.on : models.off);
}
function activeCode() { return (state.tab === 'on' ? models.on : models.off).getValue(); }

async function saveControl() {
  clearTimeout(draftTimer); await draftWrite;
  const control = collectDraft();
  if (control.kind === 'ScriptToggle' && !control.disableScript.trim()) { toast('A script toggle needs an Off script too.', true); setTab('off'); return; }
  const profile = await call('maker.saveControl', { projectId: state.projectId, control });
  replaceProject(profile);
  const saved = profile.controls.find(item => item.id === control.id);
  const previousParameters = state.draft.parameters || [];
  state.draft = structuredClone(saved); state.saved = structuredClone(saved);
  renderParameterInputs(saved.parameters || [], previousParameters);
  inputPreviewSignature = ''; scheduleInputPreview();
  editorBaselineFields = JSON.stringify(captureRawFields());
  state.observations.delete('control:' + saved.id); renderObservations();
  await call('maker.control.draftDelete', { projectId: state.projectId });
  renderProjects(); renderControls(); log(`Saved "${saved.name}".`, 'ok');
  state.toolViews.delete(`${state.projectId}:project`); await updateHotkeys();
}
async function deleteControl() {
  if (!state.saved || !confirm(`Delete "${state.saved.name}"? This cannot be undone.`)) return;
  clearTimeout(draftTimer); await draftWrite;
  const profile = await call('maker.deleteControl', { projectId: state.projectId, controlId: state.saved.id });
  await call('maker.control.draftDelete', { projectId: state.projectId });
  replaceProject(profile); state.draft = state.saved = null; state.controlId = null;
  state.toolViews.delete(`${state.projectId}:project`); await updateHotkeys();
  renderProjects(); renderControls(); renderEditorState();
}
async function compile() {
  await refreshScriptInputs({ required: true });
  const model = state.tab === 'on' ? models.on : models.off;
  const result = await call('maker.compile', { code: model.getValue(), projectId: state.projectId });
  showDiagnostics(model, result.diagnostics || []);
  log(result.success ? 'Compiled with no errors.' : `Compile failed: ${result.diagnostics.filter(item => item.severity === 'Error').length} error(s).`, result.success ? 'ok' : 'error');
  return result.success;
}
function showDiagnostics(model, diagnostics) {
  monaco.editor.setModelMarkers(model, 'maker', diagnostics.map(item => ({
    severity: item.severity === 'Error' ? monaco.MarkerSeverity.Error : monaco.MarkerSeverity.Warning,
    message: item.message, startLineNumber: item.line, startColumn: item.column, endLineNumber: item.line, endColumn: item.column + 1 })));
  $('diagnostics').replaceChildren(...diagnostics.map(item => el('li', { class: item.severity === 'Error' ? '' : 'warning',
    onclick: () => { editor.revealLineInCenter(item.line); editor.setPosition({ lineNumber: item.line, column: item.column }); editor.focus(); } },
    `Line ${item.line}: ${item.message}`)));
}
async function run({ offline = false } = {}) {
  offlineObservationRequest = null;
  if (offline || observationRun?.offline) {
    observationRun = null; state.observations.clear(); renderObservations();
  }
  if (!(await compile())) return;
  const control = collectDraft();
  const offlineRequest = offline ? { projectId: state.projectId, operationId: uuid(), runId: null } : null;
  offlineObservationRequest = offlineRequest;
  try {
    const result = await call('maker.run', { projectId: state.projectId, code: activeCode(), timeoutSeconds: control.timeoutSeconds,
      parameters: control.parameters || [], inputs: readParameterInputs(), ...(offline ? { offline: true, operationId: offlineRequest.operationId } : {}) });
    if (offline && !result?.success) throw new Error(result?.message || 'Offline script did not start.');
    if (result?.drawingFrame) renderDrawingPreview(result.drawingFrame);
  } catch (error) {
    if (offlineObservationRequest === offlineRequest) offlineObservationRequest = null;
    if (offlineRequest && observationRun?.operationId === offlineRequest.operationId) observationRun = null;
    throw error;
  }
  log(`Running${offline ? ' offline' : ''} "${control.name}"${state.tab === 'off' ? ' (Off script)' : ''}…`, 'info');
}

// ---------- one-click helper ----------
async function createHelper(options = {}) {
  const projectId = state.projectId;
  if (!projectId || state.helperJob) return;
  const job = { projectId, operationId: uuid(), stage: 'preserving', step: 0, startedAt: Date.now(), message: 'Preserving your open edits…', cancelRequested: false, started: false };
  state.helperJob = job;
  helperLoads.set(projectId, (helperLoads.get(projectId) || 0) + 1);
  renderHelperProgress();
  try {
    clearTimeout(draftTimer); await draftWrite;
    const dirty = isDirty(), controlId = state.controlId;
    if (dirty) {
      await call('maker.draft.snapshot', captureRawDraft());
      log('Your unfinished edits are available in Saved drafts.', 'info');
    }
    if (job.cancelRequested) { log('Helper preparation cancelled.', 'info'); return; }
    job.stage = 'starting'; job.message = 'Reading the game metadata…'; renderHelperProgress();
    const result = await call('maker.helper', {
      projectId,
      operationId: job.operationId,
      protectedControlId: dirty ? controlId : null,
      readableNames: options.readableNames !== false,
      ...(options.runtimeOverride ? { runtimeOverride: options.runtimeOverride } : {}),
      ...(typeof options.includeMethods === 'boolean' ? { includeMethods: options.includeMethods } : {}),
      ...(typeof options.includeCollections === 'boolean' ? { includeCollections: options.includeCollections } : {}),
      ...(typeof options.includeResources === 'boolean' ? { includeResources: options.includeResources } : {}),
      ...(options.forceRebuild ? { forceRebuild: true } : {}),
      ...(options.starterStyle ? { starterStyle: options.starterStyle } : {})
    });
    if (state.helperJob !== job || result?.projectId !== projectId || result.operationId !== job.operationId) return;
    if (result.cancelled) { log('Helper preparation cancelled. Your open edits are unchanged.', 'info'); return; }
    if (!result.profile || !result.starter || !result.helper) throw new Error('The helper did not return a complete starter. Your editor is unchanged.');
    replaceProject(result.profile);
    state.helpers.set(projectId, result.helper);
    state.toolViews.delete(`${projectId}:project`);
    if (state.projectId !== projectId) return;
    const preserve = dirty && controlId === result.starter.id && state.controlId === controlId;
    if (!preserve) {
      await call('maker.control.draftDelete', { projectId });
      openDraft(structuredClone(result.starter), result.starter);
      if (models.on.getPositionAt && editor.setPosition) editor.setPosition(models.on.getPositionAt(Math.max(0, result.caretPosition || 0)));
    } else {
      state.saved = structuredClone(result.starter);
      activateTool('studio');
    }
    renderProjects(); renderControls(); renderHelper();
    state.helperFocus = true;
    editor?.focus?.();
    log(`Ready to code: ${result.helper.playerValues} player values, ${result.helper.rootValues} world values, ${result.helper.methodCount || 0} methods and ${result.helper.collectionCount || 0} collections${result.reused ? ' (reused for this game build)' : ' (rebuilt)'} in ${elapsedText(Date.now() - job.startedAt)}. Attach when you want to run.`, 'ok');
  } finally {
    if (state.helperJob === job) state.helperJob = null;
    renderHelperProgress();
    scheduleDraft();
  }
}

async function openHelperGeneratorDialog() {
  const projectId = state.projectId;
  if (!projectId) return;
  const info = await call('maker.helper.source', { projectId }, { quiet: true });
  if (state.projectId !== projectId) return;

  const dialog = $('workspace-dialog'), content = $('workspace-dialog-content');
  const root = el('section', { class: 'helper-generator-dialog' });

  const runtimeSelect = el('select', { ariaLabel: 'Target helper runtime' },
    ...[
      ['Auto', `Auto-detect (${info.runtime || 'Native'})`],
      ['ClrFramework', '.NET / CLR Framework'],
      ['UnityMono', 'Unity Mono'],
      ['UnityIl2Cpp', 'Unity IL2CPP'],
      ['Barotrauma', 'Barotrauma (.NET Core)'],
      ['HitmanGlacier', 'HITMAN Glacier'],
      ['TheHunterApex', 'theHunter Apex'],
      ['Native', 'Native / Godot / Project Resources']
    ].map(([val, label]) => el('option', { value: val }, label))
  );
  runtimeSelect.value = 'Auto';

  const starterSelect = el('select', { ariaLabel: 'Generated starter module style' },
    el('option', { value: 'inspect' }, 'Inspect & report live stats'),
    el('option', { value: 'slider' }, 'Boost value with Slider input'),
    el('option', { value: 'toggle' }, 'Paired On / Off Toggle starter')
  );

  const includeMethods = el('input', { type: 'checkbox', checked: true });
  const includeCollections = el('input', { type: 'checkbox', checked: true });
  const includeResources = el('input', { type: 'checkbox', checked: true });
  const forceRebuild = el('input', { type: 'checkbox', checked: true });

  const statusNote = el('p', { class: 'muted', role: 'status' },
    `Current helper: ${info.runtime} · ${info.memberCount} discovered members · #r "trainer-helper:${(info.artifactId || '').slice(0, 12)}…"`
  );
  const codePre = el('pre', { class: 'helper-source-preview mono', tabIndex: 0 }, info.generatedSource || '// No helper generated yet.');

  const copyRefBtn = el('button', {
    class: 'small',
    type: 'button',
    onclick: async () => {
      await api.copyText(`#r "trainer-helper:${info.artifactId}"`);
      toast('Helper #r reference copied.');
    }
  }, 'Copy #r reference');

  const copySourceBtn = el('button', {
    class: 'small',
    type: 'button',
    onclick: async () => {
      await api.copyText(codePre.textContent || '');
      toast('Generated C# helper API copied.');
    }
  }, 'Copy C# API');

  const buildBtn = el('button', {
    class: 'primary',
    type: 'button',
    onclick: async () => {
      dialog.close();
      await busy($('helper'), () => createHelper({
        runtimeOverride: runtimeSelect.value,
        starterStyle: starterSelect.value,
        includeMethods: includeMethods.checked,
        includeCollections: includeCollections.checked,
        includeResources: includeResources.checked,
        forceRebuild: forceRebuild.checked
      }));
    }
  }, 'Generate & open starter');

  const inspectBtn = el('button', {
    type: 'button',
    onclick: () => {
      dialog.close();
      void busy($('inspect-helper'), showHelperMembers);
    }
  }, 'Open Helper Inspector');

  root.append(
    el('h2', {}, 'Helper DLL generator'),
    el('p', { class: 'muted' }, 'Customize runtime discovery, inspect the generated typed C# API surface, or rebuild the helper DLL with a tailored starter.'),
    statusNote,
    el('div', { class: 'tool-grid helper-gen-grid' },
      el('label', {}, 'Runtime backend', runtimeSelect),
      el('label', {}, 'Starter module template', starterSelect)
    ),
    el('div', { class: 'row helper-gen-toggles' },
      el('label', { class: 'checkbox-label' }, includeMethods, 'Include methods'),
      el('label', { class: 'checkbox-label' }, includeCollections, 'Include collections'),
      el('label', { class: 'checkbox-label' }, includeResources, 'Include packaged resources'),
      el('label', { class: 'checkbox-label' }, forceRebuild, 'Force fresh rebuild')
    ),
    el('div', { class: 'row helper-gen-bar' },
      el('strong', {}, 'Generated C# API surface (HelperApi.cs)'),
      el('div', { class: 'row' }, copyRefBtn, copySourceBtn)
    ),
    codePre,
    el('div', { class: 'row end helper-gen-actions' }, inspectBtn, buildBtn)
  );

  content.replaceChildren(root);
  dialog.showModal();
}

async function openModuleCreatorDialog() {
  const projectId = state.projectId;
  if (!projectId || state.busy) return;
  if (!(await prepareLeave())) return;

  const catalog = await call('maker.templates.list', { projectId }, { quiet: true });
  if (state.projectId !== projectId) return;
  const templates = catalog.templates || [];
  const members = catalog.members || [];

  const dialog = $('workspace-dialog'), content = $('workspace-dialog-content');
  const root = el('section', { class: 'module-creator' });

  let selectedTemplate = templates[0];
  let activeCategory = 'All';
  let previewTimer = null;
  let lastDraft = null;

  const nameInput = el('input', { type: 'text', maxLength: 128, placeholder: 'e.g. Boost max life' });
  const kindSelect = el('select', { ariaLabel: 'Module kind' },
    el('option', { value: 'Script' }, 'Run (one-shot action)'),
    el('option', { value: 'ScriptToggle' }, 'Toggle (On + Off restore script)')
  );
  const hotkeyInput = el('input', { type: 'text', maxLength: 64, placeholder: 'Ctrl+Shift+F6' });
  const memberSelect = el('select', { ariaLabel: 'Target helper member' });
  const defaultInput = el('input', { type: 'text', value: '25' });
  const minInput = el('input', { type: 'text', value: '1' });
  const maxInput = el('input', { type: 'text', value: '500' });
  const stepInput = el('input', { type: 'text', value: '5' });
  const offValueInput = el('input', { type: 'text', value: '100' });
  const choicesInput = el('input', { type: 'text', value: 'Normal, Boosted, Maximum', placeholder: 'Comma-separated choices' });
  const styleSelect = el('select', { ariaLabel: 'Coding style' },
    el('option', { value: 'concise' }, 'Concise keywords (slider, camera, pos, draw)'),
    el('option', { value: 'standard' }, 'Standard verbose C# (Inputs.*)')
  );
  const updateProofCheck = el('input', { type: 'checkbox', checked: true });

  const rangeGroup = el('div', { class: 'tool-grid module-range-grid' },
    el('label', {}, 'Default', defaultInput),
    el('label', {}, 'Min', minInput),
    el('label', {}, 'Max', maxInput),
    el('label', {}, 'Step', stepInput)
  );
  const offRow = el('label', {}, 'Off / restore value', offValueInput);
  const choicesRow = el('label', {}, 'Dropdown choices (comma-separated)', choicesInput);
  const memberRow = el('label', {}, 'Bind to discovered helper member', memberSelect);
  const styleRow = el('div', { class: 'tool-grid module-style-grid' },
    el('label', {}, 'Coding style', styleSelect),
    el('label', { class: 'checkbox-label' }, updateProofCheck, 'Update-proof #r "trainer-helper:auto"')
  );

  const previewCode = el('pre', { class: 'module-preview-code mono', tabIndex: 0 }, '// Generating preview…');
  const previewMeta = el('p', { class: 'muted', role: 'status' });
  const categoryBar = el('div', { class: 'row module-categories' });
  const templateList = el('div', { class: 'template-cards', role: 'listbox', ariaLabel: 'Module templates' });

  function populateMembersForTemplate() {
    memberSelect.replaceChildren();
    const filtered = selectedTemplate.id === 'invoke-method'
      ? members.filter(m => m.kind === 'Method')
      : selectedTemplate.id === 'collection-search'
        ? members.filter(m => m.kind === 'Collection' || m.kind === 'ProjectResource')
        : members.filter(m => ['Field', 'Property', 'Object'].includes(m.kind));
    const list = filtered.length > 0 ? filtered : members;
    if (list.length === 0) {
      memberSelect.append(el('option', { value: '' }, 'Default player value (me.Health)'));
    } else {
      for (const m of list) {
        memberSelect.append(el('option', { value: m.accessPath }, `${m.member} — ${m.accessPath} (${m.kind})`));
      }
    }
  }

  function currentRequest() {
    const chosenAccessPath = memberSelect.value;
    const chosenObj = members.find(m => m.accessPath === chosenAccessPath);
    return {
      templateId: selectedTemplate.id,
      name: nameInput.value.trim() || undefined,
      kind: kindSelect.value,
      hotkey: hotkeyInput.value.trim(),
      targetAccessPath: chosenObj?.accessPath || chosenAccessPath || undefined,
      targetMemberName: chosenObj?.member || undefined,
      targetKind: chosenObj?.kind || undefined,
      defaultValue: defaultInput.value.trim() || '25',
      minimum: minInput.value.trim() || '1',
      maximum: maxInput.value.trim() || '500',
      step: stepInput.value.trim() || '5',
      offValue: offValueInput.value.trim() || '100',
      choices: choicesInput.value.split(',').map(s => s.trim()).filter(Boolean),
      codingStyle: styleSelect.value,
      updateProofReference: updateProofCheck.checked
    };
  }

  async function refreshPreview() {
    clearTimeout(previewTimer);
    if (!dialog.open || state.projectId !== projectId) return;
    try {
      const res = await call('maker.templates.preview', { projectId, request: currentRequest() }, { quiet: true });
      if (!dialog.open || state.projectId !== projectId) return;
      lastDraft = res.control;
      const offSection = res.control.disableScript ? `\n// --- Off / restore script ---\n${res.control.disableScript}` : '';
      previewCode.textContent = res.control.script + offSection;
      const paramCount = res.control.parameters?.length || 0;
      const refLabel = updateProofCheck.checked ? 'Update-proof auto-rebind' : `Pinned ${(catalog.artifactId || '').slice(0, 10)}…`;
      previewMeta.textContent = `${res.control.kind === 'ScriptToggle' ? 'Toggle (On + Off)' : 'Run script'} · ${paramCount} interactive input${paramCount === 1 ? '' : 's'} · ${refLabel}`;
    } catch (err) {
      previewMeta.textContent = err.message;
    }
  }

  function schedulePreview() {
    clearTimeout(previewTimer);
    previewTimer = setTimeout(() => { void refreshPreview(); }, 80);
  }

  function selectTemplate(tpl) {
    selectedTemplate = tpl;
    kindSelect.value = tpl.kind;
    if (!nameInput.dataset.touched) {
      nameInput.value = '';
      nameInput.placeholder = tpl.defaultName;
    }
    memberRow.hidden = !tpl.supportsTargetMember;
    rangeGroup.hidden = !tpl.supportsNumericRange;
    offRow.hidden = kindSelect.value !== 'ScriptToggle';
    choicesRow.hidden = tpl.id !== 'mode-preset-choice';
    populateMembersForTemplate();
    renderTemplateCards();
    void refreshPreview();
  }

  function renderCategoryBar() {
    categoryBar.replaceChildren();
    for (const cat of ['All', 'Drawing', 'Inspect', 'Modify', 'Toggle', 'Utility']) {
      categoryBar.append(el('button', {
        type: 'button',
        class: `small${activeCategory === cat ? ' primary' : ''}`,
        onclick: () => { activeCategory = cat; renderCategoryBar(); renderTemplateCards(); }
      }, cat));
    }
  }

  function renderTemplateCards() {
    templateList.replaceChildren();
    const visible = activeCategory === 'All' ? templates : templates.filter(t => t.category === activeCategory);
    for (const tpl of visible) {
      const isSelected = tpl.id === selectedTemplate?.id;
      const card = el('button', {
        type: 'button',
        role: 'option',
        class: `template-card${isSelected ? ' selected' : ''}`,
        ariaSelected: String(isSelected),
        onclick: () => selectTemplate(tpl)
      },
        el('div', { class: 'template-card-head' },
          el('strong', {}, tpl.name),
          el('span', { class: 'muted' }, tpl.kind === 'ScriptToggle' ? 'Toggle' : 'Run')
        ),
        el('span', { class: 'muted' }, tpl.summary)
      );
      templateList.append(card);
    }
  }

  nameInput.oninput = () => { nameInput.dataset.touched = nameInput.value.trim() ? '1' : ''; schedulePreview(); };
  kindSelect.onchange = () => { offRow.hidden = kindSelect.value !== 'ScriptToggle'; schedulePreview(); };
  for (const field of [hotkeyInput, memberSelect, defaultInput, minInput, maxInput, stepInput, offValueInput, choicesInput, styleSelect, updateProofCheck]) {
    field.oninput = field.onchange = schedulePreview;
  }

  const createDraftBtn = el('button', {
    type: 'button',
    onclick: async () => {
      const res = await call('maker.templates.create', { projectId, request: currentRequest(), saveImmediately: false });
      dialog.close();
      openDraft(structuredClone(res.control), null);
      log(`Created draft module "${res.control.name}" from template "${selectedTemplate.name}".`, 'ok');
    }
  }, 'Open as draft');

  const createSaveBtn = el('button', {
    type: 'button',
    class: 'primary',
    onclick: async () => {
      const res = await call('maker.templates.create', { projectId, request: currentRequest(), saveImmediately: true });
      if (res.profile) replaceProject(res.profile);
      dialog.close();
      openDraft(structuredClone(res.control), res.control);
      renderProjects();
      renderControls();
      state.toolViews.delete(`${projectId}:project`);
      await updateHotkeys();
      log(`Created and saved module "${res.control.name}".`, 'ok');
      toast(`Module "${res.control.name}" saved.`);
    }
  }, 'Create & Save module');

  const configPane = el('div', { class: 'module-creator-config' },
    el('div', { class: 'tool-grid' },
      el('label', {}, 'Module name', nameInput),
      el('label', {}, 'Control kind', kindSelect),
      el('label', {}, 'Hotkey (optional)', hotkeyInput)
    ),
    styleRow,
    memberRow,
    rangeGroup,
    offRow,
    choicesRow,
    el('div', { class: 'module-preview-head' }, el('strong', {}, 'Generated script preview'), previewMeta),
    previewCode,
    el('div', { class: 'row end module-creator-actions' }, createDraftBtn, createSaveBtn)
  );

  root.append(
    el('h2', {}, 'Create module from template'),
    el('p', { class: 'muted' }, 'Pick a game-aware template, bind it to a discovered helper member, preview the generated C#, and save directly to your trainer.'),
    categoryBar,
    el('div', { class: 'module-creator-body' }, templateList, configPane)
  );

  content.replaceChildren(root);
  renderCategoryBar();
  selectTemplate(templates[0]);
  dialog.showModal();
  nameInput.focus();
}
async function restoreHelper(projectId) {
  const generation = (helperLoads.get(projectId) || 0) + 1; helperLoads.set(projectId, generation);
  try {
    const helper = await call('maker.helper.current', { projectId }, { quiet: true });
    if (helperLoads.get(projectId) !== generation) return;
    if (helper?.projectId === projectId && helper.dllPath && typeof helper.example === 'string') state.helpers.set(projectId, helper);
    else state.helpers.delete(projectId);
    if (state.projectId === projectId) { renderHelper(); renderControls(); }
  } catch { /* A failed metadata read must not replace the editor or its last working helper. */ }
}
function renderHelperProgress() {
  const job = state.helperJob, visible = !!job && job.projectId === state.projectId;
  $('helper-progress').hidden = !visible;
  $('helper-progress-text').textContent = job?.message || '';
  $('helper-cancel').disabled = !job || job.stage === 'saving' || job.cancelRequested;
  if (!visible) { clearInterval(helperClock); helperClock = null; return; }
  const step = Math.min(HELPER_STEPS.length - 1, job.step || 0), elapsed = Date.now() - job.startedAt;
  $('helper-progress-step').textContent = `Step ${step + 1} of ${HELPER_STEPS.length} · ${job.cancelRequested ? 'Cancelling' : HELPER_STEPS[step].label}`;
  $('helper-progress-time').textContent = elapsedText(elapsed);
  $('helper-progress-hint').hidden = !(step === 2 && elapsed > 10000 && !job.cancelRequested);
  const segments = $('helper-progress-steps');
  if (segments.childElementCount !== HELPER_STEPS.length) segments.replaceChildren(...HELPER_STEPS.map(() => el('span')));
  [...segments.children].forEach((segment, index) => { segment.className = index < step ? 'done' : index === step ? 'current' : ''; });
  helperClock ||= setInterval(renderHelperProgress, 1000);
}
async function cancelHelper() {
  const job = state.helperJob;
  if (!job || job.stage === 'saving') return;
  job.cancelRequested = true; job.message = 'Cancelling helper preparation…'; renderHelperProgress();
  if (!job.started) return;
  try { await call('maker.helper.cancel', { projectId: job.projectId, operationId: job.operationId }); }
  catch { if (state.helperJob === job) { job.cancelRequested = false; renderHelperProgress(); } }
}
function renderHelper() {
  const card = $('helper-card'); const helper = state.helpers.get(state.projectId);
  const hasIndex = project()?.files?.some(file => /^helpers[\\/][a-f\d]{64}[\\/]members\.json$/i.test(file.relativePath));
  $('inspect-helper').disabled = (!helper && !hasIndex) || state.busy;
  card.hidden = !helper; if (!helper) return;
  const attachedClrFields = ['Clr', 'ClrFramework', 'Barotrauma'].includes(helper.runtime);
  const generalNative = helper.runtime === 'Native';
  const nativeHelper = generalNative || ['HitmanGlacier', 'TheHunterApex', 'ArmaReforgerEnfusion'].includes(helper.runtime);
  const nativeApiName = helper.runtime === 'HitmanGlacier' ? 'HITMAN entities and properties'
    : helper.runtime === 'ArmaReforgerEnfusion' ? 'Arma Reforger player and native bindings'
    : generalNative ? (helper.projectEngine ? `${helper.projectEngine} · ${(helper.projectResourceCount || 0).toLocaleString()} project resources` : 'General native catalog and memory recipes') : 'theHunter player and components';
  const attachRuntime = helper.runtime === 'ClrFramework';
  // Unity helpers load Trainer Studio's own runtime into the running game on first use; nothing is installed.
  const attachedUnity = helper.runtime === 'UnityIl2Cpp' || helper.runtime === 'UnityMono';
  const attachRuntimeNote = 'The verified Terraria build loads its bundled runtime on first use after attachment.';
  const bridgeFields = helper.bindingId && (attachRuntime || helper.runtime === 'Barotrauma')
    ? 'Strings, collections, supported structs, object references and fields on returned objects use the game-thread runtime. ' : '';
  const bridgeSetup = attachRuntime ? attachRuntimeNote : helper.runtime === 'Barotrauma' ? 'Set up the Barotrauma runtime and launch the game through Maker or Launcher for game-thread access.' : '';
  const notes = (helper.notes || []).map(note => attachedClrFields
    ? note.replace('Use Set up game access before running these helpers.', attachRuntime ? attachRuntimeNote : 'Setup applies only to optional runtime features; numeric and Boolean scalar fields on supported CLR static-root paths work after attachment.')
      .replace('Other field access is unsupported by this resolver.', bridgeFields.trim())
      .replace('Methods and hooks require explicit compatible runtime support.', bridgeSetup)
    : note);
  card.replaceChildren(
    el('h3', {}, '⚡ Helper DLL ready'),
    el('p', {}, helper.playerPath && !generalNative ? 'Local player: ' : 'Game API: ', el('b', { class: 'mono' }, generalNative ? nativeApiName : helper.playerPath || (nativeHelper ? nativeApiName : 'Static game values'))),
    nativeHelper
      ? el('p', { class: 'muted' }, 'Type ', el('code', {}, 'game.'), ' in the generated starter to explore this game’s helper API. The inspector distinguishes verified operations from discovery information.')
      : el('p', { class: 'muted' }, `${helper.playerValues} player values · ${helper.rootValues} world values. Type `, el('code', {}, 'me.'), ' or ', el('code', {}, 'game.'), ' in a script to explore.'),
    ...(generalNative ? [el('p', { class: 'muted' }, helper.projectEngine ? projectResourceGuide(helper.projectEngine) : 'Use game.FindDataExports() to browse exported data. Save named values in Advanced → Custom helper recipes.')] : []),
    el('p', { class: 'muted' }, `${helper.methodCount || 0} methods · ${helper.collectionCount || 0} collections. Open the inspector for signatures and limitations.`),
    ...(helper.accessInstructions ? [el('p', { class: 'muted' }, helper.accessInstructions)] : []),
    ...(attachedClrFields ? [el('p', { class: 'muted' }, 'Numeric and Boolean scalar fields on supported CLR static-root paths, including game.Player, use the attached process directly. ', bridgeFields, bridgeSetup)] : []),
    el('ul', {}, ...notes.map(note => el('li', {}, note))),
    el('div', { class: 'row' },
      el('button', { class: 'small', disabled: state.busy, onclick: event => void busy(event.currentTarget, openHelperGeneratorDialog) }, 'View C# API / Rebuild'),
      generalNative && helper.projectEngine ? el('button', { class: 'small', disabled: state.busy, onclick: event => void busy(event.currentTarget, showHelperMembers) },
        helper.projectEngine === 'Godot' ? 'Browse scenes and scripts' : helper.projectEngine === 'GameMaker' ? 'Browse objects and rooms' : 'Browse project resources') : null,
      helper.bindingId && !generalNative ? el('button', { class: 'small', title: attachedUnity ? (helper.runtime === 'UnityMono' ? 'No setup needed. The Trainer Studio Mono runtime loads into the running game automatically on first use; no BepInEx or other loader is used.' : 'No setup needed. The native IL2CPP runtime loads into the running game automatically on first use.') : attachRuntime ? 'Review automatic runtime loading after attachment. No startup setup is needed for the verified Terraria build.' : attachedClrFields ? 'Set up game-thread access to methods, collections, objects and supported value types.' : 'Review optional game runtime components.', onclick: event => void busy(event.currentTarget, showHelperRuntimeSetup) }, attachRuntime || attachedUnity ? 'Runtime details' : attachedClrFields ? 'Game-thread runtime setup' : 'Set up game access') : null,
      el('button', { class: 'small', onclick: () => api.showFolder(helper.directory ? helper.directory.replace(/[\\/]$/, '') + '/' + helper.dllPath.split(/[\\/]/).pop() : helper.dllPath).catch(error => toast(error.message, true)) }, 'Show DLL')));
}
function projectResourceGuide(engine) {
  if (engine === 'Godot') return 'Browse scenes and scripts, then copy a C# resource shortcut or res:// path lookup into your starter and choose Run offline. Type game.Resources. to explore named resources. Live value changes use your saved memory recipes.';
  if (engine === 'GameMaker') return 'Browse objects, rooms and scripts, then copy a C# resource shortcut or asset ID lookup into your starter and choose Run offline. IDs belong to their resource kind; they are not live instance IDs. Live value changes use your saved memory recipes.';
  if (engine === 'Source' || engine === 'Source 2') return 'Browse maps, scripts and mounted project resources, including supported VPK directories, with Run offline. Copy a C# resource path from the inspector; Location retains its archive provenance. These are captured assets, not running VScript functions. Use saved memory recipes for verified live values.';
  if (engine === 'Unreal Engine') return 'Browse maps, assets, configuration and PAK/IoStore package indexes with Run offline. ResourcePath carries a verified virtual package path when available; Location retains its source. For live values, attach to the running game and use game.Unreal: game.Unreal.Player.Properties() lists the fields you can read and write by name, such as Get<float>("Health"). Review the helper notes for encrypted containers.';
  if (engine?.startsWith('RPG Maker')) return 'Browse database definitions, script sections and available resources with Run offline. IDs identify their saved resource kind, not live actors or variables. Ruby/JavaScript source is not executed; live changes use verified game mappings.';
  return 'Browse packaged project resources and try the starter with Run offline. Use named shortcuts under game.Resources. or search with game.Project.Find().';
}
async function showHelperMembers() {
  const projectId = state.projectId;
  if (!projectId) return;
  const currentHelper = state.helpers.get(projectId);
  const code = models && state.draft && SCRIPT_KINDS.has(state.draft.kind) ? activeCode() : '';
  const pinned = /trainer-helper:/i.test(code) ? (await call('maker.helper.reference', { projectId, code }, { quiet: true }))?.artifactId : null;
  if (state.projectId !== projectId || state.helpers.get(projectId)?.artifactId !== currentHelper?.artifactId) return;
  const helper = pinned && pinned !== currentHelper?.artifactId ? { artifactId: pinned } : currentHelper;
  if (!helper) throw new Error('Open a script linked to a registered helper, or create a helper first.');
  const dialog = $('workspace-dialog'), content = $('workspace-dialog-content');
  const root = el('section', { class: 'helper-inspector' });
  const projectResources = helper.runtime === 'Native' && !!helper.projectEngine;
  const query = el('input', { type: 'search', maxLength: 256, placeholder: projectResources ? helper.projectEngine === 'GameMaker' ? 'Search, e.g. obj_player or Room' : 'Search, e.g. player or Scene' : 'Search, e.g. Player health', ariaLabel: 'Search helper members' });
  const memberKinds = [['', 'All kinds'], ['Field', 'Fields'], ['Method', 'Methods'], ['Collection', 'Collections'], ['EnumConstant', 'Enum constants']];
  if (!helper.runtime || helper.runtime === 'Native') memberKinds.push(['ProjectResource', 'Game project resources'], ['DataExport', 'Accessible data exports'], ['NativeSection', 'Native sections'], ['NativeImport', 'Native imports'], ['NativeExport', 'Native exports'], ['NativeFunction', 'Native functions'], ['NativeString', 'Native strings']);
  if (!helper.runtime || ['Native', 'TheHunterApex', 'ArmaReforgerEnfusion'].includes(helper.runtime)) memberKinds.push(['NativeType', 'Native type names']);
  if (!helper.runtime || ['HitmanGlacier', 'TheHunterApex'].includes(helper.runtime)) memberKinds.push(['Object', helper.runtime === 'TheHunterApex' ? 'Player and character' : 'Objects']);
  if (!helper.runtime || helper.runtime === 'HitmanGlacier') memberKinds.push(['Property', 'Properties']);
  if (!helper.runtime || helper.runtime === 'ArmaReforgerEnfusion') memberKinds.push(['NativeBinding', 'Enfusion bindings']);
  const kind = el('select', { ariaLabel: 'Member kind' }, ...memberKinds.map(([value, label]) => el('option', { value }, label)));
  if (projectResources) kind.value = 'ProjectResource';
  const availability = el('select', { ariaLabel: 'Member availability' }, ...[['', 'Any availability'], ['true', 'Available'], ['false', 'Unavailable']].map(([value, label]) => el('option', { value }, label)));
  const typeFilter = el('button', { class: 'small', hidden: true, title: 'Remove type filter' });
  const search = el('button', {}, 'Search'), previous = el('button', { disabled: true }, 'Previous'), next = el('button', { disabled: true }, 'Next');
  const status = el('p', { class: 'muted', role: 'status' }), rows = el('tbody');
  const reference = /^[0-9a-f]{64}$/i.test(helper.artifactId) ? `#r "trainer-helper:${helper.artifactId.toLowerCase()}"` : '';
  const table = el('table', { class: 'helper-members', ariaLabel: 'Helper members' }, el('thead', {}, el('tr', {}, ...['Access path or member', 'Kind', 'Availability'].map(label => el('th', {}, label)))), rows);
  const details = el('aside', { class: 'helper-member-details', ariaLabel: 'Selected member details' });
  root.append(el('h2', {}, 'Helper inspector'), el('p', { class: 'muted' }, projectResources ? projectResourceGuide(helper.projectEngine) : helper.runtime === 'Native'
    ? 'Search project resources, native symbols and generated methods. Select a resource to see its packaged location and helper lookup.'
    : 'Search generated C# signatures and game metadata. Use game in the starter to access rooted members. Other instance members show their proxy type.'),
    ...(reference ? [el('details', {}, el('summary', {}, 'Link this helper to a script'), el('pre', { tabIndex: 0 }, reference),
      el('button', { class: 'small', onclick: async () => {
        try { await api.copyText(reference); if (live()) status.textContent = 'Helper reference copied. Paste it at the top of your script.'; }
        catch { if (live()) status.textContent = 'Select the reference and press Ctrl+C to copy.'; }
      } }, 'Copy reference'))] : []),
    el('div', { class: 'helper-inspector-search' }, query, search), el('div', { class: 'row helper-inspector-filters' }, kind, availability, typeFilter,
      el('button', { class: 'small', onclick: () => { query.value = kind.value = availability.value = selectedType = ''; void load(); query.focus(); } }, 'Clear filters')),
    status, el('div', { class: 'helper-inspector-body' }, el('div', { class: 'tool-table-wrap' }, table), details),
    el('div', { class: 'helper-inspector-footer' }, el('span', { class: 'muted' }, '↑ / ↓ select · Ctrl+F search · Alt+← / → page'), el('div', { class: 'row' }, previous, next)));
  content.replaceChildren(root);
  let offset = 0, revision = 0, timer, selected = -1, items = [], selectedType = '';
  const live = () => dialog.open && root.isConnected && state.projectId === projectId && state.helpers.get(projectId)?.artifactId === currentHelper?.artifactId;
  const tokenText = item => item.metadataToken ? '0x' + item.metadataToken.toString(16).toUpperCase().padStart(8, '0') : '';
  const memberLabel = item => item.available ? item.accessPath || item.helperName || item.member : item.member;
  function showSelection(index, focus = false) {
    selected = index;
    [...rows.children].forEach((row, rowIndex) => {
      row.classList.toggle('selected', rowIndex === index); row.setAttribute('aria-selected', String(rowIndex === index)); row.tabIndex = rowIndex === index ? 0 : -1;
    });
    const item = items[index];
    if (!item) { details.replaceChildren(el('p', { class: 'muted' }, 'Select a member to see its details.')); return; }
    const feedback = el('p', { class: 'muted', role: 'status' });
    function copy(label, value, buttonText = 'Copy ' + label.toLowerCase(), message = `${label} copied.`) {
      return el('button', { class: 'small', onclick: async () => {
        try {
          await api.copyText(typeof value === 'function' ? value() : value);
          if (live() && items[selected] === item) feedback.textContent = message;
        } catch {
          if (live() && items[selected] === item) feedback.textContent = 'Select the text below and press Ctrl+C to copy.';
        }
      } }, buttonText);
    }
    const alias = el('input', { type: 'text', maxLength: 128, value: item.suggestedAlias || '', placeholder: 'e.g. Player', ariaLabel: 'C# type alias' });
    const aliasButton = copy('Type alias', () => `using ${alias.value.trim()} = global::${item.helperType};`, 'Copy type alias');
    aliasButton.disabled = !validHelperTypeAlias(alias.value);
    alias.oninput = () => { aliasButton.disabled = !validHelperTypeAlias(alias.value.trim()); };
    const signature = item.available && item.helperSignature || item.signature;
    const resource = item.kind === 'ProjectResource';
    // Old helper indexes expose Find(), which returns a list, not a resource entry.
    const resourceAccess = resource && item.available && item.helperName?.startsWith('game.Resources.') ? item.helperName : null;
    const resourceEngine = item.type?.startsWith('Godot ') ? 'Godot' : item.type?.startsWith('GameMaker ') ? 'GameMaker' : helper.projectEngine;
    const valueExpression = resourceAccess && (resourceEngine === 'GameMaker' ? resourceAccess + '.RequireId()' : resourceAccess + '.ResourcePath');
    const valueLabel = resourceEngine === 'GameMaker' ? 'ID' : 'path';
    details.replaceChildren(el('h3', {}, memberLabel(item)), el('div', { class: 'helper-member-status' }, item.available ? resource ? 'Project resource · available offline' : 'Available in helper' : 'Unavailable in helper'),
      el('pre', { class: 'helper-member-signature', tabIndex: 0 }, signature),
      ...(valueExpression ? [el('p', { class: 'muted' }, resourceEngine === 'GameMaker' ? 'Use this C# expression for the asset ID within this resource kind:' : resourceEngine === 'Godot' ? 'Use this C# expression for the resource’s res:// path:' : 'Use this C# expression for the identified engine path, or its captured location when no distinct engine path is known:'), el('pre', { tabIndex: 0 }, valueExpression)] : []),
      ...(['Method', 'NativeFunction', 'NativeImport', 'NativeExport'].includes(item.kind) ? [window.MakerMethodArguments.render(el, item.details)] : []),
      ...(item.available && item.receiverType ? [el('p', {}, 'Requires an instance of ', el('code', {}, item.receiverType))] : []),
      ...(item.available && !item.helperSignature && !item.accessPath && !item.receiverType ? [el('p', { class: 'muted' }, 'This saved index records the game metadata only.')] : []),
      ...(item.available && item.alternatePaths?.length ? [el('p', { class: 'muted' }, 'Other access paths'), el('pre', { tabIndex: 0 }, item.alternatePaths.join('\n'))] : []),
      ...(item.available && item.helperSignature ? [el('p', { class: 'muted' }, resource ? 'Packaged location' : 'Game metadata'), el('pre', { tabIndex: 0 }, item.signature)] : []),
      el('div', { class: 'row helper-member-actions' },
        ...(item.available ? [
          el('button', {
            class: 'small primary',
            type: 'button',
            onclick: () => {
              const expr = valueExpression || item.accessPath || item.helperName || item.member;
              insertTextAtCursor(expr);
              dialog.close();
              toast(`Inserted "${expr}" into script.`);
            }
          }, 'Insert into script'),
          el('button', {
            class: 'small',
            type: 'button',
            onclick: async () => {
              const action = item.kind === 'Method' ? 'call' : ['Field', 'Property'].includes(item.kind) ? 'add' : 'inspect';
              const res = await call('maker.helper.createModule', { projectId, member: item, action, saveImmediately: false });
              dialog.close();
              openDraft(structuredClone(res.control), null);
              log(`Created module draft "${res.control.name}" from helper member ${item.member}.`, 'ok');
            }
          }, item.kind === 'Method' ? 'Create call module' : item.kind === 'Collection' || resource ? 'Create search module' : 'Create boost module'),
          ...(['Field', 'Property'].includes(item.kind) ? [
            el('button', {
              class: 'small',
              type: 'button',
              onclick: async () => {
                const res = await call('maker.helper.createModule', { projectId, member: item, action: 'toggle', saveImmediately: false });
                dialog.close();
                openDraft(structuredClone(res.control), null);
                log(`Created toggle module draft "${res.control.name}" from helper member ${item.member}.`, 'ok');
              }
            }, 'Create toggle module')
          ] : [])
        ] : [])
      ),
      el('div', { class: 'row helper-copy-actions' },
        ...(valueExpression ? [copy(`C# ${valueLabel} expression`, valueExpression, `Copy C# ${valueLabel}`, `C# ${valueLabel} expression copied. Paste it below the game declaration in your helper starter.`)] : []),
        ...(item.available && item.accessPath ? [copy('Access path', item.accessPath)] : []),
        ...(item.available && item.receiverType ? [copy('Receiver type', item.receiverType)] : []),
        copy(resource ? 'Resource name' : item.available ? 'Name' : 'Game name', resource ? item.member : item.available && item.helperName || item.member),
        copy(resource && item.available && item.helperSignature ? 'Resource lookup' : item.available && item.helperSignature ? 'Signature' : 'Game signature', signature)), feedback,
      el('dl', {}, ...(resource ? [['Resource kind', item.type], ['Resource name', item.member]] : [['Game type', item.type], ['Game member', item.member], ['Kind', item.kind || 'Not recorded'], ['Module', item.module || 'Not recorded'], ['Metadata token', tokenText(item) || 'Not recorded']])
        .flatMap(([label, value]) => [el('dt', {}, label), el('dd', { class: 'mono' }, value)])),
      ...(item.available && item.helperType && !resource ? [el('div', { class: 'helper-alias' }, el('label', {}, 'Script alias for ', el('code', {}, item.helperType), alias), aliasButton,
        el('small', { class: 'muted' }, 'Paste the using directive below #r and above your script statements.'))] : []),
      ...(item.reason ? [el('div', { class: 'helper-member-reason' }, el('b', {}, item.available ? 'Usage note' : 'Limitation'), el('p', {}, item.reason))] : []),
      el('button', { class: 'small', onclick: () => { selectedType = item.type; void load(); } }, resource ? 'Only this resource kind' : 'Only this type'));
    if (focus) { rows.children[index]?.focus(); rows.children[index]?.scrollIntoView?.({ block: 'nearest' }); }
  }
  function pending() {
    previous.disabled = next.disabled = true; table.setAttribute('aria-busy', 'true');
    items = []; rows.replaceChildren(); showSelection(-1); status.textContent = 'Reading helper members…';
  }
  async function load(reset = true) {
    clearTimeout(timer);
    if (!live()) return;
    if (reset) offset = 0;
    const current = ++revision, requestedOffset = offset;
    pending(); typeFilter.hidden = !selectedType; typeFilter.textContent = selectedType ? `Type: ${selectedType} ×` : '';
    try {
      const result = await call('maker.helper.members', { projectId, artifactId: helper.artifactId, query: query.value, offset: requestedOffset, limit: 100,
        kind: kind.value, available: availability.value === '' ? null : availability.value === 'true', type: selectedType }, { quiet: true });
      if (current !== revision || !live()) return;
      items = result.items.map((item, index) => ({ ...item, details: result.methodDetails?.[index] }));
      rows.replaceChildren(...items.map((item, index) => el('tr', { tabIndex: -1, onclick: () => showSelection(index), onfocus: () => { if (selected !== index) showSelection(index); } },
        el('td', {}, el('b', {}, memberLabel(item)), el('div', { class: 'muted' }, item.receiverType || item.type)),
        el('td', {}, item.kind || '—'), el('td', {}, item.available ? 'Available' : 'Unavailable'))));
      table.setAttribute('aria-busy', 'false'); showSelection(items.length ? 0 : -1);
      status.textContent = result.total ? `${requestedOffset + 1}–${Math.min(requestedOffset + items.length, result.total)} of ${result.total.toLocaleString()} matching members` : 'No matching members. Try fewer search terms or clear the filters.';
      previous.disabled = requestedOffset === 0; next.disabled = requestedOffset + items.length >= result.total;
    } catch (error) { if (current === revision && live()) { table.setAttribute('aria-busy', 'false'); status.textContent = error.message; } }
  }
  search.onclick = () => void load();
  query.oninput = () => { clearTimeout(timer); revision++; pending(); timer = setTimeout(() => void load(), 150); };
  query.onkeydown = event => { if (event.key === 'Enter') { event.preventDefault(); void load(); } else if (event.key === 'ArrowDown' && items.length) { event.preventDefault(); showSelection(0, true); } };
  kind.onchange = availability.onchange = () => void load();
  typeFilter.onclick = () => { selectedType = ''; void load(); };
  previous.onclick = () => { offset = Math.max(0, offset - 100); void load(false); };
  next.onclick = () => { offset += 100; void load(false); };
  root.onkeydown = event => {
    if (event.ctrlKey && event.key.toLowerCase() === 'f') { event.preventDefault(); query.focus(); query.select(); }
    else if (event.altKey && event.key === 'ArrowLeft' && !previous.disabled) { event.preventDefault(); previous.click(); }
    else if (event.altKey && event.key === 'ArrowRight' && !next.disabled) { event.preventDefault(); next.click(); }
    else if (rows.contains(event.target) && ['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) {
      event.preventDefault(); showSelection(event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : Math.min(items.length - 1, Math.max(0, selected + (event.key === 'ArrowDown' ? 1 : -1))), true);
    }
  };
  dialog.addEventListener('close', () => { revision++; clearTimeout(timer); }, { once: true });
  dialog.showModal(); query.focus(); await load();
}

const helperAliasKeywords = new Set(('abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while __arglist __makeref __reftype __refvalue').split(' '));
function validHelperTypeAlias(value) {
  return /^@?[_\p{L}\p{Nl}][_\p{L}\p{Nl}\p{Nd}\p{Mn}\p{Mc}\p{Pc}]*$/u.test(value) && !helperAliasKeywords.has(value);
}

async function showHelperRuntimeSetup() {
  const projectId = state.projectId;
  if (!projectId) return;
  let info = await call('maker.helper.runtime.inspect', { projectId });
  if (state.projectId !== projectId) return;
  const dialog = $('workspace-dialog'), content = $('workspace-dialog-content');
  // Unity helpers load their runtime into the running game on first use; there is nothing to install.
  const attachedUnity = info.runtime === 'UnityIl2Cpp' || info.runtime === 'UnityMono';
  const draw = () => content.replaceChildren(el('h2', {}, info.runtime === 'ClrFramework' || attachedUnity ? 'Runtime details' : info.runtime === 'Barotrauma' ? 'Game-thread runtime setup' : 'Set up game access'),
    ...(info.runtime === 'ClrFramework' ? [el('p', { class: 'muted' }, 'Launch the verified Terraria build normally, then attach. Collections, references, supported value types, methods and hooks load the bundled runtime when first used. Numeric and Boolean fields on supported static-root paths use the attached process directly.')] : info.runtime === 'Barotrauma' ? [el('p', { class: 'muted' }, 'Numeric and Boolean fields on supported static-root paths use the attached process directly. For methods, collections, object fields and supported value types, install the runtime and launch through Maker or Launcher.')] : []),
    el('p', { class: 'muted' }, `${info.runtime} · Component ${info.componentVersion}`),
    el('p', {}, info.message),
    el('ul', {}, ...(info.changes || []).map(change => el('li', {}, change))),
    attachedUnity ? null : el('div', { class: 'row' },
      el('button', { class: 'primary', disabled: !info.canInstall, onclick: event => void busy(event.currentTarget, async () => {
        if (state.projectId !== projectId) return;
        info = await call('maker.helper.runtime.install', { projectId }); draw(); log(info.message, 'info');
      }) }, info.runtime === 'ClrFramework' ? info.installed ? 'Update legacy startup component' : 'Install legacy startup component' : info.installed ? 'Update component' : 'Install component'),
      el('button', { disabled: !info.installed, onclick: event => void busy(event.currentTarget, async () => {
        if (state.projectId !== projectId) return;
        const result = await call('maker.helper.runtime.remove', { projectId });
        if (!result.success) throw new Error(result.message);
        log(result.message, 'info'); info = await call('maker.helper.runtime.inspect', { projectId }); draw();
      }) }, info.runtime === 'ClrFramework' ? 'Remove legacy startup component' : 'Remove component')));
  draw(); dialog.showModal();
}

// ---------- session ----------
async function refreshStatus() {
  const revision = ++statusRevision;
  const status = await call('maker.status', {}, { quiet: true }).catch(() => null);
  if (revision !== statusRevision) return;
  setSessionStatus(status); renderStatus(); renderEditorState();
}
function observationSession(status) {
  if (!status?.projectId || !status.memory?.attached) return null;
  const identity = status.memory.sessionId || (String(status.target?.processId ?? status.memory.processId) + '/' + String(status.target?.startTimeUtcTicks ?? ''));
  return status.projectId + '/' + identity;
}
function setSessionStatus(status) {
  if (observationSession(state.status) !== observationSession(status)) {
    offlineObservationRequest = observationRun = null; state.observations.clear(); renderObservations();
  }
  state.status = status;
}
async function attach(verified) {
  const profile = project(), epoch = backendEpoch;
  const current = () => epoch === backendEpoch && state.projectId === profile?.id;
  if (!profile) return;
  if (isHustleProject(profile) && !verified) return hustle?.connect();
  const matches = verified ? [verified] : (await call('maker.processes')).filter(item => item.executablePath.toLowerCase() === profile.executablePath.toLowerCase());
  if (!current()) return;
  let processId;
  if (matches.length > 1) {
    processId = await chooseProcess(matches);
    if (!processId || !current()) return;
  }
  const selected = matches.find(item => item.processId === processId) || (matches.length === 1 ? matches[0] : null);
  statusRevision++;
  const status = await call('maker.attach', { projectId: profile.id, processId: selected?.processId, startTimeUtcTicks: selected ? String(selected.startTimeUtcTicks) : null });
  if (!current()) return;
  statusRevision++; setSessionStatus(status);
  await updateHotkeys();
  log(`Attached to PID ${state.status.target.processId} (${state.status.memory.architecture}).`, 'ok');
  if (!state.status.buildAccepted) log('This game build differs from the one the project accepted. Test your controls, then use Project overview → Accept current build before publishing.', 'info');
}
function onEvent(event) {
  for (const tool of window.makerTools || []) { try { tool.onEvent?.(event, toolContext()); } catch (error) { log(error.message, 'error'); } }
  const data = event.data || {};
  switch (event.name) {
    case 'script.drawingStatus': drawingSettings.receive(data); break;
    case 'script.drawingFrame':
      if (!data.projectId || data.projectId === state.projectId) renderDrawingPreview(data.frame);
      break;
    case 'maker.helper.progress': {
      const job = state.helperJob;
      if (!job || data.projectId !== job.projectId || data.operationId !== job.operationId) break;
      if (job.stage === 'saving' && data.stage !== 'saving') break;
      const first = !job.started; job.started = true;
      job.stage = data.stage; job.step = Math.max(job.step || 0, helperStep(data.stage));
      job.message = job.cancelRequested && data.stage !== 'saving' ? 'Cancelling helper preparation…' : data.message;
      renderHelperProgress();
      if (first && job.cancelRequested) void cancelHelper();
      break;
    }
    case 'script.log': log(data.message ?? String(data)); break;
    case 'script.state':
      if (data.offline === true) {
        const request = offlineObservationRequest;
        if (!request || request.projectId !== state.projectId || data.projectId !== request.projectId ||
            data.operationId !== request.operationId || typeof data.runId !== 'string' || !data.runId ||
            request.runId && request.runId !== data.runId) break;
        if (data.running) {
          request.runId = data.runId;
          observationRun = { ...request, offline: true };
          break;
        }
        // Keep the last displayed result, but terminal or failed runs cannot update it again.
        offlineObservationRequest = null;
        if (observationRun?.offline && observationRun.runId === data.runId) observationRun = null;
      } else if (data.running) {
        offlineObservationRequest = null;
        const session = observationSession(state.status);
        observationRun = session ? { session, runId: data.runId ?? null } : null;
        break;
      }
      if (data.state === 'completed') log('Script completed.', 'ok');
      else if (data.state === 'failed') log(`Script failed: ${data.error || 'unknown error'}`, 'error');
      else if (data.state === 'stopped') log('Script stopped.', 'info');
      break;
    case 'script.observation':
      if (observationRun?.offline) {
        if (observationRun.projectId !== state.projectId || offlineObservationRequest?.operationId !== observationRun.operationId ||
            observationRun.runId !== data.runId) break;
      } else if (!memoryAttached() || !observationRun || observationRun.session !== observationSession(state.status) ||
          observationRun.runId !== (data.runId ?? null)) break;
      state.observations.set(data.key, data); renderObservations(); break;
    case 'session.exited':
      if (data.sessionId && state.status?.memory?.sessionId && data.sessionId !== state.status.memory.sessionId) break;
      offlineObservationRequest = observationRun = null;
      statusRevision++; setSessionStatus(null); renderStatus(); renderEditorState();
      log('The game session ended.', 'info'); void refreshStatus(); break;
    case 'worker.disconnected':
      if (event.data === 'memory') {
        offlineObservationRequest = observationRun = null;
        statusRevision++; setSessionStatus(null); renderStatus(); renderEditorState();
        log('The game session ended.', 'info');
      } else if (event.data === 'debug') log('The debugger connection ended.', 'info');
      void refreshStatus(); break;
    case 'maker.disconnected':
      backendEpoch++; statusRevision++; cancelProcessPicker?.(); hustle?.select(null);
      offlineObservationRequest = observationRun = null;
      log(`Maker backend stopped: ${data}`, 'error'); setSessionStatus(null);
      state.observations.clear(); renderObservations(); renderStatus(); renderEditorState(); break;
    case 'maker.log': if (typeof data === 'string' && data.trim()) log(data.trim(), 'info'); break;
    case 'maker.openProject': void selectProject(data); break;
    case 'maker.closeRequested':
      if (state.busy || projectDialogWorking) { toast('Wait for the current operation to finish before closing.'); void api.confirmClose(false); break; }
      void prepareLeave().then(async allowed => {
        if (allowed && window.makerAuthoringDrafts?.persistAll() === false) { toast('Could not preserve workspace edits. Save your work before closing.', true); allowed = false; }
        quitAllowed = allowed; if (allowed) { document.body.inert = true; clearTimeout(draftTimer); await draftWrite; }
        return api.confirmClose(allowed);
      }).catch(() => { quitAllowed = false; document.body.inert = false; return api.confirmClose(false); }); break;
    case 'maker.hotkey': if (attached() && data.projectId === state.projectId && !state.busy && !document.querySelector('dialog[open]')) void call('maker.control.hotkey', { projectId: data.projectId, controlId: data.controlId }).catch(() => {}); break;
    case 'control.state': {
      const control = project()?.controls.find(item => item.id === data.controlId);
      if (!control || !attached()) break;
      state.observations.set('control:' + data.controlId, { label: control.name, value: data.busy ? 'Applying…' : !data.stateKnown ? 'Unknown' : control.kind === 'ScriptToggle' ? `Last applied: ${data.enabled ? 'On' : 'Off'}` : data.error || data.value || (data.enabled ? 'Enabled' : 'Disabled') });
      renderObservations(); break;
    }
  }
}
function renderObservations() {
  const lockResults = isHustleProject(project()) && state.observations.has('yomi-mp-prediction');
  $('output-pane').classList.toggle('hustle-lock-results', lockResults);
  const entries = [...state.observations];
  if (lockResults) entries.sort(([a], [b]) => Number(b.startsWith('yomi-mp-')) - Number(a.startsWith('yomi-mp-')));
  $('observations').replaceChildren(...entries.map(([key, item]) => {
    const row = el('div', { class: 'observation', title: item.subject || '' }, el('span', {}, item.label), el('b', {}, item.value));
    row.dataset.key = key;
    return row;
  }));
}

let lastPreviewFrame = null;

function syncRenderOptionInputs(options) {
  const opts = options || window.TrainerDrawingOptions?.get() || { opacity: 1, scale: 1, espStyle: 'auto', outlines: true, showGrid: true, fpsCap: 60 };
  const opacityInput = $('render-opt-opacity'), opacityVal = $('render-opt-opacity-val');
  const scaleInput = $('render-opt-scale'), scaleVal = $('render-opt-scale-val');
  const styleSelect = $('render-opt-esp-style'), fpsSelect = $('render-opt-fps-cap');
  const outlinesCheck = $('render-opt-outlines'), gridCheck = $('render-opt-grid');
  if (opacityInput && document.activeElement !== opacityInput) opacityInput.value = String(Math.round(opts.opacity * 100));
  if (opacityVal) opacityVal.textContent = `${Math.round(opts.opacity * 100)}%`;
  if (scaleInput && document.activeElement !== scaleInput) scaleInput.value = String(Math.round(opts.scale * 100));
  if (scaleVal) scaleVal.textContent = `${opts.scale.toFixed(2)}×`;
  if (styleSelect) styleSelect.value = opts.espStyle || 'auto';
  if (fpsSelect) fpsSelect.value = String(opts.fpsCap ?? 60);
  if (outlinesCheck) outlinesCheck.checked = opts.outlines !== false;
  if (gridCheck) gridCheck.checked = opts.showGrid !== false;
}

function renderDrawingPreview(frame) {
  const card = $('drawing-preview-card');
  const canvas = $('internal-drawing-canvas');
  const meta = $('drawing-preview-meta');
  if (!card || !canvas) return;
  card.hidden = false;
  const normalized = frame || { width: 640, height: 360, lifetimeMilliseconds: 2000, commands: [] };
  lastPreviewFrame = normalized;
  const opts = window.TrainerDrawingOptions?.get() || { opacity: 1, scale: 1, espStyle: 'auto', outlines: true, showGrid: true, fpsCap: 60 };
  const cmdCount = Array.isArray(normalized.commands) ? normalized.commands.length : 0;
  const rendererName = normalized.renderer || 'DirectX 11';
  const cam = normalized.camera;
  const pos = normalized.playerPos;
  const camSummary = cam ? ` · FOV ${Math.round(cam.fovDeg)}°` : '';
  const posSummary = pos ? ` · pos (${Number(pos.x).toFixed(1)}, ${Number(pos.y).toFixed(1)}, ${Number(pos.z).toFixed(1)})` : '';
  if (cam) {
    const yawInput = $('draw-cam-yaw'), pitchInput = $('draw-cam-pitch');
    const yawVal = $('draw-cam-yaw-val'), pitchVal = $('draw-cam-pitch-val');
    if (yawInput && document.activeElement !== yawInput) yawInput.value = String(Math.round(cam.yawDeg || 0));
    if (pitchInput && document.activeElement !== pitchInput) pitchInput.value = String(Math.round(cam.pitchDeg || -4));
    if (yawVal) yawVal.textContent = `${Math.round(cam.yawDeg || 0)}°`;
    if (pitchVal) pitchVal.textContent = `${Math.round(cam.pitchDeg || -4)}°`;
  }
  let stats = null;
  if (window.TrainerDrawingEngine?.renderPreviewViewport) {
    stats = window.TrainerDrawingEngine.renderPreviewViewport(canvas, normalized, opts);
  }
  if (meta) {
    const styleLabel = opts.espStyle && opts.espStyle !== 'auto' ? ` · ${opts.espStyle}` : '';
    const timingLabel = stats && Number.isFinite(stats.elapsedMs) ? ` · ${stats.elapsedMs.toFixed(1)}ms` : '';
    meta.textContent = `${rendererName} · ${cmdCount} draw command${cmdCount === 1 ? '' : 's'}${styleLabel}${timingLabel}${camSummary}${posSummary}`;
  }
  requestAnimationFrame(() => editor?.layout?.());
}

let liveDrawingTimer = null;
function scheduleLiveDrawingPreview(extra = {}) {
  const card = $('drawing-preview-card');
  if (!card || card.hidden || !state.projectId || !models) return;
  clearTimeout(liveDrawingTimer);
  liveDrawingTimer = setTimeout(() => { void refreshDrawingPreview(extra); }, 70);
}

async function refreshDrawingPreview(extra = {}) {
  if (!state.projectId || !models) return;
  try {
    const res = await call('maker.drawing.preview', {
      projectId: state.projectId,
      code: activeCode(),
      parameters: state.draft?.parameters || [],
      inputs: readParameterInputs(),
      ...(extra.cameraOverride ? { cameraOverride: extra.cameraOverride } : {}),
      ...(extra.posNudge ? { posNudge: extra.posNudge } : {})
    }, { quiet: true });
    renderDrawingPreview(res?.drawingFrame || { width: 640, height: 360, lifetimeMilliseconds: 2000, commands: [] });
  } catch (error) {
    log(error.message || 'Could not refresh drawing preview.', 'error');
  }
}

function openDslQuickReference() {
  const dialog = $('workspace-dialog'), content = $('workspace-dialog-content');
  const currentGameKey = project()?.gameKey || 'game';
  const sections = [
    {
      title: 'Position — pos',
      desc: 'Read or warp local player world coordinates in one line.',
      items: [
        { code: 'pos.forward(12f);', note: 'Warp forward along camera look direction' },
        { code: 'pos.add(0f, 15f, 0f);', note: 'Lift player vertically by +15 units' },
        { code: 'pos.set(120f, 64f, -40f);', note: 'Teleport directly to world coordinates' }
      ]
    },
    {
      title: 'Camera — camera',
      desc: 'Adjust FOV, detach FreeCam, or project 3D coordinates to 2D.',
      items: [
        { code: 'camera.fov = 100;', note: 'Override vertical field of view (30°–130°)' },
        { code: 'camera.freeCam(true);', note: 'Detach camera for free exploration' },
        { code: 'var pt = camera.worldToScreen(pos);', note: 'Project 3D world point to 2D screen' }
      ]
    },
    {
      title: 'Internal Drawing — draw',
      desc: 'Render ESP boxes, corner boxes, health/progress bars, polygons, tracers, crosshairs, and HUD pills.',
      items: [
        { code: 'draw.esp(world.nearest("enemy"), "#EF4444", showHealth: true, showTracer: true);', note: 'One-line 3D ESP + HP bar + snapline' },
        { code: 'draw.crosshair(10, "#22C55E", 4);', note: 'Outlined center-screen tactical crosshair' },
        { code: 'draw.text(14, 14, $"POS ({pos.x:F1}, {pos.y:F1}, {pos.z:F1}) · FOV {camera.fov:F0}°", "#F8FAFC", 12);', note: 'Contrast-backed HUD readout' },
        { code: 'Draw.ProgressBar(16, 48, 180, 12, 75, 100, "#38BDF8", "Stamina");', note: 'Labeled HUD progress bar' }
      ]
    },
    {
      title: 'Iterate Everything & Transform Results',
      desc: 'Loop over all project items, live Unreal/Glacier objects, or paged collections and pipe results into any action.',
      items: [
        { code: 'var matches = Collect(game.Project.All(), entry => entry, entry => entry.Name.Contains("Health", StringComparison.OrdinalIgnoreCase));\nmatches.Apply((item, i) => Log($"{i + 1}. [{item.Kind}] {item.Name}"));', note: 'Iterate all discovered items & filter/transform results' },
        { code: 'var actors = game.AllObjects("Character");\nForEach(actors, (actor, i) => Log($"{i}: {actor.Name}"), continueOnError: true);', note: 'Auto-paginate all live Unreal objects & run custom logic' },
        { code: 'var all = IteratePages((offset, limit) => collection.Page(offset, limit), pageSize: 64);\nLog($"Collected {all.Count} total entries.");', note: 'Auto-paginate any paged API into a full list' }
      ]
    },
    {
      title: 'Concise Inputs & Update-Proof Helpers',
      desc: 'Write shorter scripts that stay compatible across game patches.',
      items: [
        { code: 'var fov = slider("fov", 90, 60, 120, 5, "Camera FOV");', note: 'Shorthand for Inputs.Slider<int>' },
        { code: 'var show = toggle("esp", true, "Show ESP");', note: 'Shorthand for Inputs.Toggle' },
        { code: `#r "trainer-helper:auto:${currentGameKey}"`, note: 'Auto-rebinds helper symbols on game updates' }
      ]
    }
  ];

  const grid = el('div', { class: 'dsl-guide-grid' }, ...sections.map(sec =>
    el('div', { class: 'dsl-guide-card' },
      el('h3', {}, sec.title),
      el('p', { class: 'muted' }, sec.desc),
      ...sec.items.map(item =>
        el('div', { class: 'dsl-snippet-row' },
          el('div', { class: 'dsl-snippet-meta' },
            el('code', { class: 'dsl-snippet-code' }, item.code),
            el('span', { class: 'dsl-snippet-desc' }, item.note)
          ),
          el('button', {
            type: 'button',
            class: 'small',
            onclick: () => {
              dialog.close();
              if (state.draft && SCRIPT_KINDS.has(editorKind())) {
                insertTextAtCursor(item.code + '\n');
                toast('Inserted snippet into editor.');
              } else {
                void api.copyText(item.code);
                toast('Copied snippet to clipboard.');
              }
            }
          }, 'Insert')
        )
      )
    )
  ));

  content.replaceChildren(
    el('section', { class: 'dsl-guide-dialog', 'data-testid': 'dsl-guide-dialog' },
      el('h2', {}, 'Scripting keywords & internal drawing guide'),
      el('p', { class: 'muted' }, 'Click Insert on any snippet to drop it directly at your cursor in the C# editor.'),
      grid
    )
  );
  dialog.showModal();
}

function openCommandPalette() {
  if (state.busy && !cancelProcessPicker) return;
  const dialog = $('workspace-dialog'), content = $('workspace-dialog-content');
  const activeProj = project();
  const entries = [];

  if (activeProj) {
    entries.push(
      { group: 'Action', title: 'New module from template', subtitle: 'Choose from 10 game-aware & Drawing templates', run: () => void openModuleCreatorDialog() },
      { group: 'Action', title: 'Helper DLL generator', subtitle: 'View C# API surface or rebuild helper DLL', run: () => void busy($('configure-helper'), openHelperGeneratorDialog) },
      { group: 'Action', title: 'Open DSL keyword & drawing reference', subtitle: 'pos, camera, draw, slider, toggle snippets', run: () => openDslQuickReference() },
      { group: 'Tool', title: 'Build & mod bundler', subtitle: 'Real-time Gradle compile progress & update-proof EXE', run: () => activateTool('portable') },
      { group: 'Tool', title: 'Project overview & update-proof export', subtitle: 'Simulate game update, publish, or download package', run: () => activateTool('project') },
      { group: 'Tool', title: 'Trainer workshop', subtitle: 'Edit C# modules, shortcuts, and internal drawing', run: () => activateTool('studio') },
      { group: 'Tool', title: 'Action composer', subtitle: 'Build visual On/Off modules without boilerplate', run: () => activateTool('composer') },
      { group: 'Tool', title: 'Memory scanner', subtitle: 'Scan live values and save pointer recipes', run: () => activateTool('memory') },
      { group: 'Tool', title: 'Game API inspector', subtitle: 'Browse discovered fields, methods, and collections', run: () => activateTool('api') }
    );
    if (state.draft && SCRIPT_KINDS.has(editorKind())) {
      entries.push(
        { group: 'Editor', title: 'Run script offline', subtitle: 'Execute current script & refresh drawing viewport', run: () => void busy($('run-offline'), () => run({ offline: true })) },
        { group: 'Editor', title: 'Compile current script', subtitle: 'Validate C# & shorthand DSL syntax', run: () => void busy($('compile'), compile) },
        { group: 'Editor', title: 'Format current script', subtitle: 'Clean up indentation and spacing', run: () => $('format-script').click() },
        { group: 'Editor', title: 'Insert Iterate & Transform snippet', subtitle: 'Loop over all items/objects with Collect & ForEach', run: () => $('insert-iterate').click() },
        { group: 'Editor', title: 'Toggle Internal drawing viewport', subtitle: 'Show or hide the live 3D drawing canvas & render options', run: () => $('toggle-drawing-preview').click() }
      );
    }
    for (const ctrl of activeProj.controls || []) {
      entries.push({
        group: 'Module',
        title: ctrl.name,
        subtitle: `${ctrl.kind}${ctrl.hotkey ? ' · ' + ctrl.hotkey : ''} · ${activeProj.displayName}`,
        run: () => {
          activateTool('studio');
          if (confirmDiscard()) openDraft(structuredClone(ctrl), ctrl);
        }
      });
    }
  }

  for (const prof of state.library?.profiles || []) {
    if (prof.archived) continue;
    entries.push({
      group: 'Game',
      title: prof.displayName,
      subtitle: `${prof.controls?.length || 0} modules · ${prof.runtimeLabel || 'Trainer project'}`,
      run: () => void selectProject(prof.id)
    });
  }

  let selectedIdx = 0;
  let filtered = entries.slice(0, 14);
  const input = el('input', {
    type: 'search',
    class: 'cmd-palette-input',
    placeholder: 'Jump to a game, module, tool, or action…',
    'aria-label': 'Command palette search',
    'data-testid': 'command-palette-input'
  });
  const list = el('div', { class: 'cmd-palette-list', role: 'listbox', 'data-testid': 'command-palette-list' });

  function runSelected(idx) {
    const item = filtered[idx];
    if (!item) return;
    dialog.close();
    item.run();
  }

  function renderList() {
    const q = input.value.trim().toLowerCase();
    filtered = (q
      ? entries.filter(e => `${e.group} ${e.title} ${e.subtitle}`.toLowerCase().includes(q))
      : entries
    ).slice(0, 16);
    if (selectedIdx >= filtered.length) selectedIdx = Math.max(0, filtered.length - 1);

    if (filtered.length === 0) {
      list.replaceChildren(el('p', { class: 'muted cmd-palette-empty' }, 'No matching games, modules, or actions.'));
      return;
    }

    list.replaceChildren(...filtered.map((item, idx) =>
      el('button', {
        type: 'button',
        role: 'option',
        class: `cmd-palette-item${idx === selectedIdx ? ' selected' : ''}`,
        'aria-selected': String(idx === selectedIdx),
        onclick: () => runSelected(idx)
      },
        el('span', { class: 'cmd-palette-badge' }, item.group),
        el('div', { class: 'cmd-palette-text' },
          el('strong', { class: 'cmd-palette-title' }, item.title),
          el('span', { class: 'cmd-palette-sub' }, item.subtitle)
        )
      )
    ));
  }

  input.oninput = () => { selectedIdx = 0; renderList(); };
  input.onkeydown = event => {
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      if (filtered.length) { selectedIdx = (selectedIdx + 1) % filtered.length; renderList(); }
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      if (filtered.length) { selectedIdx = (selectedIdx - 1 + filtered.length) % filtered.length; renderList(); }
    } else if (event.key === 'Enter') {
      event.preventDefault();
      runSelected(selectedIdx);
    }
  };

  content.replaceChildren(
    el('section', { class: 'cmd-palette', 'data-testid': 'command-palette' },
      el('h2', {}, 'Quick jump'),
      input,
      list,
      el('p', { class: 'muted cmd-palette-hint' }, '↑ / ↓ navigate · Enter open · Esc close')
    )
  );
  renderList();
  dialog.showModal();
  input.focus();
}

// ---------- new project dialog ----------
let projectDialogVersion = 0, projectDialogWorking = false;
function openProjectDialog() {
  if (projectDialogWorking || state.busy || state.portableBuilding) return;
  projectDialogVersion++;
  $('project-dialog-name').value = ''; $('project-dialog-path').value = ''; $('project-dialog-error').textContent = '';
  $('project-dialog').showModal();
}
$('project-dialog-browse').addEventListener('click', async () => {
  const version = projectDialogVersion;
  try {
    const file = await api.chooseExecutable();
    if (!file || version !== projectDialogVersion || !$('project-dialog').open || projectDialogWorking) return;
    $('project-dialog-path').value = file;
    if (!$('project-dialog-name').value) $('project-dialog-name').value = file.split(/[\\/]/).pop().replace(/\.(exe|dll)$/i, '');
  } catch (error) { if (version === projectDialogVersion) $('project-dialog-error').textContent = error.message; }
});
$('project-dialog-processes').addEventListener('click', async () => {
  const version = projectDialogVersion, epoch = backendEpoch, button = $('project-dialog-processes');
  button.disabled = true;
  const current = () => version === projectDialogVersion && epoch === backendEpoch && $('project-dialog').open && !projectDialogWorking;
  try {
    const processes = (await call('maker.processes')).filter(item => item.executablePath);
    if (!current()) return;
    const pid = await chooseProcess(processes);
    if (!current()) return;
    const process = processes.find(item => item.processId === pid);
    if (process) { $('project-dialog-path').value = process.executablePath; if (!$('project-dialog-name').value) $('project-dialog-name').value = process.name; }
  } catch (error) { if (current()) $('project-dialog-error').textContent = error.message; }
  finally { if (version === projectDialogVersion) button.disabled = projectDialogWorking; }
});
// Cancel is a plain button so Enter submits through Create, the dialog's default button.
$('project-dialog-cancel').addEventListener('click', () => { if (!projectDialogWorking) $('project-dialog').close(); });
$('project-dialog').addEventListener('close', () => { projectDialogVersion++; $('project-dialog-processes').disabled = projectDialogWorking; });
$('project-dialog').addEventListener('cancel', event => { if (projectDialogWorking) event.preventDefault(); });
$('project-dialog-create').addEventListener('click', async event => {
  event.preventDefault();
  if (projectDialogWorking || !$('project-dialog').open) return;
  const displayName = $('project-dialog-name').value.trim(), executablePath = $('project-dialog-path').value;
  if (!displayName || !executablePath) { $('project-dialog-error').textContent = 'Enter a name and choose the game executable.'; return; }
  projectDialogWorking = true;
  const controls = [...$('project-dialog').querySelectorAll('input,button')];
  controls.forEach(control => { control.disabled = true; });
  try {
    const profile = await call('maker.createProject', { displayName, executablePath }, { quiet: true });
    replaceProject(profile); $('project-dialog').close(); renderProjects(); await selectProject(profile.id);
  } catch (error) { $('project-dialog-error').textContent = error.message; }
  finally { projectDialogWorking = false; controls.forEach(control => { control.disabled = false; }); }
});

// ---------- wiring ----------
function wire() {
  $('library-nav').onclick = showLibrary;
  $('open-command-palette').onclick = openCommandPalette;
  $('project-search').oninput = renderLibrary;
  $('library-archived').onchange = renderLibrary;
  $('new-project').onclick = openProjectDialog;
  $('reload').onclick = async () => { if (await prepareLeave()) await busy($('reload'), () => loadLibrary('maker.reload', { resetEditor: true })); };
  $('import-project').onclick = importProject;
  $('workspace-dialog-close').onclick = () => $('workspace-dialog').close();
  $('workspace-dialog').addEventListener('cancel', event => { if (state.busy && !cancelProcessPicker) event.preventDefault(); });
  $('launch').onclick = () => busy($('launch'), () => isHustleProject(project()) ? hustle.connect() :
    call('maker.launch', { projectId: state.projectId }).then(result => log(result.message, 'info')));
  $('attach').onclick = () => busy($('attach'), attach);
  $('detach').onclick = () => busy($('detach'), async () => { const epoch = backendEpoch; statusRevision++; const status = await call('maker.detach'); if (epoch !== backendEpoch) return; statusRevision++; setSessionStatus(status); await updateHotkeys(); log('Detached.', 'info'); });
  $('helper').onclick = () => busy($('helper'), () => createHelper());
  $('configure-helper').onclick = () => busy($('configure-helper'), openHelperGeneratorDialog);
  $('inspect-helper').onclick = () => busy($('inspect-helper'), showHelperMembers);
  $('network-methods').onclick = () => activateTool('network');
  $('id-lookup').onclick = () => activateTool('ids');
  $('helper-cancel').onclick = () => void cancelHelper();
  $('saved-drafts').onclick = () => busy($('saved-drafts'), showSavedDrafts);
  $('new-from-template').onclick = () => void openModuleCreatorDialog();
  $('empty-new-module').onclick = () => void openModuleCreatorDialog();
  $('empty-configure-helper').onclick = () => busy($('empty-configure-helper'), openHelperGeneratorDialog);
  $('control-search').oninput = renderControls;
  $('new-control').onclick = newControl;
  $('duplicate-control').onclick = () => { if (state.draft && confirmDiscard()) { const copy = structuredClone(collectDraft()); copy.id = uuid(); copy.name += ' (copy)'; copy.hotkey = ''; openDraft(copy, null); } };
  for (const [id, direction] of [['control-up', -1], ['control-down', 1]]) $(id).onclick = () => busy($(id), async () => { if (!state.saved) return; replaceProject(await call('maker.control.move', { projectId: state.projectId, controlId: state.saved.id, direction })); renderControls(); });
  $('resolve-recipe').onclick = () => busy($('resolve-recipe'), async () => { $('recipe-result').textContent = JSON.stringify(await call('maker.memory.resolve', { projectId: state.projectId, sessionId: state.status?.memory?.sessionId, recipe: collectDraft().recipe }), null, 2); });
  $('test-control').onclick = () => busy($('test-control'), async () => { if (!state.saved) { toast('Save the control before testing.', true); return; } $('recipe-result').textContent = JSON.stringify(await call('maker.control.activate', { projectId: state.projectId, controlId: state.saved.id }), null, 2); });
  $('disable-control').onclick = () => call('maker.control.disable', { projectId: state.projectId, controlId: state.saved?.id }).catch(() => {});
  $('save').onclick = () => busy($('save'), saveControl);
  $('compile').onclick = () => busy($('compile'), compile);
  $('run').onclick = () => busy($('run'), run);
  $('run-offline').onclick = () => busy($('run-offline'), () => run({ offline: true }));
  $('stop').onclick = () => call('maker.stop').catch(() => {});
  $('delete').onclick = () => busy($('delete'), deleteControl);
  $('clear-output').onclick = () => { $('output').replaceChildren(); $('diagnostics').replaceChildren(); state.observations.clear(); renderObservations(); };
  $('tab-on').onclick = () => setTab('on'); $('tab-off').onclick = () => setTab('off');
  for (const id of ['control-name', 'control-hotkey', 'control-timeout']) $(id).addEventListener('input', renderEditorState);
  $('control-kind').addEventListener('change', () => { renderEditorState(); scheduleInputPreview(); });
  $('insert-text-input').onclick = () => insertScriptInput('text');
  $('insert-number-input').onclick = () => insertScriptInput('number');
  $('insert-slider-input').onclick = () => insertScriptInput('slider');
  $('insert-toggle-input').onclick = () => insertScriptInput('toggle');
  $('insert-choice-input').onclick = () => insertScriptInput('choice');
  $('insert-pos-keyword').onclick = () => insertTextAtCursor('pos.forward(12f); // Shorthand: pos.x, pos.y, pos.z, pos.set(x, y, z), pos.add(dx, dy, dz)\n');
  $('insert-camera-keyword').onclick = () => insertTextAtCursor('camera.fov = 95;\ncamera.freeCam(true); // Shorthand: camera.pos, camera.yaw, camera.pitch, camera.worldToScreen(pos)\n');
  $('insert-draw-esp').onclick = () => insertTextAtCursor('draw.clear();\ndraw.esp(world.nearest("enemy"), "#EF4444", showHealth: true, showTracer: true);\n');
  $('insert-draw-crosshair').onclick = () => insertTextAtCursor('draw.crosshair(10, "#22C55E", 4);\n');
  $('insert-draw-text').onclick = () => insertTextAtCursor('draw.text(14, 14, $"POS ({pos.x:F1}, {pos.y:F1}, {pos.z:F1}) · FOV {camera.fov:F0}°", "#F8FAFC", 12);\n');
  $('insert-iterate').onclick = () => insertTextAtCursor(
    '// Iterate through every item/object and pipe the results into any custom action:\n' +
    'var results = Collect(game.Project.All(), entry => new { entry.Kind, entry.Name, entry.ResourcePath })\n' +
    '    .Filter(item => !string.IsNullOrWhiteSpace(item.Name))\n' +
    '    .Apply((item, index) =>\n' +
    '    {\n' +
    '        if (index < 20) Log($"{index + 1}. [{item.Kind}] {item.Name}");\n' +
    '    }, continueOnError: true);\n' +
    'ReportState("iterate.count", "Matched items", results.Count.ToString());\n'
  );
  $('insert-report-state').onclick = () => insertTextAtCursor('ReportState("custom.status", "Status", "Ready", "Local player");\n');
  $('insert-log').onclick = () => insertTextAtCursor('Log("Action completed.");\n');
  $('format-script').onclick = () => busy($('format-script'), async () => {
    const model = activeModel();
    const res = await call('maker.script.format', { code: model.getValue() }, { quiet: true });
    if (typeof res?.code === 'string') {
      model.setValue(res.code);
      toast('Script formatted cleanly.');
    }
  });
  $('toggle-drawing-preview').onclick = () => {
    const card = $('drawing-preview-card');
    if (card.hidden) {
      card.hidden = false;
      requestAnimationFrame(() => editor?.layout?.());
      void refreshDrawingPreview();
    } else {
      card.hidden = true;
      requestAnimationFrame(() => editor?.layout?.());
    }
  };
  $('refresh-drawing-preview').onclick = () => void refreshDrawingPreview();
  $('clear-drawing-preview').onclick = () => renderDrawingPreview({ width: 640, height: 360, lifetimeMilliseconds: 2000, commands: [] });
  $('close-drawing-preview').onclick = () => { $('drawing-preview-card').hidden = true; requestAnimationFrame(() => editor?.layout?.()); };
  $('open-dsl-guide').onclick = openDslQuickReference;
  syncRenderOptionInputs();
  window.TrainerDrawingOptions?.subscribe(opts => {
    syncRenderOptionInputs(opts);
    const card = $('drawing-preview-card');
    if (card && !card.hidden && lastPreviewFrame) renderDrawingPreview(lastPreviewFrame);
  });
  $('render-opt-opacity')?.addEventListener('input', event => {
    const pct = Number(event.currentTarget.value);
    if ($('render-opt-opacity-val')) $('render-opt-opacity-val').textContent = `${pct}%`;
    window.TrainerDrawingOptions?.update({ opacity: pct / 100 });
  });
  $('render-opt-scale')?.addEventListener('input', event => {
    const pct = Number(event.currentTarget.value);
    if ($('render-opt-scale-val')) $('render-opt-scale-val').textContent = `${(pct / 100).toFixed(2)}×`;
    window.TrainerDrawingOptions?.update({ scale: pct / 100 });
  });
  $('render-opt-esp-style')?.addEventListener('change', event => {
    window.TrainerDrawingOptions?.update({ espStyle: event.currentTarget.value });
  });
  $('render-opt-fps-cap')?.addEventListener('change', event => {
    window.TrainerDrawingOptions?.update({ fpsCap: Number(event.currentTarget.value) });
  });
  $('render-opt-outlines')?.addEventListener('change', event => {
    window.TrainerDrawingOptions?.update({ outlines: event.currentTarget.checked });
  });
  $('render-opt-grid')?.addEventListener('change', event => {
    window.TrainerDrawingOptions?.update({ showGrid: event.currentTarget.checked });
  });
  $('render-opt-reset')?.addEventListener('click', () => {
    window.TrainerDrawingOptions?.reset();
    toast('Render options reset to defaults.');
  });
  $('draw-cam-yaw').oninput = event => {
    const yawDeg = Number(event.currentTarget.value);
    $('draw-cam-yaw-val').textContent = `${yawDeg}°`;
    scheduleLiveDrawingPreview({ cameraOverride: { yawDeg } });
  };
  $('draw-cam-pitch').oninput = event => {
    const pitchDeg = Number(event.currentTarget.value);
    $('draw-cam-pitch-val').textContent = `${pitchDeg}°`;
    scheduleLiveDrawingPreview({ cameraOverride: { pitchDeg } });
  };
  $('draw-pos-step').onclick = () => void refreshDrawingPreview({ posNudge: { forward: 4 } });
  $('draw-pos-reset').onclick = () => void refreshDrawingPreview({ posNudge: { reset: true } });
  $('parameter-inputs').addEventListener('input', () => scheduleLiveDrawingPreview());
  $('parameter-inputs').addEventListener('change', () => scheduleLiveDrawingPreview());
  const toggleOutputBtn = $('toggle-output-pane');
  if (toggleOutputBtn) {
    toggleOutputBtn.onclick = () => {
      const pane = $('output-pane');
      if (!pane) return;
      const collapsed = pane.classList.toggle('collapsed');
      toggleOutputBtn.textContent = collapsed ? 'Expand' : 'Collapse';
      toggleOutputBtn.setAttribute('aria-expanded', String(!collapsed));
      requestAnimationFrame(() => editor?.layout?.());
    };
  }
  const toolMenus = [...document.querySelectorAll('.tool-menu')];
  for (const menu of toolMenus) {
    menu.addEventListener('toggle', () => {
      if (menu.open) {
        for (const other of toolMenus) if (other !== menu) other.open = false;
      }
    });
    menu.addEventListener('click', event => {
      if (event.target.closest('.tool-menu-item')) menu.open = false;
    });
  }
  document.addEventListener('click', event => {
    for (const menu of toolMenus) {
      if (menu.open && !menu.contains(event.target)) menu.open = false;
    }
  });
  for (const node of $('recipe-editor').querySelectorAll('input,select')) node.addEventListener('input', renderEditorState);
  window.addEventListener('keydown', event => {
    if (event.defaultPrevented || event.repeat) return;
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
      event.preventDefault();
      if ($('workspace-dialog').open && $('workspace-dialog-content').querySelector('.cmd-palette')) {
        $('workspace-dialog').close();
      } else if (!$('workspace-dialog').open) {
        openCommandPalette();
      }
      return;
    }
    if (state.libraryVisible || state.activeTool !== 'studio' || document.querySelector('dialog[open]')) return;
    if (event.ctrlKey && event.key.toLowerCase() === 's' && state.draft) { event.preventDefault(); void busy($('save'), saveControl); }
    if (event.key === 'F5' && !event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && state.draft && SCRIPT_KINDS.has(editorKind()) && attached()) { event.preventDefault(); void busy($('run'), run); }
  });
  window.addEventListener('beforeunload', event => { if (!quitAllowed && isDirty()) { event.preventDefault(); event.returnValue = ''; } });
}

// ---------- workbench and raw control authoring ----------
const rawFields = ['control-name', 'control-kind', 'control-hotkey', 'control-timeout', 'recipe-value-kind', 'recipe-value', 'recipe-kind', 'recipe-module', 'recipe-address', 'recipe-offset', 'recipe-pointers', 'recipe-pattern', 'recipe-pattern-offset', 'recipe-relative', 'recipe-min', 'recipe-max', 'recipe-step', 'recipe-interval'];
let draftTimer, draftWrite = Promise.resolve();
function captureRawFields() {
  const fields = Object.fromEntries(rawFields.map(id => [id, $(id).type === 'checkbox' ? String($(id).checked) : $(id).value]));
  fields['control-kind'] = editorKind();
  fields.script = models.on.getValue(); fields.disableScript = models.off.getValue();
  return fields;
}
function captureRawDraft() {
  return { schemaVersion: 2, profileId: state.projectId, identity: structuredClone(state.draft), fields: captureRawFields() };
}
function restoreDraft(recovered) {
  if (recovered.profileId !== state.projectId) throw new Error('This draft belongs to another project.');
  const fields = { ...recovered.fields };
  const aliases = { ControlName: 'control-name', ControlKindBox: 'control-kind', ControlHotkey: 'control-hotkey', ControlTimeout: 'control-timeout',
    ControlValueType: 'recipe-value-kind', ControlValue: 'recipe-value', RecipeKind: 'recipe-kind', RecipeModule: 'recipe-module',
    RecipeOffsets: 'recipe-pointers', RecipePattern: 'recipe-pattern', RecipePatternOffset: 'recipe-pattern-offset', RecipeRelative32: 'recipe-relative',
    ControlMin: 'recipe-min', ControlMax: 'recipe-max', ControlStep: 'recipe-step', ControlInterval: 'recipe-interval', ScriptEditor: 'script', ScriptOffEditor: 'disableScript' };
  for (const [classic, electron] of Object.entries(aliases)) if (fields[electron] == null && fields[classic] != null) fields[electron] = fields[classic];
  const address = (fields['recipe-kind'] || recovered.identity.recipe.kind) === 'Absolute' ? 'recipe-address' : 'recipe-offset';
  if (fields[address] == null && fields.RecipeAddress != null) fields[address] = fields.RecipeAddress;
  const identity = structuredClone(recovered.identity);
  if (['Script', 'ScriptToggle', 'Button', 'Toggle', 'Slider', 'Watch'].includes(fields['control-kind'])) identity.kind = fields['control-kind'];
  if (fields.VisualActionDefinition) identity.actionDefinition = JSON.parse(fields.VisualActionDefinition);
  if (fields.ActionParameters) identity.parameters = JSON.parse(fields.ActionParameters);
  openDraft(identity, project().controls.find(item => item.id === identity.id) || null);
  restoringDraft = true;
  try {
    for (const [key, value] of Object.entries(fields)) {
      if (key === 'script') models.on.setValue(value);
      else if (key === 'disableScript') models.off.setValue(value);
      else if (rawFields.includes(key)) {
        const field = $(key);
        if (field.type === 'checkbox') field.checked = value.toLowerCase() === 'true';
        else {
          field.value = value;
          // HTML number controls discard incomplete text recovered from classic Maker.
          if (field.type === 'number' && field.value !== value) { field.type = 'text'; field.inputMode = 'decimal'; field.value = value; }
        }
      }
    }
  } finally { restoringDraft = false; }
  renderEditorState(); scheduleDraft(); scheduleInputPreview();
}
async function showSavedDrafts() {
  const projectId = state.projectId;
  if (!projectId) return;
  const snapshots = await call('maker.draft.list', { projectId });
  if (state.projectId !== projectId) return;
  const dialog = $('workspace-dialog');
  $('workspace-dialog-content').replaceChildren(el('h2', {}, 'Saved drafts'),
    el('p', { class: 'muted' }, 'Unfinished edits preserved before opening a helper starter. Resuming keeps your current edits too.'),
    ...(snapshots.length ? snapshots.map(snapshot => el('div', { class: 'test-control-card' },
      el('div', {}, el('b', {}, snapshot.name), el('div', { class: 'muted' }, new Date(snapshot.savedAt).toLocaleString())),
      el('button', { onclick: event => void busy(event.currentTarget, async () => {
        if (state.projectId !== projectId) return;
        const recovered = await call('maker.draft.load', { projectId, snapshotId: snapshot.id });
        clearTimeout(draftTimer); await draftWrite;
        if (isDirty()) await call('maker.draft.snapshot', captureRawDraft());
        restoreDraft(recovered);
        clearTimeout(draftTimer);
        await call('maker.control.draftSave', captureRawDraft());
        dialog.close(); state.helperFocus = true;
        log('Resumed your unfinished edits. Save the control when ready.', 'info');
      }) }, 'Resume previous edits'))) : [el('p', {}, 'No saved drafts yet.')]));
  dialog.showModal();
}
function scheduleDraft() {
  clearTimeout(draftTimer);
  if (restoringDraft || state.helperJob || !state.draft || !isDirty()) return;
  draftTimer = setTimeout(() => {
    if (!state.draft || !isDirty()) return;
    const draft = captureRawDraft();
    draftWrite = draftWrite.then(() => call('maker.control.draftSave', draft, { quiet: true })).catch(error => log('Could not preserve draft: ' + error.message, 'error'));
  }, 600);
}
function setRecipeFields(control) {
  const recipe = control.recipe || {};
  const values = { 'recipe-value-kind': control.valueKind || 'Int32', 'recipe-value': control.value ?? '100', 'recipe-kind': recipe.kind || 'Absolute', 'recipe-module': recipe.module || '',
    'recipe-address': recipe.address || 0, 'recipe-offset': recipe.offset || 0, 'recipe-pointers': (recipe.pointerOffsets || []).join(', '), 'recipe-pattern': recipe.pattern || '',
    'recipe-pattern-offset': recipe.patternOffset || 0, 'recipe-min': control.minimum ?? 0, 'recipe-max': control.maximum ?? 100, 'recipe-step': control.step ?? 1, 'recipe-interval': control.intervalMs || 100 };
  for (const [id, value] of Object.entries(values)) $(id).value = String(value);
  $('recipe-relative').checked = !!recipe.patternRelative32; $('recipe-result').textContent = '';
}
function integerText(value, unsigned = false) {
  let parsed;
  try { const text = value.trim() || '0'; parsed = /^-0x/i.test(text) ? -BigInt(text.slice(1)) : BigInt(text); }
  catch { throw new Error('Enter a decimal or hexadecimal integer for the address and offsets.'); }
  if (parsed < (unsigned ? 0n : -(1n << 63n)) || parsed > (unsigned ? (1n << 64n) - 1n : (1n << 63n) - 1n)) throw new Error('An address or offset exceeds its 64-bit range.');
  // JSON numeric strings retain 64-bit precision through the C# Web serializer.
  return parsed <= BigInt(Number.MAX_SAFE_INTEGER) && parsed >= BigInt(Number.MIN_SAFE_INTEGER) ? Number(parsed) : parsed.toString();
}
function collectRecipe() {
  const previous = state.draft.recipe || {};
  const kind = $('recipe-kind').value;
  return { valueKind: $('recipe-value-kind').value, value: $('recipe-value').value,
    minimum: Number($('recipe-min').value), maximum: Number($('recipe-max').value), step: Number($('recipe-step').value), intervalMs: Number($('recipe-interval').value),
    recipe: { ...previous, kind, address: integerText($('recipe-address').value, true), offset: integerText($('recipe-offset').value), module: $('recipe-module').value.trim(),
      pointerOffsets: $('recipe-pointers').value.split(',').filter(value => value.trim()).map(value => integerText(value)), pattern: $('recipe-pattern').value.trim(),
      patternOffset: integerText($('recipe-pattern-offset').value), patternRelative32: $('recipe-relative').checked,
      sessionId: kind === 'Absolute' ? previous.sessionId || (attached() ? state.status.memory.sessionId : null) : null } };
}
function insertScriptInput(kind) {
  if (state.busy || !state.draft || !SCRIPT_KINDS.has(editorKind())) return;
  const model = state.tab === 'on' ? models.on : models.off;
  const source = model.getValue(), allSource = models.on.getValue() + '\n' + models.off.getValue();
  const base = kind === 'text' ? 'text' : kind === 'toggle' ? 'enabled' : kind === 'choice' ? 'mode' : 'amount';
  let name = base, suffix = 2;
  while (new RegExp(`\\b${name}\\b`).test(allSource)) name = base + suffix++;
  const expression = kind === 'text' ? `Inputs.Text("${name}", "", label: "Text")` : kind === 'toggle'
    ? `Inputs.Toggle("${name}", true, label: "Enabled")` : kind === 'choice'
    ? `Inputs.Choice("${name}", "Normal", new[] { "Normal", "Fast" }, label: "Mode")` : kind === 'number'
    ? `Inputs.Number<int>("${name}", 100, label: "Amount")` : `Inputs.Slider("${name}", 100, 0, 1000, 1, label: "Amount")`;
  const eol = source.includes('\r\n') ? '\r\n' : '\n';
  // Keep references, imports, and introductory comments above executable declarations.
  let offset = 0, blockComment = false, conditionalDepth = 0, conditionalStart = 0;
  for (const line of source.split(/(?<=\n)/)) {
    const trimmed = line.trim();
    if (conditionalDepth) {
      if (/^#if\b/.test(trimmed)) conditionalDepth++;
      else if (/^#endif\b/.test(trimmed)) conditionalDepth--;
      offset += line.length; continue;
    }
    if (blockComment) { offset += line.length; if (trimmed.includes('*/')) blockComment = false; continue; }
    if (trimmed.startsWith('/*')) { offset += line.length; blockComment = !trimmed.includes('*/'); continue; }
    if (/^#if\b/.test(trimmed)) { conditionalStart = offset; conditionalDepth = 1; offset += line.length; continue; }
    if (!trimmed || /^(?:#|using\b|\/\/)/.test(trimmed)) { offset += line.length; continue; }
    break;
  }
  if (conditionalDepth) offset = conditionalStart;
  const text = (offset > 0 && source[offset - 1] !== '\n' ? eol : '') + `var ${name} = ${expression};${eol}`;
  const before = source.slice(0, offset), position = model.getPositionAt?.(offset) || { lineNumber: before.split('\n').length, column: before.length - before.lastIndexOf('\n') };
  editor.pushUndoStop?.();
  if (editor.executeEdits) editor.executeEdits('script-input', [{ range: { startLineNumber: position.lineNumber, startColumn: position.column, endLineNumber: position.lineNumber, endColumn: position.column }, text, forceMoveMarkers: true }]);
  else model.setValue(before + text + source.slice(offset));
  editor.pushUndoStop?.(); editor.setPosition?.(position); editor.revealLineInCenter?.(position.lineNumber); editor.focus?.();
  scheduleInputPreview();
}
function insertTextAtCursor(snippet) {
  if (state.busy) return;
  if (!state.draft || !SCRIPT_KINDS.has(editorKind())) {
    const helper = state.helpers.get(state.projectId);
    const base = helper?.artifactId ? `#r "trainer-helper:${helper.artifactId}"\nCancellation.ThrowIfCancellationRequested();\n` : 'Cancellation.ThrowIfCancellationRequested();\n';
    openDraft(blankControl(base + snippet), null);
    return;
  }
  const model = state.tab === 'on' ? models.on : models.off;
  const pos = editor.getPosition?.() || { lineNumber: model.getLineCount(), column: model.getLineMaxColumn(model.getLineCount()) };
  editor.pushUndoStop?.();
  if (editor.executeEdits) {
    editor.executeEdits('maker-snippet', [{
      range: { startLineNumber: pos.lineNumber, startColumn: pos.column, endLineNumber: pos.lineNumber, endColumn: pos.column },
      text: snippet,
      forceMoveMarkers: true
    }]);
  } else {
    model.setValue(model.getValue() + snippet);
  }
  editor.pushUndoStop?.();
  editor.focus?.();
  scheduleInputPreview();
}
function scheduleInputPreview() {
  clearTimeout(inputPreviewTimer); inputPreviewRevision++;
  if (restoringDraft || !state.draft || !SCRIPT_KINDS.has(editorKind())) return;
  inputPreviewTimer = setTimeout(() => { void refreshScriptInputs(); }, 250);
}
async function refreshScriptInputs({ required = false } = {}) {
  clearTimeout(inputPreviewTimer);
  if (!state.draft || !SCRIPT_KINDS.has(editorKind())) return;
  const draft = state.draft, projectId = state.projectId, revision = ++inputPreviewRevision, epoch = backendEpoch, kind = editorKind();
  const code = models.on.getValue(), disableCode = kind === 'ScriptToggle' ? models.off.getValue() : '';
  const signature = JSON.stringify([projectId, draft.id, kind, code, disableCode]);
  if (signature === inputPreviewSignature) return;
  const current = () => inputPreviewRevision === revision && backendEpoch === epoch && state.projectId === projectId && state.draft === draft && editorKind() === kind &&
    models.on.getValue() === code && (kind !== 'ScriptToggle' || models.off.getValue() === disableCode);
  try {
    const result = await call('maker.inputs.preview', { code, disableCode, parameters: draft.parameters || [], scriptDefinesInputs: !!draft.scriptDefinesInputs }, { quiet: true });
    if (!current()) { if (required) throw new Error('The script changed while its inputs were being read. Try again.'); return; }
    if (!Array.isArray(result?.parameters)) throw new Error('Could not read the script inputs.');
    renderParameterInputs(result.parameters, draft.parameters || []);
    draft.parameters = result.parameters;
    // Leave old controls byte-for-byte unchanged when they have no declarations.
    if (result.scriptDefinesInputs || Object.hasOwn(draft, 'scriptDefinesInputs')) draft.scriptDefinesInputs = !!result.scriptDefinesInputs;
    inputPreviewSignature = signature;
    $('script-input-error').hidden = true; $('script-input-error').textContent = '';
    renderEditorState();
  } catch (error) {
    if (!current()) { if (required) throw error; return; }
    inputPreviewSignature = '';
    $('script-input-error').textContent = 'Script inputs: ' + error.message; $('script-input-error').hidden = false;
    $('parameter-inputs').replaceChildren();
    if (required) throw error;
  }
}
function renderParameterInputs(parameters, previousParameters = []) {
  const previousValues = readParameterInputs();
  $('parameter-inputs').replaceChildren(...parameters.map(parameter => {
    let input;
    if (parameter.kind === 'Boolean') input = el('input', { type: 'checkbox', checked: String(parameter.defaultValue).toLowerCase() === 'true' });
    else if (parameter.choices?.length) input = el('select', {}, ...parameter.choices.map(choice => el('option', { value: choice.value }, choice.label)));
    else if (parameter.useSlider) input = el('input', { type: 'range', min: parameter.minimum, max: parameter.maximum, step: parameter.step || '1' });
    else input = el('input', { type: 'text' });
    input.dataset.parameter = parameter.key || parameter.name || parameter.id;
    const previous = previousParameters.find(item => item.key === parameter.key);
    const value = previous && JSON.stringify(previous) === JSON.stringify(parameter) && Object.hasOwn(previousValues, input.dataset.parameter)
      ? previousValues[input.dataset.parameter] : parameter.defaultValue ?? '';
    if (input.type === 'checkbox') input.checked = String(value).toLowerCase() === 'true';
    else input.value = value;
    input.disabled = state.busy;
    const label = el('label', {}, parameter.label || parameter.name || parameter.key, input);
    if (parameter.useSlider) { const value = el('output', {}, input.value); input.oninput = () => { value.textContent = input.value; }; label.append(value); }
    return label;
  }));
}
function readParameterInputs() { return Object.fromEntries([...$('parameter-inputs').querySelectorAll('[data-parameter]')].map(input => [input.dataset.parameter, input.type === 'checkbox' ? String(input.checked) : input.value])); }
async function insertNetworkMethod(projectId, method, stillSelected, sendToOpponent = false, receiverPath = null) {
  if (!project() || state.projectId !== projectId || !stillSelected()) return false;
  if (state.busy || state.portableBuilding) throw new Error('Wait for the current Maker operation to finish.');
  if (state.draft && !SCRIPT_KINDS.has(editorKind())) throw new Error('Open a C# script control in the Trainer workshop, then select this method again.');
  if (!Array.isArray(method.parameters)) throw new Error('Argument information is unavailable for this method.');
  const revision = editorRevision, draft = state.draft, tab = state.tab;
  const model = models[tab], version = model.getVersionId();
  const range = draft ? editor.getSelection() : new monaco.Range(1, 1, 1, 1);
  const source = draft ? model.getValue() : '';
  const position = draft ? model.getOffsetAt(range.getStartPosition()) : 0;
  const code = draft ? source.slice(0, position) +
    source.slice(model.getOffsetAt(range.getEndPosition())) : '';
  const binding = await call('maker.discovery.networkBinding', {
    projectId, system: method.system, owner: method.owner, name: method.name,
    signature: method.signature, source: method.source, code, position, sendToOpponent, receiverPath
  }, { quiet: true });
  // Newly generated files must be visible to the portable builder even if the original selection changed.
  if (binding?.projectFilesChanged) await loadLibrary();
  if (!stillSelected() || state.activeTool !== 'network' || state.libraryVisible || state.projectId !== projectId ||
      editorRevision !== revision || state.draft !== draft || state.tab !== tab || model.getVersionId() !== version ||
      state.busy || state.portableBuilding || (draft && !range.equalsRange(editor.getSelection()))) return false;
  if (binding?.kind === 'stale') throw new Error(binding.message || 'The method selection changed. Refresh the catalog.');
  if (binding?.kind === 'receiver' && binding.receiverChoices?.length) return binding;
  if (!binding || !['helper', 'project', 'reference'].includes(binding.kind)) throw new Error('Maker could not resolve the selected method.');

  window.MakerNetworkSnippets.insert(editor, range, method, binding, () => {
    if (draft) activateTool('studio');
    else {
      const control = blankControl('');
      control.name = method.name.slice(0, 128);
      openDraft(control, null);
    }
  });
  const message = binding.kind === 'project' ? (sendToOpponent ? 'Inserted the call that sends to the opponent.' : 'Inserted the local receiver call.') :
    binding.kind === 'helper' ? 'Inserted a helper call.' : 'Inserted a commented method reference.';
  toast(message + (method.parameters.length ? ' Tab moves between arguments.' : ''));
  if (binding.kind === 'reference' && binding.message) log(binding.message);
  return true;
}
function toolContext() {
  const projectId = state.projectId;
  return { el, call, project, state, log, api, activateTool, prepareLeave, publishProject, invalidateTool: id => state.toolViews.delete(`${state.projectId}:${id}`), refreshLibrary: async ({ resetEditor = false } = {}) => {
    await loadLibrary('maker.library', { resetEditor }); await refreshStatus(); await updateHotkeys();
  }, insertNetworkMethod: (method, stillSelected, sendToOpponent, receiverPath) => insertNetworkMethod(projectId, method, stillSelected, sendToOpponent, receiverPath),
    openDraft: async (draft, saved) => {
      const revision = editorRevision;
      if (state.busy || state.portableBuilding || state.projectId !== projectId || !(await prepareLeave())) return false;
      // Another navigation can share the same leave decision. Its result must not
      // put this tool's draft into a different project or replace a newer draft.
      if (state.busy || state.portableBuilding || state.projectId !== projectId || editorRevision !== revision) return false;
      openDraft(draft, saved); return true;
    } };
}
function renderToolNav() {
  const definitions = [{ id: 'project', title: 'Project overview' }, { id: 'studio', title: 'Trainer workshop' }, ...(window.makerTools || []).filter(item => item.id !== 'project')];
  const buttonFor = id => {
    const tool = definitions.find(item => item.id === id); if (!tool) return null;
    const button = el('button', { onclick: () => activateTool(tool.id), title: tool.description || tool.title }, tool.title);
    button.dataset.tool = tool.id; return button;
  };
  $('tool-nav').replaceChildren(buttonFor('project'), ...[
    ['Create', ['studio', 'composer']], ['Inspect', ['memory', 'debugger', 'discovery', 'network', 'ids']],
    ['Package', ['files', 'portable']], ['Advanced', ['helpers', 'recovery', 'adapters', 'unity']]
  ].map(([label, ids]) => {
    const group = el(label === 'Advanced' ? 'details' : 'div', { class: 'nav-group' },
      el(label === 'Advanced' ? 'summary' : 'div', { class: 'nav-group-label' }, label), ...ids.map(buttonFor));
    group.setAttribute('aria-label', label); return group;
  }));
  renderNavigation();
}
function toolForProject(id) {
  const tool = (window.makerTools || []).find(item => item.id === id);
  return tool?.forProject?.(project()) || tool;
}
function activateTool(id) {
  if (state.portableBuilding || !project()) return;
  state.libraryVisible = false; $('workspace').hidden = false; $('welcome').hidden = true;
  $('library-nav').classList.remove('active'); $('library-nav').setAttribute('aria-current', 'false');
  if (id === 'files' || id === 'portable') state.toolViews.delete(`${state.projectId}:${id}`);
  state.activeTool = id;
  renderNavigation();
  if (!project()) return;
  const studio = id === 'studio';
  $('workshop-actions').hidden = !studio;
  $('network-methods').hidden = !studio && id !== 'project' && id !== 'discovery';
  const overviewLookup = id === 'project' && !!toolForProject('ids')?.overviewAction;
  $('id-lookup').hidden = !studio && !overviewLookup;
  $('id-lookup').classList.toggle('primary', overviewLookup);
  $('studio-body').hidden = !studio; $('tool-host').hidden = studio;
  const tool = toolForProject(id);
  $('tool-kicker').textContent = studio ? 'WORKSPACE' : tool?.kicker || 'PROJECT';
  $('tool-title').textContent = studio ? 'Trainer workshop' : tool?.title || 'Project overview';
  $('tool-description').textContent = studio ? "Create, edit, and test your project's controls." : tool?.description || '';
  if (studio) { editor?.layout(); return; }
  if (!tool) { $('tool-host').replaceChildren(el('p', {}, 'This tool could not be loaded. Reload the library to retry.')); return; }
  try {
    const key = `${state.projectId}:${id}`;
    if (!state.toolViews.has(key)) state.toolViews.set(key, tool.render(toolContext()));
    $('tool-host').replaceChildren(state.toolViews.get(key));
  } catch (error) { $('tool-host').replaceChildren(el('p', { class: 'error' }, error.message)); log(error.message, 'error'); }
}
let leaveDecision;
async function prepareLeave() {
  if (leaveDecision) return leaveDecision;
  leaveDecision = prepareLeaveCore();
  try { return await leaveDecision; } finally { leaveDecision = null; }
}
async function prepareLeaveCore() {
  if (!isDirty()) return true;
  clearTimeout(draftTimer);
  const decision = await new Promise(resolve => {
    const dialog = $('workspace-dialog'), content = $('workspace-dialog-content');
    let result = 'cancel';
    content.replaceChildren(el('h2', {}, 'Keep your changes?'), el('p', { class: 'muted' }, 'This control has unsaved edits.'), el('div', { class: 'row' },
      ...[['save', 'Save changes'], ['discard', 'Discard changes'], ['cancel', 'Keep editing']].map(([value, label]) => el('button', { class: value === 'save' ? 'primary' : '', onclick: () => { result = value; dialog.close(); } }, label))));
    dialog.addEventListener('close', () => resolve(result), { once: true }); dialog.showModal();
  });
  if (decision === 'cancel') { scheduleDraft(); return false; }
  await draftWrite;
  if (decision === 'save') {
    await busy($('save'), saveControl); return !isDirty();
  }
  await call('maker.control.draftDelete', { projectId: state.projectId });
  return true;
}
async function chooseProcess(processes) {
  return await new Promise(resolve => {
    const dialog = $('workspace-dialog'), close = $('workspace-dialog-close'), wasDisabled = close.disabled;
    let selected = null;
    close.disabled = false;
    cancelProcessPicker = () => { selected = null; dialog.close(); };
    $('workspace-dialog-content').replaceChildren(el('h2', {}, 'Choose a running instance'), ...processes.map(item => el('button', { class: 'wide', onclick: () => { selected = item.processId; dialog.close(); } }, `${item.name} · PID ${item.processId} · ${item.architecture}`)));
    dialog.addEventListener('close', () => { cancelProcessPicker = null; close.disabled = wasDisabled; resolve(selected); }, { once: true }); dialog.showModal();
  });
}
async function updateHotkeys() {
  if (!api.setHotkeys) return;
  const profile = attached() ? project() : null;
  const issues = await api.setHotkeys(profile ? { projectId: profile.id, controls: profile.controls.map(({ id, hotkey }) => ({ id, hotkey })) } : null);
  for (const issue of issues || []) log(issue, 'error');
}
async function importProject() {
  try {
    if (!(await prepareLeave())) return;
    const path = await api.chooseFile({ title: 'Import trainer package', extensions: ['zip'] }); if (!path) return;
    const executablePath = await api.chooseExecutable(); if (!executablePath) return;
    const imported = await call('maker.project.import', { projectId: '00000000-0000-0000-0000-000000000000', path, executablePath });
    replaceProject(imported); state.draft = state.saved = null; await selectProject(imported.id); log('Imported project. Review its executable and accepted build before publishing.', 'ok');
  } catch (error) { toast(error.message, true); }
}
async function publishProject(button) {
  let message;
  await busy(button, async () => {
    if (isDirty() && !confirm('This control has unsaved changes. Publish the saved project anyway?')) return;
    message = (await call('maker.publish', { projectId: state.projectId })).message;
    log(message, 'ok');
  });
  return message;
}

// ---------- editor ----------
function createScriptCompletionProvider() {
  const details = new WeakMap(), revisions = new WeakMap();
  return {
    triggerCharacters: ['.'],
    async provideCompletionItems(model, position, context, token) {
      if (token?.isCancellationRequested || model.isDisposed?.()) return { suggestions: [] };
      const revision = (revisions.get(model) || 0) + 1; revisions.set(model, revision);
      const code = model.getValue(), modelVersion = model.getVersionId?.(), offset = model.getOffsetAt(position);
      const projectId = state.projectId, controlId = state.controlId;
      const current = () => !token?.isCancellationRequested && !model.isDisposed?.() && revisions.get(model) === revision &&
        state.projectId === projectId && state.controlId === controlId && model.getValue() === code && model.getVersionId?.() === modelVersion;
      let result;
      try { result = await call('maker.complete', { code, position: offset, projectId }, { quiet: true }); }
      catch { return { suggestions: [] }; }
      if (!result || !current()) return { suggestions: [] };
      const start = model.getPositionAt(result.start), end = model.getPositionAt(result.start + result.length);
      const range = { startLineNumber: start.lineNumber, startColumn: start.column, endLineNumber: end.lineNumber, endColumn: Math.max(end.column, position.column) };
      return { incomplete: result.isIncomplete ?? true, suggestions: result.items.map(item => {
        const suggestion = { label: item.displayText, insertText: item.insertionText || item.text,
          filterText: item.text, detail: item.description || item.displayText, kind: monaco.languages.CompletionItemKind.Field, range };
        if (item.detailId) details.set(suggestion, { id: item.detailId, projectId, controlId });
        return suggestion;
      }) };
    },
    async resolveCompletionItem(item, token) {
      const detail = details.get(item);
      const current = () => !token?.isCancellationRequested && detail && state.projectId === detail.projectId && state.controlId === detail.controlId;
      if (!current()) return item;
      try {
        const description = await call('maker.complete.description', { detailId: detail.id }, { quiet: true });
        if (current() && typeof description === 'string' && description) {
          item.detail = description;
          details.delete(item);
        }
      } catch { /* Expired or cancelled details must not hide otherwise valid suggestions. */ }
      return item;
    }
  };
}
function createScriptSignatureProvider() {
  const revisions = new WeakMap(), lastResults = new WeakMap();
  return {
    signatureHelpTriggerCharacters: ['(', ','],
    signatureHelpRetriggerCharacters: [')', ','],
    async provideSignatureHelp(model, position, token, context) {
      if (token?.isCancellationRequested || model.isDisposed?.()) return null;
      const revision = (revisions.get(model) || 0) + 1; revisions.set(model, revision);
      const code = model.getValue(), version = model.getVersionId(), projectId = state.projectId, controlId = state.controlId;
      let result;
      try { result = await call('maker.signatureHelp', { code, position: model.getOffsetAt(position), projectId }, { quiet: true }); }
      catch { return null; }
      if (token?.isCancellationRequested || model.isDisposed?.() || revisions.get(model) !== revision || model.getVersionId() !== version ||
          state.projectId !== projectId || state.controlId !== controlId || !result?.signatures?.length) return null;

      const previous = context?.isRetrigger && context.activeSignatureHelp;
      const selected = previous?.signatures?.[previous.activeSignature]?.label;
      const last = lastResults.get(model);
      const suggested = result.signatures[result.activeSignature]?.label;
      if (selected && last?.projectId === projectId && last?.controlId === controlId && selected !== last.suggested) {
        // Keep an overload chosen with the arrow keys while the same call remains active.
        const index = result.signatures.findIndex(item => item.label === selected);
        if (index >= 0) { result.activeSignature = index; result.activeParameter = result.signatures[index].activeParameter; }
      }
      lastResults.set(model, { suggested, projectId, controlId });
      return { value: result, dispose() {} };
    }
  };
}
function applyEditorAppearance() {
  const tokens = getComputedStyle(document.documentElement);
  const color = (name, fallback) => tokens.getPropertyValue(name).trim() || fallback;
  monaco.editor.defineTheme('maker-workbench', {
    base: tokens.colorScheme === 'light' ? 'vs' : 'vs-dark', inherit: true, rules: [],
    colors: {
      'editor.background': color('--ui-editor-bg', '#1c1c1c'),
      'editor.foreground': color('--text', '#eeeeee'),
      'editor.lineHighlightBackground': color('--ui-editor-panel', '#242424'),
      'editorLineNumber.foreground': color('--muted', '#aaaaaa'),
      'editorCursor.foreground': color('--text', '#eeeeee'),
      'editor.selectionBackground': color('--ui-selection', '#484848'),
      'editorWidget.background': color('--ui-editor-panel', '#242424'),
      'editorWidget.border': color('--ui-border-strong', '#707070'),
      'editorSuggestWidget.background': color('--ui-editor-panel', '#242424'),
      'editorSuggestWidget.selectedBackground': color('--ui-selection', '#484848'),
      'focusBorder': color('--accent', '#c7c7c7')
    }
  });
  if (editor) monaco.editor.setTheme?.('maker-workbench');
}
function startEditor() {
  window.addEventListener('studio-appearance-change', () => { if (editor) applyEditorAppearance(); });
  window.require.config({ paths: { vs: '../node_modules/monaco-editor/min/vs' } });
  window.require(['vs/editor/editor.main'], () => {
    models = { on: monaco.editor.createModel('', 'csharp'), off: monaco.editor.createModel('', 'csharp') };
    applyEditorAppearance();
    editor = monaco.editor.create($('editor'), { model: models.on, theme: 'maker-workbench', automaticLayout: true, fontSize: 13,
      minimap: { enabled: false }, scrollBeyondLastLine: false, wordBasedSuggestions: 'off', tabSize: 4, renderWhitespace: 'selection',
      quickSuggestions: { other: true, comments: false, strings: false }, quickSuggestionsDelay: 35, suggestOnTriggerCharacters: true,
      parameterHints: { enabled: true, cycle: true } });
    for (const model of [models.on, models.off]) model.onDidChangeContent(() => { renderEditorState(); scheduleInputPreview(); });
    monaco.languages.registerCompletionItemProvider('csharp', createScriptCompletionProvider());
    monaco.languages.registerSignatureHelpProvider('csharp', createScriptSignatureProvider());
    wire();
    void api.ready?.();
    renderToolNav();
    void loadLibrary().then(async () => { await refreshStatus(); const id = await api.initialProject(); if (id) await selectProject(id); else showLibrary(); }).catch(error => { log(error.message, 'error'); toast('Could not open the library: ' + error.message, true); });
    setInterval(() => { if (!state.busy) { void refreshLibraryProcesses(); if (!document.hidden) void hustle?.refresh(); } }, 3000);
  });
}
api.onEvent(onEvent);
startEditor();
