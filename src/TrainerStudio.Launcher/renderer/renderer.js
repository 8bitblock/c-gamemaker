'use strict';
const api = window.trainer;
const $ = id => document.getElementById(id);
const overlayStyles = window.LauncherOverlayStyles;
const overlayGroups = new Map();
for (const style of overlayStyles) {
  const family = style.family || 'Overlay styles';
  if (!overlayGroups.has(family)) {
    const group = document.createElement('optgroup');
    group.label = family;
    overlayGroups.set(family, group);
    $('overlay-style').append(group);
  }
  const option = document.createElement('option'); option.value = style.id; option.textContent = style.label;
  overlayGroups.get(family).append(option);
}
const overlayParams = new URLSearchParams(location.search);
const overlayMode = overlayParams.get('overlay') === '1', overlayTrainer = overlayParams.get('trainer');
const drawingSettings = window.createDrawingSettings(
  request => api.drawingMode(request), error => showToast(error.message, true));
let gameMenuMode = overlayMode && overlayParams.get('gameMenu') === '1', visibleGameMenu = false, menuSelection = null, menuField = 0;
let internalMenuMode = gameMenuMode && overlayParams.get('internalMenu') === '1', visibleInternalMenu = false;
let preferInternalMenu = overlayParams.get('preferInternal') === '1', internalMenuStatus = null;
let menuKeyRequest;
const notifications = window.LauncherNotifications?.create($('notifications'));
let overlayVisible = false, keybindControl = null, keybindValue = '', keybindSaving = false, keybindClosePending = false;
let overlayShortcut = { hotkey: 'Control+Shift+Space', defaultHotkey: 'Control+Shift+Space', customHotkey: false };
let overlayPreferences = { appearance: 'glass', lockToGame: false, menuSize: 'wide', revision: 0 }, overlayPreferencesLoaded = false, overlayPreferencesSaving = false;
let overlayPreferencesError = '';
let overlayLockState = null;
let overlayMotion = null, overlayMotionToken = -1, overlayMotionRevision = 0;
if (overlayMode) { document.body.classList.add('overlay-mode'); document.title = 'Trainer overlay'; $('overlay-title').hidden = false; $('overlay-shortcut').hidden = false; $('overlay-lock').hidden = false; $('show-launcher').hidden = false; $('close').setAttribute('aria-label', 'Close overlay'); }
let library = [], selected = null, detail = null, runtime = {}, selectedRevision = null, busy = false, refreshing = false, toastTimer;
let lastLibraryWarning = '', lastLibraryError = '';
let connectionError = '', connectionEpoch = 0;
let statusRequest = null;
const hustle = window.createHustleSession?.({
  inspect: id => api.hustleSession(id),
  start: (id, options) => api.startHustleSession({ id, ...options }),
  attach: (id, process) => id === selected && attachTrainer(process),
  changed: () => { if (detail) updateConnection(); }
});
const isHustle = () => !overlayMode && detail?.usesHustleSession === true && detail.published !== false;
let navigationVersion = 0;
let attachmentVersion = 0, scriptRevision = -1, scriptGeneration = null, scriptHostEpoch = 0, localRunId = 0;
const SCRIPT_LOG_LIMIT = 200;
const SCRIPT_OBSERVATION_LIMIT = 64;
let scriptHistory = newScriptHistory(null);
const scriptLogRows = new Map();
const libraryCards = new Map();
const controlRows = new Map();
function el(tag, className, text) { const node = document.createElement(tag); if (className) node.className = className; if (text !== undefined) node.textContent = text; return node; }
function newScriptHistory(trainerId) {
  return { trainerId, runs: new Map(), logs: [], logSequences: new Set(), logsChanged: true, logFloor: 0, trimmed: false, cleared: false,
    observations: new Map(), observationsChanged: true, observationsAttached: false };
}
function textValue(value, limit = 4096) { return String(value ?? '').slice(0, limit); }
function checkedTime(value) { const date = new Date(value); return Number.isNaN(date.getTime()) ? 'time unavailable' : date.toLocaleString(); }
function timeOrder(left, right) { return (Date.parse(left) || 0) - (Date.parse(right) || 0) || String(left || '').localeCompare(String(right || '')); }
function markScriptResultsUnverified() {
  for (const run of scriptHistory.runs.values()) run.stale = true;
  for (const observation of scriptHistory.observations.values()) observation.stale = true;
  scriptHistory.observationsChanged = true;
}
function invalidateScriptSession(data = {}, newConnection = false) {
  attachmentVersion++; markScriptResultsUnverified();
  // Story numbers belong to one loaded mission. A new attachment must list them again.
  for (const [key] of scriptHistory.observations) {
    if (key === 'hitman.stories' || key.startsWith('hitman.story.')) scriptHistory.observations.delete(key);
  }
  if (newConnection) { scriptRevision = -1; scriptGeneration = null; scriptHostEpoch++; scriptHistory.logFloor = 0; scriptHistory.logSequences.clear(); }
  else {
    if (Number.isFinite(data.scriptRevision)) scriptRevision = Math.max(scriptRevision, data.scriptRevision);
    if (Number.isFinite(data.scriptGeneration)) scriptGeneration = data.scriptGeneration;
  }
}
function acceptScriptVersion(revision, generation) {
  if (Number.isFinite(revision) && revision < scriptRevision) return false;
  if (Number.isFinite(generation)) {
    if (scriptGeneration !== null && generation < scriptGeneration) return false;
    if (scriptGeneration !== null && generation !== scriptGeneration) markScriptResultsUnverified();
    if (generation !== scriptGeneration) scriptHistory.observationsChanged = true;
    scriptGeneration = generation;
  }
  if (Number.isFinite(revision)) scriptRevision = revision;
  return true;
}
function scriptEntryMatches(entry) { return Boolean(selected && entry?.trainerId === selected && entry.runId && scriptHistory.trainerId === selected); }
function mergeScriptRun(run) {
  if (!scriptEntryMatches(run)) return false;
  const previous = scriptHistory.runs.get(run.runId);
  if (previous?.status && !previous.status.running && previous.status.state !== 'idle' && run.status?.running) return false;
  const next = { ...run, stale: false, hostEpoch: scriptHostEpoch };
  if (JSON.stringify(previous) === JSON.stringify(next)) return false;
  if (!previous) scriptHistory.cleared = false;
  scriptHistory.runs.set(run.runId, next);
  if (run.status && !run.status.running && run.status.state !== previous?.status?.state && ['completed', 'failed', 'timedOut', 'stopped'].includes(run.status.state)) {
    const success = run.status.state === 'completed', failed = ['failed', 'timedOut'].includes(run.status.state);
    showToast(run.status.error || `${run.controlName || 'Script'} ${success ? 'completed' : failed ? 'failed' : 'stopped'}.`, failed, success ? 'success' : 'info', `script:${run.runId}:${run.status.state}`);
  }
  if (scriptHistory.runs.size > 32) {
    const oldest = [...scriptHistory.runs.values()].sort((a, b) => a.hostEpoch - b.hostEpoch || (a.revision || 0) - (b.revision || 0) || timeOrder(a.startedAt, b.startedAt))[0];
    scriptHistory.runs.delete(oldest.runId);
  }
  const latest = latestScriptRun();
  if (latest?.runId === run.runId) {
    for (const observation of scriptHistory.observations.values()) {
      const stale = !observationMatchesCurrentRun(observation, latest);
      if (observation.stale !== stale) { observation.stale = stale; scriptHistory.observationsChanged = true; }
    }
  }
  return true;
}
function mergeScriptLog(entry) {
  if (!scriptEntryMatches(entry) || !Number.isSafeInteger(entry.sequence) || entry.sequence <= scriptHistory.logFloor || scriptHistory.logSequences.has(entry.sequence)) return false;
  const logs = scriptHistory.logs;
  const next = { ...entry, message: textValue(entry.message), hostEpoch: scriptHostEpoch };
  const last = logs.at(-1);
  if (last?.hostEpoch === scriptHostEpoch && last.sequence > entry.sequence) {
    const index = logs.findIndex(item => item.hostEpoch === scriptHostEpoch && item.sequence > entry.sequence);
    logs.splice(index, 0, next);
  } else logs.push(next);
  scriptHistory.logSequences.add(entry.sequence);
  scriptHistory.logsChanged = true;
  scriptHistory.cleared = false;
  if (logs.length > SCRIPT_LOG_LIMIT) {
    const removed = logs.shift();
    if (removed.hostEpoch === scriptHostEpoch) {
      scriptHistory.logFloor = removed.sequence;
      scriptHistory.logSequences.delete(removed.sequence);
    }
    scriptHistory.trimmed = true;
  }
  return true;
}
function mergeScriptObservation(observation) {
  if (!scriptEntryMatches(observation) || !observation.key) return false;
  const previous = scriptHistory.observations.get(observation.key);
  if (previous && !previous.stale) {
    if (Number.isFinite(observation.revision) && Number.isFinite(previous.revision)) {
      if (observation.revision < previous.revision) return false;
    } else if (timeOrder(observation.timestamp, previous.timestamp) < 0) return false;
  }
  const next = { ...observation, stale: !observationMatchesCurrentRun(observation) };
  if (JSON.stringify(previous) === JSON.stringify(next)) return false;
  // Refresh insertion order so a frequently updated key survives eviction.
  scriptHistory.observations.delete(observation.key);
  scriptHistory.observations.set(observation.key, next);
  scriptHistory.observationsChanged = true;
  if (scriptHistory.observations.size > SCRIPT_OBSERVATION_LIMIT) scriptHistory.observations.delete(scriptHistory.observations.keys().next().value);
  return true;
}
function observationMatchesCurrentRun(observation, run = latestScriptRun()) {
  return (!run || (run.runId === observation.runId && !run.stale && !['failed', 'timedOut', 'stopped'].includes(run.status?.state)))
    && (!Number.isFinite(observation.generation) || observation.generation === scriptGeneration);
}
function mergeScriptSnapshot(status) {
  if (!attached() || status.trainerId !== selected || !acceptScriptVersion(status.scriptRevision, status.scriptGeneration)) return;
  let changed = mergeScriptRun(status.scriptRun);
  for (const entry of status.scriptLogs || []) changed = mergeScriptLog(entry) || changed;
  for (const entry of status.scriptObservations || []) changed = mergeScriptObservation(entry) || changed;
  if (changed) $('script-results').open = true;
}
function latestScriptRun(controlId) {
  return [...scriptHistory.runs.values()].filter(run => !controlId || run.controlId === controlId)
    .sort((a, b) => Number(a.stale) - Number(b.stale) || b.hostEpoch - a.hostEpoch || (b.revision || 0) - (a.revision || 0) || timeOrder(b.startedAt, a.startedAt))[0];
}
function scriptRunLabel(run) {
  if (!run?.status) return 'Ready';
  if (run.status.running) return run.stale ? 'Stopped' : 'Running';
  return ({ completed: 'Completed', failed: 'Failed', timedOut: 'Failed', stopped: 'Stopped', running: 'Running', starting: 'Running' })[run.status.state] || 'Ready';
}
function scriptLogText() {
  return scriptHistory.logs.map(entry => `[${checkedTime(entry.timestamp)}] ${textValue(entry.controlName, 200)}\n${entry.message}`).join('\n\n');
}
function renderScriptLog() {
  if (!scriptHistory.logsChanged) return;
  scriptHistory.logsChanged = false;
  const list = $('script-log');
  const following = list.scrollHeight - list.scrollTop - list.clientHeight <= 2;
  const entries = new Set(scriptHistory.logs);
  for (const [entry, row] of scriptLogRows) {
    if (!entries.has(entry)) { row.remove(); scriptLogRows.delete(entry); }
  }
  let previous = null;
  for (const entry of entries) {
    let row = scriptLogRows.get(entry);
    if (!row) {
      row = el('div', 'script-log-entry');
      row.append(el('span', 'script-log-meta', `${checkedTime(entry.timestamp)} · ${textValue(entry.controlName, 200)}`), el('pre', 'script-log-message', entry.message));
      list.insertBefore(row, previous ? previous.nextElementSibling : list.firstElementChild);
      scriptLogRows.set(entry, row);
    }
    previous = row;
  }
  if (following) list.scrollTop = list.scrollHeight;
}
function renderScriptResults() {
  if (!detail || scriptHistory.trainerId !== selected) { $('script-feedback').hidden = true; return; }
  for (const item of controlRows.values()) {
    if (item.storyPicker) updateStoryPicker(item);
    if (item.challengeGrid) updateChallengeGrid(item);
    if (item.itemGrid) updateItemGrid(item);
  }
  const run = latestScriptRun();
  $('script-feedback').hidden = detail.published === false || !(detail.controls.some(control => control.kind === 'Script' || control.kind === 'ScriptToggle') || run || scriptHistory.logs.length || scriptHistory.observations.size);
  $('script-result-label').textContent = scriptRunLabel(run);
  $('script-run-summary').textContent = run ? `${textValue(run.controlName || 'Script', 200)}${typeof run.toggleEnabled === 'boolean' ? ` · ${run.toggleEnabled ? 'on' : 'off'} action` : ''} · ${scriptRunLabel(run)} · ${checkedTime(run.startedAt)}${run.stale ? ' · previous session' : ''}` : 'Run a script to see its result.';
  $('script-run-error').hidden = !run?.status?.error;
  $('script-run-error').textContent = textValue(run?.status?.error);
  const completedWithoutOutput = run?.status?.state === 'completed' && !scriptHistory.logs.some(entry => entry.runId === run.runId);
  $('script-log-empty').hidden = scriptHistory.logs.length > 0 && !completedWithoutOutput;
  $('script-log-empty').textContent = scriptHistory.cleared ? 'Log cleared.' : completedWithoutOutput ? 'Completed without log output.' : run?.status?.running && !run.stale ? 'Running. Waiting for output…' : 'No script output yet.';
  $('clear-script-log').disabled = scriptHistory.logs.length === 0;
  $('copy-script-log').disabled = scriptHistory.logs.length === 0 || !navigator.clipboard?.writeText;
  $('script-log-limit').hidden = !scriptHistory.trimmed;
  renderScriptLog();
  const isAttached = attached();
  if (scriptHistory.observationsChanged || scriptHistory.observationsAttached !== isAttached) {
    scriptHistory.observationsChanged = false;
    scriptHistory.observationsAttached = isAttached;
    const observations = [...scriptHistory.observations.values()].filter(observation =>
      !(controlRows.get(observation.controlId)?.storyPicker && observation.key.startsWith('hitman.story.')) &&
      !(controlRows.get(observation.controlId)?.challengeGrid && observation.key.startsWith('hitman.challenge.')) &&
      !(controlRows.get(observation.controlId)?.itemGrid && observation.key.startsWith('hitman.item.')));
    $('script-observations').replaceChildren(...observations.map(observation => {
      const verified = isAttached && !connectionError && !observation.stale && (!Number.isFinite(observation.generation) || observation.generation === scriptGeneration);
      const row = el('div', 'script-observation' + (verified ? '' : ' stale'));
      row.dataset.observationKey = textValue(observation.key, 128);
      row.append(el('h3', '', `${textValue(observation.label || observation.key, 160)}: ${verified ? textValue(observation.value, 200) : 'Not verified'}`));
      if (!verified) row.append(el('p', '', `Last known: ${textValue(observation.value, 200)}`));
      if (observation.subject) row.append(el('p', '', textValue(observation.subject, 300)));
      row.append(el('p', '', `Last checked ${checkedTime(observation.timestamp)} · ${isAttached ? 'Run a status check again to refresh.' : 'Reattach and run a status check.'}`));
      return row;
    }));
  }
}
function showScriptRequestError(control, error, previousRun) {
  if (latestScriptRun(control.id)?.runId !== previousRun) return;
  mergeScriptRun({ runId: `request-${++localRunId}`, trainerId: selected, controlId: control.id, controlName: control.name, startedAt: new Date().toISOString(), revision: scriptRevision + 0.5, status: { running: false, state: 'failed', error: error.message || String(error) } });
  $('script-results').open = true; updateControls();
}
function showToast(message, error = false, kind = 'info', key) {
  $('toast').textContent = message; $('toast').classList.toggle('error', error); $('toast').hidden = false;
  if (notifications) { $('toast').hidden = true; notifications.show(message, { kind: error ? 'error' : kind, key }); return; }
  clearTimeout(toastTimer); toastTimer = setTimeout(() => { $('toast').hidden = true; }, error ? 10000 : 4500);
}
async function action(task, message) {
  if (busy) return;
  busy = true; updateRecovery(); updateConnection();
  try { await task(); if (message) showToast(message, false, 'success'); }
  catch (error) { showToast(error.message || String(error), true); }
  finally { busy = false; await refreshStatus(true); updateRecovery(); updateConnection(); }
}
function updateRecovery() {
  $('connection-error').hidden = !connectionError;
  $('connection-error-message').textContent = connectionError;
  $('reconnect').disabled = busy;
  $('reconnect').textContent = busy ? 'Reconnecting…' : 'Reconnect';
}
function connectionLost(message) {
  connectionEpoch++; connectionError = message || 'Trainer connection lost. Reconnect to start a new session.';
  if ($('process-dialog').open) $('process-dialog').close();
  hustle?.select(null);
  if (keybindControl) void closeKeybind();
  invalidateScriptSession({}, true);
  runtime = {}; updateRecovery(); updateConnection();
}
function iconNode(item, className) {
  const box = el('div', className);
  if (item?.icon) { const img = el('img'); img.src = item.icon; img.alt = ''; box.append(img); }
  else { const glyph = el('span', 'fallback-icon'); glyph.setAttribute('aria-hidden', 'true'); box.append(glyph); }
  return box;
}
function trainerCardMeta(item) {
  const parts = [];
  const runningCount = item.running?.length || 0;
  if (runningCount > 0) parts.push(runningCount === 1 ? 'Running' : `${runningCount} running`);
  if (Number.isFinite(item.controlCount)) parts.push(`${item.controlCount} ${item.controlCount === 1 ? 'control' : 'controls'}`);
  if (item.engine) parts.push(item.engine);
  if (!parts.length) parts.push(item.published === false ? 'Draft in Maker' : 'Ready to launch');
  return parts.join(' · ');
}
let lastSidebarTrainersKey = '';
function syncShellChrome() {
  if (overlayMode) return;
  const appTarget = $('app-target');
  const appTargetDetail = $('app-target-detail');
  if (appTarget && appTargetDetail) {
    if (attached()) {
      appTarget.textContent = `Attached · PID ${runtime.memory.processId}`;
      appTargetDetail.textContent = detail?.name || runtime.memory.processName || 'Game process';
    } else if (detail) {
      appTarget.textContent = detail.name;
      const matchCount = detail.matches?.length || 0;
      appTargetDetail.textContent = matchCount ? `${matchCount} running · ready to attach` : 'Not attached';
    } else {
      const runningTotal = library.filter(t => t.running?.length > 0).length;
      appTarget.textContent = 'No process attached';
      appTargetDetail.textContent = library.length ? `${library.length} trainers · ${runningTotal} running` : 'Choose a trainer or attach a running game';
    }
  }
  const libNav = $('sidebar-library-nav');
  if (libNav) {
    const onLibrary = !selected;
    libNav.classList.toggle('active', onLibrary);
    if (onLibrary) libNav.setAttribute('aria-current', 'page');
    else libNav.removeAttribute('aria-current');
  }
  const profile = $('sidebar-profile');
  if (profile) profile.textContent = detail ? detail.name : 'Choose a trainer to get started.';
  const detailEngine = $('detail-engine');
  if (detailEngine && detail) {
    const item = library.find(x => x.id === selected);
    const engineName = detail.engine || item?.engine;
    detailEngine.textContent = engineName || (detail.published === false ? 'Draft trainer' : 'Published trainer');
  }
  const workspaceStatus = $('workspace-status');
  if (workspaceStatus) {
    if (connectionError) workspaceStatus.textContent = 'Connection lost · Click Reconnect';
    else if (attached()) workspaceStatus.textContent = `Attached · ${detail?.name || 'Trainer'} (PID ${runtime.memory.processId})`;
    else if (detail) workspaceStatus.textContent = `Inspecting · ${detail.name} (${detail.controls.length} controls)`;
    else workspaceStatus.textContent = `Ready · ${library.length} ${library.length === 1 ? 'trainer' : 'trainers'}`;
  }
  const sidebarTrainers = $('sidebar-trainers');
  if (sidebarTrainers) {
    const key = library.map(item => `${item.id}:${item.name}:${item.running?.length || 0}:${item.id === selected ? 1 : 0}:${item.id === selected && attached() ? 1 : 0}`).join('|');
    if (key !== lastSidebarTrainersKey) {
      lastSidebarTrainersKey = key;
      sidebarTrainers.replaceChildren(...library.map(item => {
        const btn = el('button', 'sidebar-trainer-btn' + (item.id === selected ? ' active' : ''));
        btn.type = 'button';
        btn.dataset.sidebarTrainer = item.id;
        btn.title = item.name;
        const isLive = (item.running?.length || 0) > 0 || (item.id === selected && attached());
        const dot = el('span', 'sidebar-trainer-dot' + (isLive ? ' on' : ''));
        dot.setAttribute('aria-hidden', 'true');
        const label = el('span', 'sidebar-trainer-name', item.name);
        btn.append(dot, label);
        btn.addEventListener('click', () => {
          if (selected === item.id) return;
          void action(() => openTrainer(item.id));
        });
        return btn;
      }));
    }
  }
}
function renderLibrary() {
  const cards = $('cards'), focused = document.activeElement?.dataset.trainerId;
  const ids = new Set(library.map(item => item.id));
  for (const [id, entry] of libraryCards) {
    if (!ids.has(id)) { entry.card.remove(); libraryCards.delete(id); }
  }
  let next = cards.firstElementChild;
  for (const item of library) {
    const { id, name, icon } = item;
    const metaText = trainerCardMeta(item);
    const isRunning = (item.running?.length || 0) > 0;
    let entry = libraryCards.get(id);
    if (!entry) {
      const card = el('button', 'game-card'); card.type = 'button'; card.dataset.trainerId = id;
      card.setAttribute('aria-label', name);
      const iconEl = iconNode(item, 'game-icon');
      const titleEl = el('h2', '', name);
      const metaEl = el('span', 'game-card-meta' + (isRunning ? ' is-running' : ''), metaText);
      card.append(iconEl, titleEl, metaEl);
      card.addEventListener('click', () => action(() => openTrainer(id)));
      entry = { card, name, icon, iconEl, titleEl, metaEl, metaText, isRunning }; libraryCards.set(id, entry);
    } else {
      if (entry.name !== name) { entry.card.setAttribute('aria-label', name); entry.titleEl.textContent = name; entry.name = name; }
      if (entry.icon !== icon) { const nextIcon = iconNode(item, 'game-icon'); entry.iconEl.replaceWith(nextIcon); entry.iconEl = nextIcon; entry.icon = icon; }
      if (entry.metaText !== metaText) { entry.metaEl.textContent = metaText; entry.metaText = metaText; }
      if (entry.isRunning !== isRunning) { entry.metaEl.classList.toggle('is-running', isRunning); entry.isRunning = isRunning; }
    }
    if (entry.card !== next) cards.insertBefore(entry.card, next);
    next = entry.card.nextElementSibling;
  }
  if (focused && document.activeElement?.dataset.trainerId !== focused) libraryCards.get(focused)?.card.focus();
  applyLibrarySearch();
  syncShellChrome();
}
function applyLibrarySearch() {
  const result = window.LauncherSearch?.applyLibrary($('cards'), library, $('game-search').value, $('running-filter').checked);
  if (result) $('library-match-count').textContent = `${result.matches} of ${result.total} games · ${result.running} running`;
  $('library-empty').hidden = library.length !== 0;
}
function applyControlSearch() {
  const result = window.LauncherSearch?.applyControls(controlRows, $('control-search').value);
  if (result) { $('control-match-count').textContent = `${result.matches} of ${result.total}`; $('control-empty').hidden = result.matches > 0 || !detail?.controls.length; }
  $('control-search-clear').hidden = !$('control-search').value;
  if (gameMenuMode) highlightMenuControl(menuSelection);
}
async function focusControlSearch() {
  const trainer = selected;
  if (!trainer || detail?.published === false) return;
  // Game menus deliberately keep keyboard focus in the game. Use the existing
  // focusable overlay for text entry, then retain the filter when returning.
  if (gameMenuMode) await togglePanel(false, true);
  if (selected === trainer && !gameMenuMode && !document.querySelector('dialog[open]')) {
    $('control-search').focus(); $('control-search').select();
  }
}
async function refreshLibrary() {
  if (overlayMode) return;
  if (refreshing || connectionError) return;
  const epoch = connectionEpoch, navigation = navigationVersion, trainer = selected;
  const currentView = () => epoch === connectionEpoch && navigation === navigationVersion && trainer === selected;
  refreshing = true;
  try {
    const response = await api.library();
    if (epoch !== connectionEpoch) return;
    if (response.portable) $('library-empty').textContent = 'This build contains no available trainers.';
    library = response.trainers; renderLibrary();
    const warning = (response.warnings || []).join(' ');
    if (warning && warning !== lastLibraryWarning) showToast(warning, true);
    lastLibraryWarning = warning;
    if (trainer && currentView()) {
      const item = library.find(x => x.id === trainer);
      if (!item) {
        await api.detach();
        if (!currentView()) return;
        showLibrary(); showToast('This game was removed from the library in Maker.');
      }
      else if (detail && (selectedRevision !== item.publishedAt || detail.name !== item.name || detail.executablePath !== item.executablePath)) {
        await api.detach();
        if (!currentView()) return;
        await openTrainer(trainer, navigation);
        if (!currentView()) return;
        if (detail.published !== false) showToast('Trainer updated from Maker. Attach again to use the new controls.');
      }
      else if (detail) { detail.matches = item.running; updateConnection(); }
    }
    lastLibraryError = '';
  } catch (error) {
    if (!currentView()) return;
    const message = error.message || String(error);
    if (message !== lastLibraryError) showToast(message, true);
    lastLibraryError = message;
  }
  finally { refreshing = false; }
}
function refreshStatus(fresh = false) {
  if (connectionError) return Promise.resolve();
  const epoch = connectionEpoch, attachment = attachmentVersion, trainer = selected;
  const current = () => epoch === connectionEpoch && attachment === attachmentVersion && trainer === selected;
  const pending = statusRequest;
  if (pending && pending.epoch === epoch && pending.attachment === attachment && pending.trainer === trainer) {
    if (!fresh) return pending.promise;
    // An action may have finished after this poll began. Await one fresh follow-up
    // instead of allowing the older snapshot to restore its pre-action state.
    pending.superseded = true;
    pending.followup ||= pending.promise.then(() => current() ? refreshStatus() : undefined);
    return pending.followup;
  }
  const request = { epoch, attachment, trainer, superseded: false, promise: null, followup: null };
  request.promise = (async () => {
    try {
      const status = await api.status();
      if (!current() || request.superseded) return;
      if ((Number.isFinite(status.scriptRevision) && status.scriptRevision < scriptRevision)
        || (Number.isFinite(status.scriptGeneration) && scriptGeneration !== null && status.scriptGeneration < scriptGeneration)) return;
      if (status.memory?.attached && runtime.memory?.attached && status.trainerId === runtime.trainerId && status.memory.sessionId === runtime.memory.sessionId)
        status.controls = mergeControlStates(status.controls || [], runtime.controls || []);
      if (runtime.memory?.attached && !status.memory?.attached) invalidateScriptSession(status);
      runtime = status; mergeScriptSnapshot(status); updateConnection();
    }
    catch (error) { if (current() && !request.superseded) connectionLost(error.message); }
    finally { if (statusRequest === request) statusRequest = null; }
  })();
  statusRequest = request;
  return request.promise;
}
function memoryAttached() { return Boolean(selected && runtime.trainerId === selected && runtime.memory?.attached); }
function attached() { return memoryAttached() && (!isHustle() || Boolean(hustle?.readyFor(runtime.memory.processId, runtime.memory.startTimeUtcTicks))); }
function mergeControlStates(incoming, previous) {
  const states = new Map(incoming.map(state => [state.controlId, state]));
  for (const state of previous) {
    const next = states.get(state.controlId);
    if (state.revision > 0 && (!next || next.revision > 0 && state.revision > next.revision)) states.set(state.controlId, state);
  }
  return [...states.values()];
}
function updateConnection() {
  drawingSettings.bind(!overlayMode && attached() ? selected : null, runtime.memory, busy || Boolean(connectionError));
  if (!detail) return;
  const published = detail.published !== false;
  const matches = detail.matches || [];
  $('detail-status').replaceChildren();
  if (matches.length) $('detail-status').append(el('span', 'dot'));
  const managed = isHustle();
  $('detail-status').append(el('span', '', connectionError ? 'Trainer connection unavailable' : attached() ? `Trainer attached · PID ${runtime.memory.processId}` : managed ? hustle?.status || 'HUSTLE session unavailable' : matches.length ? `${matches.length === 1 ? 'Game running' : `${matches.length} instances running`} · ready to attach` : 'Game is not running'));
  const resilienceBadge = $('detail-resilience-badge');
  if (resilienceBadge) {
    const res = detail.resilience;
    if (published && res?.autoRebindOnGameUpdate) {
      const anchors = Number(res.anchorCount) || 0;
      resilienceBadge.textContent = detail.autoRebound
        ? `Update-proof · ${anchors} symbols · Auto-rebound`
        : `Update-proof · ${anchors} symbols`;
      resilienceBadge.title = `Helper policy: ${res.helperReference || 'auto-rebind'} (${res.helperPolicy || 'symbolic-rebind-on-update'})`;
      resilienceBadge.classList.toggle('rebound', detail.autoRebound === true);
      resilienceBadge.hidden = false;
    } else {
      resilienceBadge.hidden = true;
    }
  }
  $('launch').hidden = managed && attached();
  if (managed) $('launch').textContent = hustle?.button || 'Check HUSTLE session';
  else if (!$('launch').firstElementChild) {
    const icon = el('span', '', '▶'); icon.setAttribute('aria-hidden', 'true');
    $('launch').replaceChildren(icon, ' Launch game');
  }
  $('launch').disabled = busy || Boolean(connectionError);
  if (managed && (!hustle || detail.buildMatches === false)) $('launch').disabled = true;
  const note = $('hustle-session-note');
  note.textContent = managed && !attached() ? hustle?.message || '' : '';
  note.hidden = !note.textContent;
  $('locate-game').hidden = overlayMode || !detail.canLocateGame;
  $('locate-game').disabled = busy || Boolean(connectionError) || attached();
  if (detail.canLocateGame) $('locate-game').title = detail.executablePath;
  $('attach').hidden = !published || managed;
  $('attach').disabled = busy || Boolean(connectionError) || !published || attached() || !matches.length || (detail.buildMatches === false && !detail.canAttachAfterUpdate);
  $('attach').textContent = attached() ? 'Attached' : 'Attach trainer';
  $('detach').hidden = !memoryAttached(); $('detach').disabled = busy;
  $('edit-maker').disabled = busy;
  $('edit-maker').hidden = detail?.portable === true;
  $('toggle-overlay').disabled = busy || !attached() || Boolean(connectionError);
  $('toggle-overlay').textContent = overlayVisible && !visibleGameMenu ? 'Hide overlay' : 'Open overlay ↗';
  $('toggle-overlay').setAttribute('aria-pressed', String(overlayVisible && !visibleGameMenu));
  $('open-game-menu').disabled = $('toggle-overlay').disabled;
  const desktopMenuOpen = overlayVisible && visibleGameMenu && !visibleInternalMenu;
  $('open-game-menu').textContent = desktopMenuOpen ? 'Hide desktop menu' : 'Open desktop menu';
  $('open-game-menu').setAttribute('aria-pressed', String(desktopMenuOpen));
  const internalOpen = overlayVisible && visibleInternalMenu;
  $('open-internal-menu').disabled = $('toggle-overlay').disabled;
  $('open-internal-menu').textContent = internalOpen ? 'Hide internal menu' : 'Open internal menu';
  $('open-internal-menu').setAttribute('aria-pressed', String(internalOpen));
  $('internal-menu-status').hidden = overlayMode || !attached() || internalMenuStatus?.trainerId !== selected;
  $('internal-menu-status').textContent = internalMenuStatus?.trainerId === selected ? internalMenuStatus.message : '';
  $('overlay-keybind').disabled = busy || Boolean(connectionError);
  $('overlay-shortcut').disabled = busy || Boolean(connectionError);
  $('edit-maker').textContent = published ? 'Edit in Maker ↗' : 'Create trainer ↗';
  $('connection-label').hidden = !published;
  $('connection-label').textContent = attached() ? runtime.memory.writesPaused ? 'Writes are paused.' : 'Ready. Run or enable the controls you want to use.' : 'Attach to run controls. Previous one-shot changes may remain in the game.';
  $('build-warning').hidden = !published || detail.buildMatches !== false;
  $('build-warning').textContent = detail.canAttachAfterUpdate
    ? 'Game update detected. Eligible controls refresh their game bindings automatically and reuse the existing helper. Controls that cannot verify their bindings need review in Maker.'
    : detail.canLocateGame ? 'Game not found or its build changed. Start it and refresh, or use Locate game. Eligible controls check their bindings when you attach.'
    : 'This game build has changed. Check the trainer in Maker, accept the current build, then publish it again.';
  $('unpublished-note').hidden = published;
  $('controls-heading').hidden = !published;
  $('control-search-bar').hidden = !published;
  $('detail-footer').hidden = !published;
  const currentRun = latestScriptRun();
  $('script-state').hidden = !attached() || !(currentRun && !currentRun.stale ? currentRun.status?.running : runtime.script?.running);
  $('stop-script').disabled = busy;
  updateControls();
  syncShellChrome();
}
// Automatic reloads reuse their captured view; explicit opens start a new navigation.
async function openTrainer(id, navigation = ++navigationVersion) {
  const epoch = connectionEpoch;
  const currentView = () => epoch === connectionEpoch && navigation === navigationVersion;
  try {
    if (runtime.memory?.attached && runtime.trainerId !== id) {
      await api.detach();
      if (!currentView()) return;
    }
    const response = await api.open(id);
    if (!currentView()) return;
    if (keybindControl) void closeKeybind();
    if (scriptHistory.trainerId !== id) { scriptHistory = newScriptHistory(id); $('script-results').open = false; $('control-search').value = ''; clearLauncherDrawingPanel(true); }
    selected = id; detail = response;
    hustle?.select(isHustle() ? id : null);
    updateOverlayShortcut(detail.overlayShortcut || overlayShortcut);
    const item = library.find(x => x.id === id) || { name: detail.name };
    selectedRevision = item.publishedAt;
    $('detail-name').textContent = detail.name;
    updatePanelTitle();
    if (detail.keybindingError) showToast(detail.keybindingError, true, 'error', 'keybindings-unavailable');
    $('detail-icon').replaceChildren(...iconNode(item, '').childNodes);
    $('control-count').textContent = detail.controls.length;
    $('published-at').textContent = item.publishedAt ? `Published ${new Date(item.publishedAt).toLocaleDateString()}` : '';
    renderControls(); $('library-view').hidden = true; $('detail-view').hidden = false;
    syncShellChrome();
    await refreshStatus();
    if (currentView() && selected === id && !overlayMode) $('back').focus();
  } catch (error) { if (currentView()) throw error; }
}
let lastLauncherDrawingPayload = null;
function buildLauncherSampleFrame() {
  return {
    controlName: 'Render preview sample',
    frame: {
      width: 640,
      height: 360,
      lifetimeMilliseconds: 2000,
      commands: [
        { kind: 'cornerBox', x: 252, y: 112, width: 76, height: 132, color: '#EF4444', thickness: 2, cornerLength: 16, outline: true },
        { kind: 'healthBar', x: 242, y: 112, width: 6, height: 132, current: 78, max: 100, color: '#22C55E', background: '#0F172AC8' },
        { kind: 'line', x: 320, y: 356, x2: 290, y2: 244, color: '#EF4444', thickness: 1.5, outline: true },
        { kind: 'text', x: 290, y: 90, text: 'Boss · 14m · 78 HP', color: '#F8FAFC', fontSize: 11, align: 'center', background: '#0F172AD8' },
        { kind: 'progressBar', x: 18, y: 18, width: 170, height: 16, current: 86, max: 100, color: '#38BDF8', text: 'Shield 86%', background: '#0F172AD0' },
        { kind: 'crosshair', x: 320, y: 180, radius: 10, gap: 4, color: '#22C55E', thickness: 1.5, outline: true }
      ]
    }
  };
}
function syncLauncherRenderOptions(options) {
  const opts = options || window.TrainerDrawingOptions?.get() || { opacity: 1, scale: 1, espStyle: 'auto', outlines: true, showGrid: true, fpsCap: 60 };
  const opacityInput = $('launcher-opt-opacity'), opacityVal = $('launcher-opt-opacity-val');
  const scaleInput = $('launcher-opt-scale'), scaleVal = $('launcher-opt-scale-val');
  const styleSelect = $('launcher-opt-esp-style'), fpsSelect = $('launcher-opt-fps-cap');
  const outlinesCheck = $('launcher-opt-outlines'), gridCheck = $('launcher-opt-grid');
  if (opacityInput && document.activeElement !== opacityInput) opacityInput.value = String(Math.round(opts.opacity * 100));
  if (opacityVal) opacityVal.textContent = `${Math.round(opts.opacity * 100)}%`;
  if (scaleInput && document.activeElement !== scaleInput) scaleInput.value = String(Math.round(opts.scale * 100));
  if (scaleVal) scaleVal.textContent = `${opts.scale.toFixed(2)}×`;
  if (styleSelect) styleSelect.value = opts.espStyle || 'auto';
  if (fpsSelect) fpsSelect.value = String(opts.fpsCap ?? 60);
  if (outlinesCheck) outlinesCheck.checked = opts.outlines !== false;
  if (gridCheck) gridCheck.checked = opts.showGrid !== false;
}
function renderLauncherDrawingFrame(payload, scrollIntoView = true) {
  const panel = $('launcher-drawing-panel');
  const canvas = $('launcher-drawing-canvas');
  const meta = $('launcher-drawing-meta');
  if (!panel || !canvas || !payload?.frame) return;
  if (payload.trainerId && selected && payload.trainerId !== selected) return;
  lastLauncherDrawingPayload = payload;
  const frame = payload.frame;
  const opts = window.TrainerDrawingOptions?.get() || { opacity: 1, scale: 1, espStyle: 'auto', outlines: true, showGrid: true, fpsCap: 60 };
  panel.hidden = false;
  $('toggle-render-options')?.setAttribute('aria-expanded', 'true');
  const stats = window.TrainerDrawingEngine?.renderPreviewViewport(canvas, frame, opts);
  const cmdCount = Array.isArray(frame.commands) ? frame.commands.length : 0;
  const label = payload.controlName ? `${payload.controlName} · ` : '';
  const styleLabel = opts.espStyle && opts.espStyle !== 'auto' ? ` · ${opts.espStyle}` : '';
  const timingLabel = stats && Number.isFinite(stats.elapsedMs) ? ` · ${stats.elapsedMs.toFixed(1)}ms` : '';
  if (meta) {
    meta.textContent = `${label}${cmdCount} draw cmd${cmdCount === 1 ? '' : 's'} · ${frame.width || 640}×${frame.height || 360}${styleLabel}${timingLabel}`;
  }
  if (scrollIntoView) panel.scrollIntoView?.({ behavior: 'smooth', block: 'nearest' });
}
function clearLauncherDrawingPanel(hidePanel = false) {
  const panel = $('launcher-drawing-panel');
  const canvas = $('launcher-drawing-canvas');
  const meta = $('launcher-drawing-meta');
  lastLauncherDrawingPayload = null;
  const opts = window.TrainerDrawingOptions?.get() || { opacity: 1, scale: 1, espStyle: 'auto', outlines: true, showGrid: true, fpsCap: 60 };
  if (canvas) window.TrainerDrawingEngine?.renderPreviewViewport(canvas, null, opts);
  if (meta) meta.textContent = 'Cleared';
  if (panel && hidePanel) {
    panel.hidden = true;
    $('toggle-render-options')?.setAttribute('aria-expanded', 'false');
  }
}
function showLibrary() {
  const previous = selected;
  if (keybindControl) closeKeybind();
  navigationVersion++;
  if ($('process-dialog').open) $('process-dialog').close();
  selected = null; detail = null; selectedRevision = null;
  clearLauncherDrawingPanel(true);
  hustle?.select(null);
  $('detail-view').hidden = true; $('library-view').hidden = false;
  renderLibrary(); (libraryCards.get(previous)?.card || $('cards').firstElementChild || $('cards')).focus();
}
function sameInputNumber(left, right, kind) {
  if (left === right) return true;
  const a = String(left).trim(), b = String(right).trim();
  if (kind === 'Float32' || kind === 'Float64') {
    // Published definitions already passed Core validation. Invariant floating
    // point input also permits thousands separators and preserves signed zero.
    const parse = text => kind === 'Float32' ? Math.fround(Number(text.replaceAll(',', ''))) : Number(text.replaceAll(',', ''));
    const first = parse(a), second = parse(b);
    return a.length > 0 && b.length > 0 && Number.isFinite(first) && Number.isFinite(second) && Object.is(first, second);
  }
  // Never round 64-bit choice values through a JavaScript Number.
  return /^[+-]?\d+$/.test(a) && /^[+-]?\d+$/.test(b) && BigInt(a) === BigInt(b);
}
function controlRequest(controlId) {
  const value = { id: selected, controlId };
  if (Number.isSafeInteger(menuKeyRequest)) value.menuRequest = menuKeyRequest;
  return value;
}
// Story and challenge tiles come from local image packs generated from the player's own
// game files. A missing pack or key leaves a plain tile with the name and state.
const STORY_TILE_PACK = 'hitman-story-tiles', CHALLENGE_TILE_PACK = 'hitman-challenge-tiles';
const tileImages = new Map(), storyTileKeys = new Map();
function tileImage(pack, key) {
  const id = pack + '/' + key;
  if (!tileImages.has(id)) {
    const request = typeof window.trainer.image === 'function' ? window.trainer.image(pack, key) : Promise.resolve(null);
    tileImages.set(id, Promise.resolve(request).then(url => typeof url === 'string' && url.startsWith('data:image/') ? url : null, () => null));
  }
  return tileImages.get(id);
}
// A tile completes on a second click, so one stray click never changes the game.
const TILE_ARM_MS = 4000;
function armedTile(tile, confirmText) {
  if (tile.classList.contains('armed')) {
    tile.classList.remove('armed'); clearTimeout(tile.armTimer);
    tile.querySelector('.story-tile-badge').textContent = tile.dataset.badge;
    return true;
  }
  for (const other of tile.parentElement?.querySelectorAll('.story-tile.armed') || []) armedTile(other);
  tile.classList.add('armed'); tile.querySelector('.story-tile-badge').textContent = confirmText;
  tile.armTimer = setTimeout(() => { if (tile.classList.contains('armed')) armedTile(tile); }, TILE_ARM_MS);
  return false;
}
function showTileImage(tile, art, pack, key) {
  tileImage(pack, key).then(url => { if (url && tile.isConnected) { const image = el('img'); image.src = url; image.alt = ''; art.append(image); } });
}
const STORY_TILE_BADGES = { Completed: '✓ Completed', Failed: '✕ Failed', Locked: 'Locked', Unlocked: 'Unlocked', Unavailable: 'Unavailable' };
function storyTile(row, slot, item) {
  const input = item.storyPicker;
  const state = Object.hasOwn(STORY_TILE_BADGES, row.value) ? row.value : 'Unavailable';
  const tile = el('button', 'story-tile ' + state.toLowerCase());
  tile.type = 'button'; tile.dataset.slot = String(slot);
  tile.disabled = state !== 'Locked' && state !== 'Unlocked';
  tile.setAttribute('aria-label', `${row.label}: ${state}`);
  const art = el('span', 'story-tile-art');
  const key = typeof row.subject === 'string' && /^tile:[0-9a-f]{16}$/i.test(row.subject) ? row.subject.slice(5).toLowerCase() : storyTileKeys.get(row.label);
  if (key) { storyTileKeys.set(row.label, key); showTileImage(tile, art, STORY_TILE_PACK, key); }
  tile.dataset.badge = STORY_TILE_BADGES[state];
  if (!tile.disabled) tile.title = 'Click to choose, then click again to complete this story';
  tile.append(art, el('span', 'story-tile-badge', STORY_TILE_BADGES[state]), el('span', 'story-tile-name', row.label));
  tile.addEventListener('click', () => {
    if (tile.disabled) return;
    if (input.value !== String(slot)) { input.value = String(slot); input.dispatchEvent(new Event('change')); }
    if (armedTile(tile, 'Click again to complete')) item.run?.({ slot: String(slot), action: '1' });
  });
  return tile;
}
function markStoryTile(item) {
  for (const tile of item.storyGrid?.children || []) tile.classList.toggle('selected', tile.dataset.slot === item.storyPicker.value);
}
// A challenge tile: completed, a progress counter, or incomplete. The trainer can complete
// only challenges it can cause through the game, which the script marks ";complete".
function challengeTile(row, number, item) {
  const completed = row.value === 'Completed', unavailable = row.value === 'Status unavailable';
  const subject = typeof row.subject === 'string' ? row.subject.match(/^ctile:([A-Za-z0-9][A-Za-z0-9._-]{0,127})?(;complete)?$/) : null;
  const completable = Boolean(subject?.[2]) && !completed && !unavailable;
  const tile = el('button', 'story-tile challenge-tile ' + (completed ? 'completed' : unavailable ? 'unavailable' : 'incomplete') + (completable ? ' completable' : ''));
  tile.type = 'button'; tile.dataset.challenge = String(number);
  tile.setAttribute('aria-label', `${row.label}: ${row.value}${completable ? ', can be completed' : ''}`);
  tile.title = completed ? '' : completable ? 'Click twice to complete this challenge through the game' : 'HITMAN\u2019s server decides this challenge. Complete it in the mission.';
  const art = el('span', 'story-tile-art');
  if (subject?.[1]) showTileImage(tile, art, CHALLENGE_TILE_PACK, subject[1]);
  tile.dataset.badge = completed ? '✓ Completed' : row.value;
  tile.append(art, el('span', 'story-tile-badge', tile.dataset.badge), el('span', 'story-tile-name', row.label));
  tile.addEventListener('click', () => {
    if (completed) return;
    if (!completable) { showToast(`${row.label} can\u2019t be completed from the trainer. HITMAN\u2019s server decides it from what you do in the mission.`, true); return; }
    if (armedTile(tile, 'Click again to complete')) item.run?.({ challenge: String(number) });
  });
  return tile;
}
function updateChallengeGrid(item) {
  const current = observation => attached() && !connectionError && observation?.controlId === item.control.id &&
    observation.trainerId === selected && observation.generation === scriptGeneration;
  const marker = scriptHistory.observations.get('hitman.challenges');
  const count = current(marker) && /^\d{1,2}$/.test(marker.value) ? Number(marker.value) : 0;
  const rows = [];
  for (let n = 1; n <= count; n++) {
    const row = scriptHistory.observations.get('hitman.challenge.' + n);
    if (!current(row) || row.runId !== marker.runId) { rows.length = 0; break; }
    rows.push(row);
  }
  const version = rows.length ? `${marker.runId}/${marker.revision}/${rows.map(row => row.revision).join(',')}` : '';
  if (item.challengeGrid.dataset.version === version) return;
  item.challengeGrid.dataset.version = version;
  item.challengeTitle.textContent = rows.length ? `${marker.label} · ${marker.subject}` : '';
  item.challengeGrid.replaceChildren(...rows.map((row, i) => challengeTile(row, i + 1, item)));
  item.challengeGrid.hidden = item.challengeTitle.hidden = rows.length === 0;
}
// Mission item tiles give the item to 47 on one click, through the same request as the
// control's button; the grid refreshes when the script reports the new carried counts.
const ITEM_TILE_PACK = 'hitman-item-tiles';
function itemTile(row, number, item) {
  const subject = typeof row.subject === 'string' ? row.subject.match(/^itile:([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/) : null;
  const carried = typeof row.value === 'string' && row.value.startsWith('In inventory');
  const tile = el('button', 'story-tile item-tile ' + (carried ? 'carried' : 'available'));
  tile.type = 'button'; tile.dataset.item = String(number);
  tile.setAttribute('aria-label', `${row.label}: ${row.value}. Give to 47`);
  tile.title = carried ? 'Click to give 47 another one' : 'Click to give this item to 47';
  const art = el('span', 'story-tile-art');
  if (subject) showTileImage(tile, art, ITEM_TILE_PACK, subject[1]);
  tile.dataset.badge = carried ? '✓ ' + row.value : 'Give';
  const badge = el('span', 'story-tile-badge', tile.dataset.badge);
  tile.append(art, badge, el('span', 'story-tile-name', row.label));
  tile.addEventListener('click', () => {
    if (tile.classList.contains('busy')) return;
    tile.classList.add('busy'); badge.textContent = 'Giving…';
    Promise.resolve(item.run?.({ item: String(number) })).finally(() => { tile.classList.remove('busy'); badge.textContent = tile.dataset.badge; });
  });
  return tile;
}
function updateItemGrid(item) {
  const current = observation => attached() && !connectionError && observation?.controlId === item.control.id &&
    observation.trainerId === selected && observation.generation === scriptGeneration;
  const marker = scriptHistory.observations.get('hitman.items');
  const count = current(marker) && /^\d{1,2}$/.test(marker.value) ? Number(marker.value) : 0;
  const rows = [];
  for (let n = 1; n <= count; n++) {
    const row = scriptHistory.observations.get('hitman.item.' + n);
    if (!current(row) || row.runId !== marker.runId) { rows.length = 0; break; }
    rows.push(row);
  }
  const version = rows.length ? `${marker.runId}/${marker.revision}/${rows.map(row => row.revision).join(',')}` : '';
  if (item.itemGrid.dataset.version === version) return;
  item.itemGrid.dataset.version = version;
  item.itemTitle.textContent = rows.length ? `${marker.label} · ${marker.subject} · click one to give it to 47` : '';
  item.itemGrid.replaceChildren(...rows.map((row, i) => itemTile(row, i + 1, item)));
  item.itemGrid.hidden = item.itemTitle.hidden = rows.length === 0;
}
function updateStoryPicker(item) {
  const input = item.storyPicker;
  const marker = scriptHistory.observations.get('hitman.stories');
  const current = observation => attached() && !connectionError && observation?.controlId === item.control.id &&
    observation.trainerId === selected && observation.generation === scriptGeneration;
  const latest = latestScriptRun(item.control.id);
  const failed = latest && latest.revision >= (marker?.revision ?? 0) && ['failed', 'stopped', 'timedOut'].includes(latest.status?.state);
  const hasList = !failed && current(marker) && /^\d{1,3}$/.test(marker.value);
  const count = hasList ? Number(marker.value) : 0;
  const rows = [];
  for (let slot = 1; slot <= count; slot++) {
    const row = scriptHistory.observations.get('hitman.story.' + slot);
    if (!current(row) || !(row.runId === marker.runId || row.subject === 'Applied' && row.revision > marker.revision)) {
      rows.length = 0; break;
    }
    rows.push(row);
  }
  const listId = hasList ? marker.runId : '';
  const version = listId + '/' + rows.map(row => row.revision).join(',');
  if (input.dataset.version === version) return;
  const selectedSlot = input.dataset.list === listId ? input.value : '0';
  input.dataset.version = version;
  input.dataset.list = listId;
  const refresh = el('option', '', 'List or refresh mission stories'); refresh.value = '0';
  input.replaceChildren(refresh, ...rows.map((row, i) => {
    const option = el('option', '', row.label + ' · ' + row.value);
    option.value = String(i + 1);
    option.disabled = row.value !== 'Locked' && row.value !== 'Unlocked';
    option.dataset.unlocked = String(row.value === 'Unlocked');
    return option;
  }));
  input.value = selectedSlot;
  if (!input.selectedOptions.length || input.selectedOptions[0].disabled) input.value = '0';
  if (item.storyGrid) {
    item.storyGrid.replaceChildren(...rows.map((row, i) => storyTile(row, i + 1, item)));
    item.storyGrid.hidden = rows.length === 0;
  }
  input.dispatchEvent(new Event('change'));
}
function renderControls() {
  controlRows.clear();
  $('controls').replaceChildren(...detail.controls.map((control, index) => {
    const row = el('div', 'control-row');
    row.addEventListener('pointerdown', event => {
      if (gameMenuMode) highlightMenuControl(control.id, false, menuInputs.findIndex(input => input.parentElement.contains(event.target)));
    });
    row.append(el('span', 'control-number', String(index + 1).padStart(2, '0')));
    const copy = el('div', 'control-copy'); copy.append(el('h3', '', control.name));
    const status = el('div', 'control-subtitle'); copy.append(status); row.append(copy);
    const inputs = [];
    let storyPicker, storyGrid;
    for (const parameter of control.parameters || []) {
      const namedStory = parameter.key === 'slot' && parameter.useSlider && control.script?.includes('"hitman.story."');
      const label = el('label', 'script-input'); label.append(el('span', '', namedStory ? 'Mission story' : parameter.label));
      let input, choiceButtons;
      if (namedStory) {
        storyPicker = input = el('select');
        input.addEventListener('change', () => {
          const option = input.selectedOptions[0], flag = inputs.find(field => field.key === 'unlocked');
          if (flag && option?.dataset.unlocked !== undefined) flag.element.checked = option.dataset.unlocked === 'true';
          if (storyGrid) markStoryTile({ storyGrid, storyPicker: input });
        });
      } else if (parameter.kind === 'Choice') {
        input = el('select');
        for (const choice of parameter.choices || []) { const option = el('option', '', choice.label); option.value = choice.value; input.append(option); }
        input.value = (parameter.choices || []).find(choice => parameter.textChoices ? choice.value === parameter.defaultValue : sameInputNumber(choice.value, parameter.defaultValue, parameter.valueKind))?.value ?? parameter.defaultValue;
      } else {
        input = el('input');
        input.type = parameter.kind === 'Boolean' ? 'checkbox' : parameter.useSlider ? 'range' : 'text';
        if (parameter.useSlider) { input.min = parameter.minimum; input.max = parameter.maximum; input.step = parameter.step; }
        else if (parameter.kind === 'Number') input.inputMode = 'decimal';
        if (input.type === 'checkbox') input.checked = ['true', '1'].includes(String(parameter.defaultValue).trim().toLowerCase());
        // A range input clamps immediately; install its declared range before
        // assigning a default that may exceed the HTML default maximum of 100.
        else input.value = parameter.defaultValue;
      }
      input.setAttribute('aria-label', `${control.name}: ${namedStory ? 'Mission story' : parameter.label}`); label.append(input);
      // Chromium's native select popup lives in a separate window. Cycle the same
      // underlying value with mouse buttons so the game can keep keyboard focus.
      if (input.type === 'select-one') {
        const stepper = el('span', 'game-menu-choice'), shown = el('output', '', input.selectedOptions[0]?.textContent || '');
        choiceButtons = [-1, 1].map(direction => {
          const button = el('button', 'button subtle', direction < 0 ? '‹' : '›');
          button.type = 'button';
          button.setAttribute('aria-label', `${direction < 0 ? 'Previous' : 'Next'} ${parameter.label}`);
          button.addEventListener('click', event => {
            event.preventDefault();
            adjustMenuInput(input, direction);
          });
          return button;
        });
        input.addEventListener('change', () => { shown.textContent = input.selectedOptions[0]?.textContent || ''; });
        stepper.append(choiceButtons[0], shown, choiceButtons[1]); label.append(stepper);
      }
      if (input.type === 'range') { const shown = el('output', '', input.value); input.addEventListener('input', () => { shown.textContent = input.value; }); label.append(shown); }
      copy.append(label); inputs.push({ key: parameter.key, element: input, choiceButtons });
      if (namedStory) { storyGrid = el('div', 'story-grid'); storyGrid.hidden = true; copy.append(storyGrid); }
    }
    let challengeGrid, challengeTitle;
    if (control.script?.includes('"hitman.challenge."')) {
      challengeTitle = el('p', 'tile-grid-title'); challengeTitle.hidden = true;
      challengeGrid = el('div', 'story-grid challenge-grid'); challengeGrid.hidden = true;
      copy.append(challengeTitle, challengeGrid);
    }
    let itemGrid, itemTitle;
    if (control.script?.includes('"hitman.item."')) {
      itemTitle = el('p', 'tile-grid-title'); itemTitle.hidden = true;
      itemGrid = el('div', 'story-grid item-grid'); itemGrid.hidden = true;
      copy.append(itemTitle, itemGrid);
    }
    const inputValues = () => Object.fromEntries(inputs.map(({ key, element }) => [key, element.type === 'checkbox' ? String(element.checked) : element.value]));
    if (inputs.length) copy.append(el('div', 'control-subtitle', 'Inputs apply on activation. Hotkeys use saved defaults.'));
    let slider, output;
    if (control.kind === 'Slider') {
      const wrap = el('div', 'slider-wrap'); slider = el('input'); slider.type = 'range';
      slider.min = control.minimum; slider.max = control.maximum; slider.step = control.step > 0 ? control.step : 1; slider.value = control.value;
      slider.setAttribute('aria-label', `${control.name} value`);
      output = el('output', '', slider.value); slider.addEventListener('input', () => { output.textContent = slider.value; });
      wrap.append(slider, output); copy.append(wrap);
    }
    const keybind = el('button', 'keybind-button' + (control.customHotkey ? ' custom' : ''), control.hotkey || 'Set shortcut');
    keybind.type = 'button'; keybind.title = 'Customize this control’s keyboard shortcut';
    keybind.setAttribute('aria-label', `Change keybind for ${control.name}${control.hotkey ? ': ' + control.hotkey : ''}`);
    keybind.addEventListener('click', () => { void openKeybind(control); }); row.append(keybind);
    const scriptToggle = control.kind === 'ScriptToggle';
    const toggle = control.kind === 'Toggle' || control.kind === 'Watch' || scriptToggle;
    const button = el('button', toggle ? 'switch' : 'button control-action', toggle ? undefined : control.kind === 'Script' ? 'Run script' : 'Apply');
    button.setAttribute('aria-label', `${control.kind === 'Watch' ? 'Watch' : toggle ? 'Toggle' : 'Activate'} ${control.name}`);
    if (toggle) { button.setAttribute('role', 'switch'); button.setAttribute('aria-checked', 'false'); }
    // Tiles run the control with explicit input overrides; the form keeps its own values.
    const run = (overrides = {}) => action(async () => {
      const state = runtime.controls?.find(x => x.controlId === control.id);
      const enabled = state?.enabled;
      const value = controlRequest(control.id);
      if (inputs.length) value.inputs = { ...inputValues(), ...overrides };
      if (slider) value.value = slider.value;
      const previousRun = latestScriptRun(control.id)?.runId;
      if (scriptToggle) value.enabled = !(state?.stateKnown === true && enabled);
      try {
        if (toggle && enabled && !scriptToggle) await api.disable(value);
        else {
          const res = await api.activate(value);
          if (res?.drawingFrame) {
            renderLauncherDrawingFrame({ trainerId: selected, controlId: control.id, controlName: control.name, frame: res.drawingFrame });
          }
        }
      }
      catch (error) { if (control.kind === 'Script' || scriptToggle) showScriptRequestError(control, error, previousRun); throw error; }
    });
    button.addEventListener('click', () => run());
    row.append(button);
    let offButton;
    if (scriptToggle) {
      // An uncertain state must still offer an explicit off action; clicking
      // the main switch from unknown requests on rather than guessing.
      offButton = el('button', 'button script-toggle-off', 'Run off');
      offButton.setAttribute('aria-label', `Run off action for ${control.name}`);
      offButton.addEventListener('click', () => action(async () => {
        const previousRun = latestScriptRun(control.id)?.runId;
        try { await api.activate({ ...controlRequest(control.id), enabled: false, ...(inputs.length ? { inputs: inputValues() } : {}) }); }
        catch (error) { showScriptRequestError(control, error, previousRun); throw error; }
      }));
      row.append(offButton);
    }
    const menuInputs = inputs.map(parameter => parameter.element).filter(input => ['select-one', 'range', 'checkbox'].includes(input.type));
    if (slider) menuInputs.push(slider);
    controlRows.set(control.id, { control, row, status, button, slider, offButton, keybind, inputs, menuInputs, storyPicker, storyGrid, challengeGrid, challengeTitle, itemGrid, itemTitle, run }); return row;
  }));
  updateControls();
  applyControlSearch();
  if (gameMenuMode) highlightMenuControl(menuSelection);
}
function highlightMenuControl(id, scroll = false, field = -1) {
  const visible = [...controlRows].filter(([, item]) => !item.row.hidden);
  const next = visible.some(([controlId]) => controlId === id) ? id : visible[0]?.[0];
  if (menuSelection !== next || menuField >= (controlRows.get(next)?.menuInputs.length || 0)) menuField = 0;
  menuSelection = next;
  if (field >= 0) menuField = field;
  for (const [controlId, item] of controlRows) {
    const selected = gameMenuMode && menuSelection === controlId;
    item.row.classList.toggle('game-menu-selected', selected);
    item.menuInputs.forEach((input, index) => input.parentElement.classList.toggle('game-menu-field', selected && index === menuField));
  }
  if (scroll) controlRows.get(menuSelection)?.row.scrollIntoView?.({ block: 'nearest' });
}
function adjustMenuInput(input, direction) {
  if (!input || input.disabled) return;
  if (input.type === 'select-one' && input.options.length) {
    const available = Array.from(input.options).filter(option => !option.disabled);
    if (!available.length) return;
    const index = available.indexOf(input.selectedOptions[0]);
    input.value = available[(index + direction + available.length) % available.length].value;
  }
  else if (input.type === 'range') { if (direction > 0) input.stepUp(); else input.stepDown(); }
  else if (input.type === 'checkbox') input.checked = direction > 0;
  else return;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  input.dispatchEvent(new Event('change', { bubbles: true }));
}
function gameMenuKey(action) {
  if (!gameMenuMode || !attached() || connectionError || !controlRows.size) return;
  if (action === 'search') { void focusControlSearch(); return; }
  const current = controlRows.get(menuSelection);
  if (!current || current.row.hidden) return;
  if (action === 'activate') { current.button.click(); return; }
  if (action === 'off') {
    if (current.offButton) current.offButton.click();
    else if (['Toggle', 'Watch'].includes(current.control.kind) && current.button.getAttribute('aria-checked') === 'true') current.button.click();
    return;
  }
  if (action === 'field') {
    if (current.menuInputs.length) highlightMenuControl(menuSelection, true, (menuField + 1) % current.menuInputs.length);
    return;
  }
  if (action === 'increase' || action === 'decrease') { adjustMenuInput(current.menuInputs[menuField], action === 'increase' ? 1 : -1); return; }
  if (action !== 'next' && action !== 'previous') return;
  const ids = [...controlRows].filter(([, item]) => !item.row.hidden).map(([id]) => id);
  highlightMenuControl(ids[(ids.indexOf(menuSelection) + (action === 'next' ? 1 : -1) + ids.length) % ids.length], true);
}
function updatePanelTitle() {
  if (!overlayMode || !detail) return;
  const suffix = internalMenuMode ? ' · Internal menu' : gameMenuMode ? ' · Game menu' : ' · Overlay';
  $('overlay-title').textContent = detail.name + suffix;
  document.title = detail.name + suffix;
}
function setGameMenuMode(enabled, internal = false) {
  if (!overlayMode) return;
  gameMenuMode = enabled; internalMenuMode = enabled && internal;
  updatePanelTitle();
  document.body.classList.toggle('game-menu', enabled);
  document.body.classList.toggle('internal-menu', internalMenuMode);
  if (internalMenuMode) {
    overlayMotionRevision++; overlayMotion?.cancel(); overlayMotion = null;
    document.body.inert = false;
  }
  $('game-menu-help').hidden = !enabled;
  $('control-search').readOnly = enabled;
  $('control-search').placeholder = enabled ? 'Click Search to find an option…' : 'Find a control or shortcut…';
  $('control-search-shortcut').textContent = enabled ? 'Ctrl Shift F' : 'Ctrl K';
  $('control-search').setAttribute('aria-keyshortcuts', enabled ? 'Control+Shift+f' : 'Control+k Control+f');
  $('control-search-edit').hidden = !enabled;
  $('switch-to-game-menu').hidden = enabled;
  if (enabled && keybindControl) void closeKeybind();
  if (!enabled) $('game-menu-key-status').hidden = true;
  highlightMenuControl(menuSelection);
  updateControls(); applyControlSearch();
}
function updateControls() {
  const states = new Map((runtime.controls || []).map(state => [state.controlId, state]));
  const bindings = new Map((attached() ? runtime.bindings || detail?.bindings || [] : []).map(binding => [binding.controlId, binding]));
  const current = latestScriptRun();
  for (const [id, item] of controlRows) {
    const state = states.get(id);
    const binding = bindings.get(id);
    const enabled = attached() && Boolean(state?.enabled);
    const updateEligible = detail?.compatibleControlIds?.includes(id) === true;
    const updateBlocked = detail?.buildMatches === false && !updateEligible;
    const gated = !attached() || detail?.published === false || updateBlocked || binding?.success === false || runtime.memory?.writesPaused;
    const compatibility = binding?.success === false ? ` · ${textValue(binding.message, 240)}` :
      binding?.success === true ? ` · bindings verified (${(Math.max(0, Number(binding.elapsedMilliseconds) || 0) / 1000).toFixed(2)} s)` :
      updateBlocked ? ' · game update: review in Maker' : detail?.buildMatches === false ? ' · field check before use' : '';
    item.button.disabled = busy || (gated && !enabled);
    item.keybind.disabled = busy || Boolean(connectionError);
    if (item.slider) item.slider.disabled = busy || gated;
    for (const input of item.inputs || []) {
      input.element.disabled = busy || gated || (gameMenuMode && input.element.type === 'text');
      for (const button of input.choiceButtons || []) button.disabled = busy || gated;
    }
    item.button.setAttribute('aria-checked', String(enabled));
    item.status.classList.toggle('error', Boolean(state?.error) || binding?.success === false);
    item.status.classList.toggle('active', enabled);
    if (item.control.kind === 'ScriptToggle') {
      const run = latestScriptRun(id);
      const known = attached() && state?.stateKnown === true;
      const applying = attached() && Boolean(state?.busy);
      item.button.disabled = busy || gated || applying || Boolean(current?.status?.running && !current.stale);
      item.button.setAttribute('aria-checked', String(known && enabled));
      item.button.classList.toggle('unknown', !known);
      item.button.setAttribute('aria-label', `Run ${known && enabled ? 'off' : 'on'} action for ${item.control.name}${known ? '' : ' · state unknown'}`);
      item.status.classList.toggle('active', known && enabled);
      item.status.classList.toggle('error', Boolean(state?.error) || binding?.success === false);
      const label = applying ? `Applying${typeof run?.toggleEnabled === 'boolean' ? run.toggleEnabled ? ' on' : ' off' : ''} · state unknown` :
        known ? `Last applied: ${enabled ? 'On' : 'Off'}${state.appliedAt ? ` · ${checkedTime(state.appliedAt)}` : ''}` : 'Unknown · choose an on or off action';
      item.status.textContent = `${label}${state?.error ? ` · ${textValue(state.error, 240)}` : !attached() ? ' · attach to use' : ''}${compatibility}`;
      item.offButton.hidden = known;
      item.offButton.disabled = item.button.disabled;
      continue;
    }
    if (item.control.kind === 'Script') {
      const run = latestScriptRun(id);
      item.button.disabled = busy || gated || Boolean(current?.status?.running && !current.stale);
      item.status.classList.toggle('error', Boolean(run?.status?.error) || binding?.success === false);
      item.status.classList.toggle('active', Boolean(run?.status?.running && !run.stale && attached()));
      item.status.textContent = `${scriptRunLabel(run)}${run?.status?.error ? ` · ${textValue(run.status.error, 240)}` : run?.stale ? ' · previous session' : !attached() ? ' · attach to run' : ''}${compatibility}`;
      continue;
    }
    const types = { Toggle: 'Freeze value', Watch: 'Live value', Script: 'C# script', Slider: 'Adjust value', Button: 'Set value' };
    item.status.textContent = state?.error || (enabled ? `${item.control.kind === 'Watch' ? 'Watching' : 'Active'}${state?.value != null ? ` · ${state.value}` : ''}` : `${types[item.control.kind] || 'Control'}${!attached() ? ' · attach to use' : state?.value != null ? ` · ${state.value}` : ' · off'}${compatibility}`);
  }
  renderScriptResults();
}
async function attachTrainer(verified) {
  const owner = selected, navigation = navigationVersion, epoch = connectionEpoch;
  const currentView = () => owner === selected && navigation === navigationVersion && epoch === connectionEpoch && !connectionError;
  if (!owner || !currentView()) return;
  if (isHustle() && !verified) return hustle?.connect();
  try {
    const available = verified ? { matches: [verified] } : await api.open(owner);
    if (!currentView()) return;
    const matches = available.matches || [];
    if (!matches.length) throw new Error('Launch the game first, then attach its trainer.');
    let process = matches[0];
    if (matches.length > 1) process = await pickProcess(matches);
    if (!process || !currentView()) return;
    await api.attach({ id: owner, processId: process.processId, startTimeUtcTicks: process.startTimeUtcTicks });
    if (!currentView()) return;
    const response = await api.open(owner);
    if (!currentView()) return;
    detail = response;
    renderControls();
    showToast(detail.buildMatches === false ? 'Attached. Eligible controls will check compatibility before running.' : 'Trainer attached. Controls are ready to enable.', false, 'success');
  } catch (error) { if (currentView()) throw error; }
}
function updateKeybindingLabels(controls) {
  if (!detail) return;
  for (const update of controls || []) {
    const item = controlRows.get(update.id);
    if (!item) continue;
    Object.assign(item.control, { hotkey: update.hotkey, defaultHotkey: update.defaultHotkey, customHotkey: update.customHotkey });
    item.keybind.textContent = update.hotkey || 'Set shortcut';
    item.keybind.classList.toggle('custom', Boolean(update.customHotkey));
    item.keybind.setAttribute('aria-label', `Change keybind for ${item.control.name}${update.hotkey ? ': ' + update.hotkey : ''}`);
  }
  applyControlSearch();
}
function updateOverlayShortcut(value) {
  if (!value || typeof value.hotkey !== 'string') return;
  overlayShortcut = { hotkey: value.hotkey, defaultHotkey: value.defaultHotkey || 'Control+Shift+Space', customHotkey: Boolean(value.customHotkey) };
  const label = value.hotkey ? value.hotkey.replace(/Control/g, 'Ctrl').replaceAll('+', ' ') : 'Set shortcut';
  $('overlay-keybind').textContent = 'Overlay shortcut · ' + label;
  $('overlay-shortcut').textContent = label;
  for (const button of [$('overlay-keybind'), $('overlay-shortcut')]) {
    button.setAttribute('aria-label', `Change show/hide overlay shortcut${value.hotkey ? ': ' + value.hotkey : ': disabled'}`);
    button.title = value.hotkey ? `${value.hotkey} shows or hides the overlay while a trainer is attached. Click to change.` : 'The overlay shortcut is disabled. Click to choose one.';
    button.classList.toggle('custom', overlayShortcut.customHotkey);
  }
}
function renderOverlayPreferences() {
  const disabled = !overlayPreferencesLoaded || overlayPreferencesSaving;
  $('overlay-style').disabled = disabled;
  $('overlay-style').value = overlayPreferences.appearance;
  $('internal-menu-size').value = overlayPreferences.menuSize;
  $('internal-menu-size').disabled = disabled;
  const selectedStyle = overlayStyles.find(style => style.id === overlayPreferences.appearance);
  $('overlay-style-description').textContent = selectedStyle.description;
  for (const style of overlayStyles) {
    document.body.classList.toggle('overlay-' + style.id, overlayMode && style.id === overlayPreferences.appearance);
  }
  if (overlayMode) {
    if (selectedStyle.family) {
      if (document.body.dataset.overlayMaterial !== selectedStyle.id) document.body.dataset.overlayMaterial = selectedStyle.id;
    } else {
      delete document.body.dataset.overlayMaterial;
    }
    document.documentElement.style.backgroundColor = selectedStyle.nativeGlass ? '' : selectedStyle.background;
  }
  $('overlay-lock-to-game').disabled = disabled;
  $('overlay-lock-to-game').checked = overlayPreferences.lockToGame;
  const lock = $('overlay-lock');
  lock.disabled = disabled;
  lock.textContent = overlayPreferences.lockToGame ? 'Locked to game' : 'Lock to game';
  lock.setAttribute('aria-pressed', String(overlayPreferences.lockToGame));
  lock.title = overlayPreferences.lockToGame
    ? 'Following the game window. Drag the title bar to move the panel; click to unlock it.'
    : 'Keep this panel in place over the game window. Drag the title bar to move it.';
  $('overlay-preferences-status').textContent = overlayPreferencesSaving ? 'Saving overlay settings…' : overlayPreferencesError ||
    (overlayPreferences.lockToGame ? overlayLockState?.locked ? overlayLockState.reason : 'Waiting for the attached game window' : '');
  document.body.classList.toggle('overlay-opaque', overlayMode && !selectedStyle.nativeGlass);
  document.body.classList.toggle('overlay-material', overlayMode && !['glass', 'solid'].includes(selectedStyle.id));
  document.body.classList.toggle('overlay-locked', overlayMode && overlayPreferences.lockToGame);
}
function updateOverlayPreferences(value) {
  if (!value || !overlayStyles.some(style => style.id === value.appearance) || typeof value.lockToGame !== 'boolean' || !Number.isSafeInteger(value.revision) || value.revision < 0)
    return false;
  const menuSize = value.menuSize === undefined ? 'wide' : value.menuSize;
  if (!Array.from($('internal-menu-size').options).some(option => option.value === menuSize)) return false;
  if (value.revision < overlayPreferences.revision) return true;
  if (value.lockToGame !== overlayPreferences.lockToGame) overlayLockState = null;
  overlayPreferences = { appearance: value.appearance, lockToGame: value.lockToGame, menuSize, revision: value.revision };
  overlayPreferencesLoaded = true; overlayPreferencesError = ''; renderOverlayPreferences(); return true;
}
async function refreshOverlayPreferences() {
  try {
    if (typeof api.getOverlayPreferences !== 'function' || !updateOverlayPreferences(await api.getOverlayPreferences()))
      throw new Error('Overlay settings are unavailable. Restart the updated Launcher to change them.');
  } catch (error) {
    // A shared update may have confirmed the settings while this first read was pending.
    if (!overlayPreferencesLoaded) { overlayPreferencesError = error.message || String(error); renderOverlayPreferences(); }
  }
}
async function saveOverlayPreferences(patch) {
  if (!overlayPreferencesLoaded || overlayPreferencesSaving) return;
  overlayPreferencesSaving = true; overlayPreferencesError = ''; renderOverlayPreferences();
  try {
    if (!updateOverlayPreferences(await api.setOverlayPreferences(patch))) throw new Error('The updated overlay settings were not confirmed.');
  } catch (error) {
    overlayPreferencesError = error.message || String(error); showToast(overlayPreferencesError, true);
  } finally { overlayPreferencesSaving = false; renderOverlayPreferences(); }
}
async function animateOverlay(data) {
  if (!overlayMode || !Number.isSafeInteger(data?.token) || data.token <= overlayMotionToken || typeof data.visible !== 'boolean') return;
  overlayMotionToken = data.token;
  const revision = ++overlayMotionRevision;
  const body = document.body, visible = data.visible;
  if (!visible && keybindControl) void closeKeybind();
  const shown = { opacity: '1', transform: 'translateY(0px) scale(1)' };
  const hidden = { opacity: '0', transform: 'translateY(10px) scale(.97)' };
  const initial = body.getAnimations?.().some(animation => animation.animationName === 'overlay-appear');
  const previous = overlayMotion || initial ? getComputedStyle(body) : null;
  const from = previous ? { opacity: previous.opacity, transform: previous.transform } : visible ? hidden : shown;
  const to = visible ? shown : hidden;
  body.classList.add('overlay-motion-managed');
  overlayMotion?.cancel(); overlayMotion = null;
  body.inert = !visible;
  const reduced = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
  if (data.animate !== false && !reduced && typeof body.animate === 'function') {
    const animation = body.animate([from, to], { duration: visible ? 200 : 150, easing: visible ? 'cubic-bezier(.16,1,.3,1)' : 'cubic-bezier(.4,0,1,1)', fill: 'both' });
    overlayMotion = animation;
    try { await animation.finished; } catch { /* A newer visibility request can reverse this motion. */ }
  }
  if (revision !== overlayMotionRevision) return;
  Object.assign(body.style, to);
  overlayMotion?.cancel(); overlayMotion = null;
  try { await api.overlayMotionDone({ token: data.token, visible }); } catch { /* The window may have closed during cleanup. */ }
}
async function openKeybind(control, overlay = false) {
  if (keybindControl || busy || connectionError || !selected) return;
  const owner = selected, navigation = navigationVersion, epoch = connectionEpoch;
  const editor = keybindControl = { trainerId: owner, control, overlay };
  try {
    await api.keybindEditing(true);
    if (keybindControl !== editor) return;
    if (owner !== selected || navigation !== navigationVersion || epoch !== connectionEpoch) { await closeKeybind(); return; }
    keybindValue = control.hotkey || '';
    $('keybind-title').textContent = control.name;
    $('keybind-description').textContent = overlay ? `Shows or hides the overlay while a trainer is attached. Default: ${control.defaultHotkey}` : `Personal keybind · Default: ${control.defaultHotkey || 'None'}`;
    $('keybind-input').value = keybindValue;
    $('keybind-error').hidden = true;
    $('keybind-dialog').showModal(); $('keybind-input').focus();
  } catch (error) {
    if (keybindControl !== editor) return;
    await closeKeybind();
    if (epoch === connectionEpoch) showToast(error.message, true);
  }
}
async function closeKeybind() {
  if (keybindSaving) {
    keybindClosePending = true;
    // A save may finish after the native window restores global shortcuts.
    // Remove the recorder immediately; release its ownership when saving settles.
    if ($('keybind-dialog').open) $('keybind-dialog').close();
    return;
  }
  keybindClosePending = false;
  const previous = keybindControl; keybindControl = null;
  if ($('keybind-dialog').open) $('keybind-dialog').close();
  if (previous) {
    try { await api.keybindEditing(false); }
    catch (error) { showToast(error.message, true); }
  }
}
async function saveKeybind(event) {
  event.preventDefault();
  if (!keybindControl || keybindSaving) return;
  const owner = keybindControl;
  keybindSaving = true;
  for (const button of $('keybind-form').querySelectorAll('button')) button.disabled = true;
  $('keybind-error').hidden = true;
  try {
    if (owner.overlay) updateOverlayShortcut(await api.setOverlayShortcut({ id: owner.trainerId, key: keybindValue }));
    else {
      const updated = await api.setKeybind({ id: owner.trainerId, controlId: owner.control.id, key: keybindValue });
      if (selected === owner.trainerId) updateKeybindingLabels(updated.controls);
    }
    keybindSaving = false; await closeKeybind();
    showToast('Your shortcut was saved.', false, 'success');
  } catch (error) {
    $('keybind-error').textContent = error.message || String(error); $('keybind-error').hidden = false;
    if (keybindClosePending) showToast(error.message || String(error), true);
  }
  finally {
    keybindSaving = false;
    for (const button of $('keybind-form').querySelectorAll('button')) button.disabled = false;
    if (keybindClosePending) await closeKeybind();
  }
}
$('keybind-input').addEventListener('keydown', event => {
  if (event.key === 'Tab' || event.key === 'Escape') return;
  event.preventDefault();
  if (['Control', 'Alt', 'Shift', 'Meta'].includes(event.key)) return;
  // Shift changes top-row digits into punctuation in KeyboardEvent.key.
  const shiftedDigit = event.shiftKey && /^Digit(\d)$/.exec(event.code);
  const key = shiftedDigit ? shiftedDigit[1] : ({ ' ': 'Space', ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left', ArrowRight: 'Right' })[event.key] || event.key;
  if (event.metaKey || !/^(F([1-9]|1[0-9]|2[0-4])|[a-z0-9]|Space|Home|End|Insert|Delete|PageUp|PageDown|Up|Down|Left|Right)$/i.test(key)) {
    $('keybind-error').textContent = 'Use a letter, number, function key or navigation key, with optional Ctrl, Alt and Shift.'; $('keybind-error').hidden = false; return;
  }
  keybindValue = [...(event.ctrlKey ? ['Control'] : []), ...(event.altKey ? ['Alt'] : []), ...(event.shiftKey ? ['Shift'] : []), key.length === 1 ? key.toUpperCase() : key].join('+');
  $('keybind-input').value = keybindValue; $('keybind-error').hidden = true;
});
$('keybind-form').addEventListener('submit', saveKeybind);
$('keybind-cancel').addEventListener('click', () => { void closeKeybind(); });
$('keybind-dialog').addEventListener('cancel', event => { event.preventDefault(); void closeKeybind(); });
$('keybind-dialog').addEventListener('close', () => { if (keybindControl) void closeKeybind(); });
$('keybind-disable').addEventListener('click', () => { keybindValue = ''; $('keybind-input').value = ''; $('keybind-input').placeholder = 'No shortcut'; });
$('keybind-reset').addEventListener('click', () => { keybindValue = null; $('keybind-input').value = keybindControl?.control.defaultHotkey || ''; $('keybind-input').placeholder = 'Trainer default: no shortcut'; });
$('game-search').addEventListener('input', applyLibrarySearch);
$('running-filter').addEventListener('change', applyLibrarySearch);
$('control-search').addEventListener('input', applyControlSearch);
$('control-search').addEventListener('click', () => { if (gameMenuMode) void focusControlSearch(); });
$('control-search-edit').addEventListener('click', () => { void focusControlSearch(); });
$('control-search-clear').addEventListener('click', () => { $('control-search').value = ''; applyControlSearch(); });
for (const [id, apply] of [['game-search', applyLibrarySearch], ['control-search', applyControlSearch]]) {
  $(id).addEventListener('keydown', event => {
    if (event.key === 'Escape' && $(id).value) { event.preventDefault(); event.stopPropagation(); $(id).value = ''; apply(); }
  });
}
for (const name of ['overlay-keybind', 'overlay-shortcut']) $(name).addEventListener('click', () => { void openKeybind({ name: 'Show / hide overlay', ...overlayShortcut }, true); });
document.addEventListener('keydown', event => {
  if (event.ctrlKey && !event.altKey && !event.shiftKey && ['k', 'f'].includes(event.key.toLowerCase()) && !document.querySelector('dialog[open]')) {
    event.preventDefault();
    if (selected) void focusControlSearch();
    else { $('game-search').focus(); $('game-search').select(); }
  }
});
function togglePanel(useMenu, visible, internal = false) {
  return action(async () => {
    const state = await api.overlay(selected, visible, useMenu, internal);
    overlayVisible = state.visible; visibleGameMenu = useMenu; visibleInternalMenu = internal; updateConnection();
    if (state.visible) showToast(internal ? 'Return to the game. Hold Ctrl+Shift and press ↑ or ↓ to select a control, then Enter to activate.'
      : useMenu ? 'Return to the game to use its menu.'
      : overlayPreferences.lockToGame ? 'Overlay opened. Drag its title bar to move it within the game.'
        : 'Overlay opened. Drag its title bar to position it above your game.', false, 'success');
  });
}
$('toggle-overlay').addEventListener('click', () => togglePanel(false, !overlayVisible || visibleGameMenu));
$('open-game-menu').addEventListener('click', () => togglePanel(true, !overlayVisible || !visibleGameMenu || visibleInternalMenu));
$('open-internal-menu').addEventListener('click', () => togglePanel(true, !overlayVisible || !visibleInternalMenu, true));
$('switch-to-game-menu').addEventListener('click', () => togglePanel(true, true, preferInternalMenu));
$('edit-game-menu').addEventListener('click', () => togglePanel(false, true));
$('show-launcher').addEventListener('click', () => { void api.showMain().catch(error => showToast(error.message, true)); });
function pickProcess(matches) {
  return new Promise(resolve => {
    let chosen = null;
    $('process-options').replaceChildren(...matches.map(process => {
      const button = el('button', 'process-option', `${process.name} · PID ${process.processId}`); button.type = 'button';
      button.append(el('small', '', `${process.architecture} · ${process.executablePath}`));
      button.addEventListener('click', () => { chosen = process; $('process-dialog').close(); }); return button;
    }));
    $('process-dialog').addEventListener('close', () => resolve(chosen), { once: true }); $('process-dialog').showModal();
  });
}
$('edit-maker').addEventListener('click', () => action(() => api.maker(selected)));
$('open-maker-library')?.addEventListener('click', () => action(() => api.maker(selected || library[0]?.id || '')));
$('sidebar-library-nav')?.addEventListener('click', () => {
  if (!selected) return;
  void action(async () => { if (runtime.memory?.attached) await api.detach(); showLibrary(); await refreshLibrary(); });
});
$('sidebar-quick-jump')?.addEventListener('click', () => {
  if (selected) void focusControlSearch();
  else { $('game-search')?.focus(); $('game-search')?.select(); }
});
for (const btn of document.querySelectorAll('[data-maker-tool]')) {
  btn.addEventListener('click', () => {
    const targetId = selected || library[0]?.id || '';
    void action(() => api.maker(targetId, btn.dataset.makerTool));
  });
}
$('back').addEventListener('click', () => action(async () => { if (runtime.memory?.attached) await api.detach(); showLibrary(); await refreshLibrary(); }));
$('launch').addEventListener('click', () => isHustle()
  ? action(() => hustle.connect())
  : action(() => api.launch(selected), detail?.published === false ? 'Game launch requested.' : 'Game launch requested. Attach when it appears as running.'));
$('locate-game').addEventListener('click', () => action(async () => {
  const id = selected;
  if (await api.locateGame(id) && selected === id) {
    await openTrainer(id);
    showToast('Verified game location saved.', false, 'success');
  }
}));
$('attach').addEventListener('click', () => action(attachTrainer));
$('detach').addEventListener('click', () => action(() => api.detach(), 'Detached. Trainer execution stopped; previous one-shot changes may remain.'));
$('stop-script').addEventListener('click', () => action(() => api.stopScript(), 'Script stopped.'));
$('reconnect').addEventListener('click', () => action(async () => {
  try {
    await api.reconnect();
    connectionEpoch++; connectionError = ''; runtime = {}; updateRecovery();
    await refreshLibrary();
    if (selected) await openTrainer(selected);
    showToast('Trainer connection restored. Attach again to enable controls.', false, 'success');
  } catch (error) { connectionLost(error.message); throw error; }
}));
$('clear-script-log').addEventListener('click', () => {
  for (const entry of scriptHistory.logs) if (entry.hostEpoch === scriptHostEpoch) scriptHistory.logFloor = Math.max(scriptHistory.logFloor, entry.sequence);
  scriptHistory.logs = []; scriptHistory.logSequences.clear(); scriptHistory.logsChanged = true; scriptHistory.trimmed = false; scriptHistory.cleared = true; renderScriptResults();
});
$('copy-script-log').addEventListener('click', async () => {
  try { await navigator.clipboard.writeText(scriptLogText()); showToast('Script log copied.'); }
  catch { showToast('Copy was unavailable. You can select and copy the log text directly.', true); }
});
for (const name of ['minimize', 'maximize', 'close']) $(name).addEventListener('click', () => api[name]());
$('overlay-style').addEventListener('change', event => { void saveOverlayPreferences({ appearance: event.currentTarget.value }); });
$('internal-menu-size').addEventListener('change', event => { void saveOverlayPreferences({ menuSize: event.currentTarget.value }); });
$('overlay-lock-to-game').addEventListener('change', event => { void saveOverlayPreferences({ lockToGame: event.currentTarget.checked }); });
$('overlay-lock').addEventListener('click', () => { void saveOverlayPreferences({ lockToGame: !overlayPreferences.lockToGame }); });
api.onEvent(event => {
  if (event.name === 'script.drawingStatus') {
    drawingSettings.receive(event.data);
  } else if (event.name === 'launcher.connection') {
    if (!event.data?.connected) connectionLost(event.data?.message);
  } else if (event.name === 'launcher.overlay') {
    overlayVisible = event.data.visible; visibleGameMenu = event.data.gameMenu === true; visibleInternalMenu = event.data.internalMenu === true;
    if (overlayVisible) preferInternalMenu = event.data.preferInternal === true;
    if (!visibleInternalMenu) internalMenuStatus = null;
    updateConnection();
  }
  else if (event.name === 'launcher.internalMenuStatus') { internalMenuStatus = event.data; updateConnection(); }
  else if (event.name === 'launcher.gameMenuMode') setGameMenuMode(event.data === true || event.data === 'internal', event.data === 'internal');
  else if (event.name === 'launcher.gameMenuKey') {
    menuKeyRequest = event.menuRequest;
    try { gameMenuKey(event.data); } finally { menuKeyRequest = undefined; }
  }
  else if (event.name === 'launcher.gameMenuUnavailableKeys' && gameMenuMode) {
    const status = $('game-menu-key-status');
    status.hidden = !event.data.length;
    status.textContent = event.data.length ? `Shortcut in use: ${event.data.join(', ')}. ${internalMenuMode ? 'Change the conflicting shortcut in Launcher.' : 'Click the option or change the conflicting shortcut.'}` : '';
  }
  else if (event.name === 'launcher.cancelKeybind' && overlayMode && keybindControl) { void closeKeybind(); }
  else if (event.name === 'launcher.overlayMotion') { void animateOverlay(event.data); }
  else if (event.name === 'launcher.overlayShortcut') updateOverlayShortcut(event.data);
  else if (event.name === 'launcher.overlayPreferences') updateOverlayPreferences(event.data);
  else if (event.name === 'launcher.overlayLockState') {
    const state = event.data;
    if (state && typeof state.locked === 'boolean' && typeof state.available === 'boolean' && typeof state.reason === 'string') {
      overlayLockState = { locked: state.locked, available: state.available, reason: textValue(state.reason, 300) }; renderOverlayPreferences();
    }
  }
  else if (connectionError) return;
  else if (event.name === 'launcher.feedback') showToast(event.data.message, event.data.kind === 'error', event.data.kind || 'info', event.data.key);
  else if (event.name === 'launcher.notice') showToast(event.data.message || String(event.data));
  else if (event.name === 'launcher.keybindings' && event.data.trainerId === selected) updateKeybindingLabels(event.data.controls);
  else if (event.name === 'launcher.controlState') {
    const entry = event.data;
    if (!attached() || !scriptEntryMatches(entry) || !acceptScriptVersion(entry.revision, entry.generation)) return;
    runtime.controls ||= [];
    runtime.controls = runtime.controls.filter(state => state.controlId !== entry.state.controlId);
    runtime.controls.push(entry.state);
    updateControls();
  }
  else if (['launcher.scriptRun', 'launcher.scriptLog', 'launcher.scriptObservation'].includes(event.name)) {
    const entry = event.data;
    const previousGeneration = scriptGeneration;
    if (!attached() || !scriptEntryMatches(entry) || !acceptScriptVersion(entry.revision, entry.generation)) return;
    const changed = event.name === 'launcher.scriptRun' ? mergeScriptRun(entry) : event.name === 'launcher.scriptLog' ? mergeScriptLog(entry) : mergeScriptObservation(entry);
    if (changed) $('script-results').open = true;
    if (previousGeneration !== scriptGeneration || event.name === 'launcher.scriptRun' && changed) updateConnection();
    else if (changed) renderScriptResults();
  }
  else if (event.name === 'control.state') {
    if (!attached()) return;
    const previous = (runtime.controls || []).find(state => state.controlId === event.data.controlId);
    if (event.data.revision > 0 && previous?.revision > event.data.revision) return;
    runtime.controls ||= []; runtime.controls = runtime.controls.filter(x => x.controlId !== event.data.controlId); runtime.controls.push(event.data); updateControls();
  } else if (event.name === 'script.state') {
    // New hosts send attributed, versioned events. Unversioned compatibility
    // events cannot be allowed to overwrite or report errors for a later run.
    if (scriptRevision >= 0) return;
    runtime.script = event.data; updateConnection();
    if (event.data?.error) showToast(event.data.error, true);
  }
  else if (event.name === 'launcher.drawingFrame') {
    renderLauncherDrawingFrame(event.data);
  }
  else if (event.name === 'launcher.detached') { invalidateScriptSession(event.data); clearLauncherDrawingPanel(true); runtime = {}; updateConnection(); }
  else if (['session.exited', 'worker.disconnected'].includes(event.name)) { invalidateScriptSession(); clearLauncherDrawingPanel(true); runtime = {}; updateConnection(); showToast('The game session ended. Trainer execution stopped; previous one-shot changes may remain.'); void refreshLibrary(); }
  else if (event.name === 'launcher.error') { showToast(event.data, true); void refreshStatus(); }
});
$('toggle-render-options')?.addEventListener('click', () => {
  const panel = $('launcher-drawing-panel');
  if (!panel) return;
  if (panel.hidden) {
    renderLauncherDrawingFrame(lastLauncherDrawingPayload || buildLauncherSampleFrame());
  } else {
    panel.hidden = true;
    $('toggle-render-options')?.setAttribute('aria-expanded', 'false');
  }
});
$('launcher-drawing-sample')?.addEventListener('click', () => renderLauncherDrawingFrame(buildLauncherSampleFrame(), false));
$('launcher-drawing-clear')?.addEventListener('click', () => clearLauncherDrawingPanel(false));
$('launcher-drawing-hide')?.addEventListener('click', () => clearLauncherDrawingPanel(true));
syncLauncherRenderOptions();
window.TrainerDrawingOptions?.subscribe(opts => {
  syncLauncherRenderOptions(opts);
  const panel = $('launcher-drawing-panel');
  if (panel && !panel.hidden) {
    if (lastLauncherDrawingPayload) renderLauncherDrawingFrame(lastLauncherDrawingPayload, false);
    else if ($('launcher-drawing-canvas')) window.TrainerDrawingEngine?.renderPreviewViewport($('launcher-drawing-canvas'), null, opts);
  }
});
$('launcher-opt-opacity')?.addEventListener('input', event => {
  const pct = Number(event.currentTarget.value);
  if ($('launcher-opt-opacity-val')) $('launcher-opt-opacity-val').textContent = `${pct}%`;
  window.TrainerDrawingOptions?.update({ opacity: pct / 100 });
});
$('launcher-opt-scale')?.addEventListener('input', event => {
  const pct = Number(event.currentTarget.value);
  if ($('launcher-opt-scale-val')) $('launcher-opt-scale-val').textContent = `${(pct / 100).toFixed(2)}×`;
  window.TrainerDrawingOptions?.update({ scale: pct / 100 });
});
$('launcher-opt-esp-style')?.addEventListener('change', event => {
  window.TrainerDrawingOptions?.update({ espStyle: event.currentTarget.value });
});
$('launcher-opt-fps-cap')?.addEventListener('change', event => {
  window.TrainerDrawingOptions?.update({ fpsCap: Number(event.currentTarget.value) });
});
$('launcher-opt-outlines')?.addEventListener('change', event => {
  window.TrainerDrawingOptions?.update({ outlines: event.currentTarget.checked });
});
$('launcher-opt-grid')?.addEventListener('change', event => {
  window.TrainerDrawingOptions?.update({ showGrid: event.currentTarget.checked });
});
$('launcher-opt-reset')?.addEventListener('click', () => {
  window.TrainerDrawingOptions?.reset();
  showToast('Overlay render options reset to defaults.');
});
window.addEventListener('unload', () => { overlayMotionRevision++; overlayMotion?.cancel(); notifications?.destroy(); if (keybindControl) void api.keybindEditing(false); });
setGameMenuMode(gameMenuMode, internalMenuMode);
void refreshOverlayPreferences();
void (async () => {
  try { if (overlayMode) await openTrainer(overlayTrainer); else await refreshLibrary(); await refreshStatus(); }
  catch (error) { showToast(error.message, true); }
})();
setInterval(() => { if (!busy) { void refreshLibrary(); void refreshStatus(); if (!connectionError) void hustle?.refresh(); } }, 2500);
