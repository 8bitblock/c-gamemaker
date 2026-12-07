'use strict';
// Memory and debugging views share the existing isolated workers. Every inspection
// retains its project/session (or paused generation), even when navigation changes.
(() => {
  const tools = window.makerTools ||= [];
  const valueKinds = ['Int8', 'UInt8', 'Int16', 'UInt16', 'Int32', 'UInt32', 'Int64', 'UInt64', 'Float32', 'Float64'];
  const comparisons = ['Exact', 'Unknown', 'Changed', 'Unchanged', 'Increased', 'Decreased', 'GreaterThan', 'LessThan'];
  function kit(ctx) {
    const h = ctx.el;
    const field = (label, control) => h('label', {}, h('span', {}, label), control);
    const input = (value = '', options = {}) => h('input', { value, ...options });
    const select = (values, value) => h('select', {}, ...values.map(item => h('option', { value: item, selected: item === value }, item)));
    const status = h('p', { class: 'tool-result', role: 'status' });
    const projectId = ctx.project()?.id;
    const current = () => ctx.project()?.id === projectId;
    const availability = new Map(), pending = new WeakSet();
    const refreshButtons = () => {
      for (const [node, enabled] of availability) node.disabled = pending.has(node) || !enabled();
    };
    const run = async (action, button) => {
      if (!current()) return;
      if (button) { pending.add(button); button.disabled = true; }
      try { await action(); } catch (error) { if (current()) status.textContent = error.message; }
      finally {
        if (button) { pending.delete(button); button.disabled = false; }
        refreshButtons();
      }
    };
    const button = (label, action, className = '', enabled) => {
      const node = h('button', { type: 'button', class: className, onclick: () => run(action, node) }, label);
      if (enabled) { availability.set(node, enabled); node.disabled = !enabled(); }
      return node;
    };
    const table = headings => {
      const body = h('tbody');
      const element = h('table', { class: 'tool-table' }, h('thead', {}, h('tr', {}, ...headings.map(text => h('th', {}, text)))), body);
      return { element, body };
    };
    return { h, field, input, select, status, projectId, current, run, button, table, refreshButtons };
  }

  const memory = {
    id: 'memory', title: 'Memory scanner', kicker: 'INSPECT & REFINE',
    description: 'Find values, refine a scan, and turn a verified address or pointer path into a control.',
    render(ctx) {
      const { h, field, input, select, status, projectId, current, run, button, table, refreshButtons } = kit(ctx);
      let sessionId = null, offset = 0, total = 0, selected = null, scanId = null, searchId = null, pollTimer;
      let viewVersion = 0, pointerVersion = 0, pointerTarget = '', pointerKind = '', pointerTimer;
      const root = h('div', { class: 'tool-panel memory-workspace' });
      const type = select(valueKinds, 'Int32'), comparison = select(comparisons, 'Exact'), value = input('100');
      const module = select(['All memory'], 'All memory'), start = input('', { placeholder: '0x… or blank' }), end = input('', { placeholder: 'Exclusive end' });
      const limit = input('2000000', { type: 'number', min: 1, max: 5000000 });
      const aligned = input('', { type: 'checkbox', checked: true }), writable = input('', { type: 'checkbox', checked: true });
      const selection = h('p', { class: 'muted' }, 'Select a result to inspect it or create a control.'), page = h('span', { class: 'muted' }, 'No scan yet');
      const rows = table(['Address', 'Value', 'Type', 'Select']);
      const writeValue = input('100'), pointerAddress = input('', { placeholder: 'Selected address or 0x…' });
      const depth = input('3', { type: 'number', min: 1, max: 4 }), maxOffset = input('2048', { type: 'number', min: 0, max: 4096 });
      const budget = select(['64', '128', '256', '512'], '128');
      const pointers = table(['Reusable path', 'Address', 'Depth', 'Create control']);
      const pointerStatus = h('p', { class: 'muted' }, 'Save matching paths, restart the game, find the new address, then rescan saved paths.');
      const invoke = (method, args = {}) => {
        if (!current() || !sessionId) throw new Error('Attach this project, then refresh the memory tool.');
        return ctx.call(`maker.memory.${method}`, { projectId, sessionId, ...args });
      };
      function clearPointers() {
        pointerVersion++; searchId = null; pointerTarget = ''; clearTimeout(pointerTimer);
        pointers.body.replaceChildren(); refreshButtons();
      }
      async function refreshSession() {
        const snapshot = await ctx.call('maker.status');
        if (!current()) return false;
        if (snapshot.projectId !== projectId || !snapshot.memory?.attached) throw new Error('Attach this project using the header before scanning.');
        if (sessionId !== snapshot.memory.sessionId) {
          sessionId = snapshot.memory.sessionId; offset = 0; total = 0; selected = null; scanId = null; viewVersion++;
          clearPointers(); pointerAddress.value = ''; rows.body.replaceChildren(); selection.textContent = 'Choose a result from this attachment.';
          refreshButtons();
        }
        return true;
      }
      async function refreshModules() {
        if (!await refreshSession()) return;
        const data = await invoke('modules');
        if (!current() || data.sessionId !== sessionId) return;
        const previous = module.value;
        module.replaceChildren(h('option', { value: '' }, 'All memory'), ...data.items.map(item => h('option', { value: item.path }, item.name)));
        if ([...module.options].some(option => option.value === previous)) module.value = previous;
        status.textContent = `${data.items.length} loaded modules · this process is ready to scan.`;
      }
      function choose(item) {
        selected = item; writeValue.value = item.value; pointerAddress.value = item.address;
        selection.textContent = `${item.address} · ${item.valueKind} · last read ${item.value}`;
        for (const row of rows.body.children) row.classList.toggle('selected', row.dataset.address === item.address);
      }
      async function refreshResults() {
        const version = ++viewVersion;
        const data = await invoke('results', { offset });
        if (!current() || version !== viewVersion || data.sessionId !== sessionId) return;
        scanId = data.scanId; total = data.total;
        rows.body.replaceChildren(...data.items.map(item => {
          const row = h('tr', { class: selected?.address === item.address ? 'selected' : '' }, h('td', { class: 'mono' }, item.address),
            h('td', { class: 'mono' }, item.value), h('td', {}, item.valueKind), h('td', {}, button('Select', async () => choose(item))));
          row.dataset.address = item.address; return row;
        }));
        page.textContent = `${data.total ? offset + 1 : 0}–${Math.min(offset + data.items.length, data.total)} of ${data.total.toLocaleString()}${data.running ? ' · scanning' : ''}`;
        refreshButtons();
        if (data.truncated) status.textContent = 'Result limit reached. A capped scan omits further addresses; narrow the range or raise the limit and start again.';
        if (data.running) scheduleRefresh();
      }
      function scheduleRefresh() {
        clearTimeout(pollTimer);
        pollTimer = setTimeout(() => { if (root.isConnected && current()) void run(refreshResults); }, 450);
      }
      async function scan(refine) {
        if (!await refreshSession()) return;
        const requestedSession = sessionId;
        selected = null; offset = 0; total = 0; scanId = null; viewVersion++; clearTimeout(pollTimer);
        rows.body.replaceChildren(); selection.textContent = 'Scanning…'; refreshButtons();
        const result = await invoke(refine ? 'refine' : 'scan', { valueKind: type.value, comparison: comparison.value, value: value.value,
          startAddress: start.value, endAddress: end.value, maximumResults: Number(limit.value), aligned: aligned.checked, writableOnly: writable.checked,
          modulePath: module.value === 'All memory' ? '' : module.value });
        if (!current() || sessionId !== requestedSession) return;
        scanId = result.scanId; status.textContent = refine ? 'Refining current results…' : 'Scanning readable pages…'; await refreshResults();
      }
      async function promote(address, kind, recipe, capturePattern, stillSelected) {
        const requestedSession = sessionId;
        const draft = await invoke('promote', { address, valueKind: kind, recipe, capturePattern });
        if (!root.isConnected || !current() || sessionId !== requestedSession || !stillSelected()) return;
        if (await ctx.openDraft(draft, null) === false) return;
        if (capturePattern) ctx.log('Created a control draft from a unique byte pattern. Test it again after restarting the game.');
        else ctx.log(recipe ? 'Created a control draft from a freshly resolved pointer path.' : 'Created a session-bound control draft. Use a persistent recipe before publishing.');
      }
      async function promoteSelected(capturePattern) {
        const item = selected;
        if (!item) throw new Error('Select a result first.');
        await promote(item.address, item.valueKind, undefined, capturePattern, () => item === selected);
      }
      async function refreshPointers(version = pointerVersion) {
        if (version !== pointerVersion || !searchId) return;
        const data = await invoke('pointerResults', { searchId });
        if (!root.isConnected || !current() || version !== pointerVersion || data.searchId !== searchId || data.sessionId !== sessionId) return;
        pointerStatus.textContent = `${data.state} · ${(data.bytesScanned / 1048576).toFixed(1)} MiB read · ${data.total} candidates` +
          (data.truncated ? ' · search limit reached' : '') + (data.unreadableBytes ? ` · ${data.unreadableBytes.toLocaleString()} unreadable bytes skipped` : '') + (data.error ? ` · ${data.error}` : '');
        const matchesTarget = () => version === pointerVersion && pointerAddress.value.trim() === pointerTarget;
        const usePath = async (recipe, capturePattern) => {
          if (!matchesTarget()) throw new Error('Target changed. Search or rescan before using this path.');
          await promote(data.targetAddress, pointerKind, recipe, capturePattern, matchesTarget);
        };
        pointers.body.replaceChildren(...data.candidates.map(candidate => h('tr', {}, h('td', { class: 'mono' }, candidate.description),
          h('td', { class: 'mono' }, candidate.address), h('td', {}, candidate.dereferences),
          h('td', {}, button('Use path', () => usePath(candidate.recipe, false)), button('Use pattern', () => usePath(candidate.recipe, true))))));
        clearTimeout(pointerTimer);
        if (data.running) pointerTimer = setTimeout(() => { if (root.isConnected && current()) void run(() => refreshPointers(version)); }, 450);
      }
      async function findPaths(rescan) {
        clearPointers();
        const version = pointerVersion, target = pointerAddress.value.trim();
        if (!target) throw new Error('Select a result or enter a target address first.');
        if (!await refreshSession() || version !== pointerVersion) return;
        pointerTarget = target; pointerKind = selected?.address === target ? selected.valueKind : type.value;
        pointerStatus.textContent = rescan ? 'Checking saved paths…' : 'Finding pointer paths…';
        const result = await invoke(rescan ? 'pointerRescan' : 'pointerSearch', { address: pointerTarget, maximumDepth: Number(depth.value),
          maximumOffset: Number(maxOffset.value), budgetMiB: Number(budget.value), startAddress: start.value, endAddress: end.value });
        if (!current() || version !== pointerVersion || result.sessionId !== sessionId) return;
        searchId = result.searchId; refreshButtons(); await refreshPointers(version);
      }
      const previous = button('← Previous', async () => { offset = Math.max(0, offset - 100); await refreshResults(); }, '', () => !!sessionId && offset > 0);
      const next = button('Next →', async () => { offset += 100; await refreshResults(); }, '', () => !!sessionId && offset + 100 < total);
      root.append(h('section', { class: 'tool-card' }, h('h2', {}, 'Find a changing value'),
        h('div', { class: 'tool-grid' }, field('Loaded module', module), field('Start address', start), field('End address', end), field('Result limit', limit)),
        h('div', { class: 'tool-grid' }, field('Value type', type), field('Comparison', comparison), field('Value', value)),
        h('div', { class: 'tool-toolbar' }, field('Aligned values', aligned), field('Writable pages only', writable), button('Refresh modules', refreshModules)),
        h('div', { class: 'tool-toolbar' }, button('First scan', () => scan(false), 'primary'), button('Refine scan', () => scan(true)),
          button('Cancel scan', async () => { await invoke('cancel'); await refreshResults(); status.textContent = 'Scan cancelled.'; })), status),
      h('section', { class: 'tool-card' }, h('div', { class: 'tool-toolbar' }, h('h2', {}, 'Scan results'), page), rows.element,
        h('div', { class: 'tool-toolbar' }, previous, next, button('Refresh values', refreshResults)), selection,
        h('div', { class: 'tool-toolbar' }, field('New value', writeValue), button('Write selected', async () => {
          if (!selected) throw new Error('Select a result first.');
          const target = selected, requestedSession = sessionId;
          await invoke('write', { address: target.address, valueKind: target.valueKind, value: writeValue.value });
          if (!current() || sessionId !== requestedSession) return;
          const read = await invoke('read', { address: target.address, valueKind: target.valueKind });
          if (!current() || sessionId !== requestedSession) return;
          if (selected === target) choose(read);
          status.textContent = `Read back ${read.value} at ${read.address}.`; await refreshResults();
        }), button('Create control', () => promoteSelected(false), 'primary'), button('Create pattern control', () => promoteSelected(true)))),
      h('section', { class: 'tool-card' }, h('h2', {}, 'Find reusable pointer paths'),
        h('p', { class: 'muted' }, 'Search reads memory for up to 20 seconds. Choose “Use pattern” to find a relocated pointer root by its surrounding bytes. Test the control after restarting the game.'),
        h('div', { class: 'tool-grid' }, field('Target address', pointerAddress), field('Maximum depth', depth), field('Maximum offset', maxOffset), field('Read budget (MiB)', budget)),
        h('div', { class: 'tool-toolbar' }, button('Find paths', () => findPaths(false), 'primary'), button('Rescan saved paths', () => findPaths(true)),
          button('Cancel search', async () => { const version = pointerVersion; await invoke('pointerCancel', { searchId }); await refreshPointers(version); }, '', () => !!searchId),
          button('Save candidates', async () => {
            if (pointerAddress.value.trim() !== pointerTarget) throw new Error('Target changed. Search or rescan before saving these candidates.');
            const result = await invoke('savePointers', { searchId, address: pointerTarget }); status.textContent = result.message; await ctx.refreshLibrary();
          }, '', () => !!searchId)),
        pointerStatus, pointers.element));
      memory.onEvent = event => {
        if (!root.isConnected || !current()) return;
        if (event.name === 'scan.progress' && (!scanId || event.data.scanId === scanId)) {
          status.textContent = `${event.data.state} · ${Number(event.data.resultCount).toLocaleString()} results` + (event.data.truncated ? ' · result limit reached' : '') + (event.data.error ? ` · ${event.data.error}` : '');
          scheduleRefresh();
        }
        if ((event.name === 'session.exited' && event.data?.sessionId === sessionId) || (event.name === 'worker.disconnected' && event.data === 'memory') || event.name === 'maker.disconnected') {
          sessionId = null; selected = null; total = 0; viewVersion++; clearTimeout(pollTimer); clearPointers(); rows.body.replaceChildren();
          status.textContent = 'The attachment ended. Attach again and start a fresh scan.';
        }
      };
      void run(refreshModules);
      return root;
    }
  };
  tools.push(memory);

  const debuggerTool = {
    id: 'debugger', title: 'C# debugger', kicker: 'PAUSE & UNDERSTAND',
    description: 'Debug original source, inspect paused frames, and keep breakpoints and watches with your project.',
    render(ctx) {
      const { h, field, input, select, status, projectId, current, run, button, table, refreshButtons } = kit(ctx);
      const root = h('div', { class: 'tool-panel debugger-workspace' });
      let debugState = { status: 'Detached' }, threadId = 0, frameId = 0, sourcePath = '', currentModule = '', methodsOffset = 0;
      let preferences = { breakOnThrown: false, watches: [], breakpoints: [] }, generation = null, inspectionVersion = 0, activeProject = null, capabilities = {};
      const stateLabel = h('strong', { class: 'debug-state' }, 'Detached'), processes = select([], '');
      const thrown = input('', { type: 'checkbox' }), watch = input('', { placeholder: 'player.Health or items[0]' });
      const watches = h('textarea', { rows: 4, placeholder: 'One saved watch per line', class: 'mono' });
      const sourceLabel = h('p', { class: 'muted' }, 'Open matching original source to set breakpoints.');
      const source = h('textarea', { readOnly: true, rows: 22, class: 'code-editor mono', spellcheck: false, 'ariaLabel': 'Original source' });
      const line = input('1', { type: 'number', min: 1 }), filter = input('', { placeholder: 'Filter methods by name' });
      const threads = table(['Thread', 'State', 'Inspect']), stack = table(['Method', 'Source / IL', 'Inspect']);
      const values = table(['Name', 'Type', 'Value', 'Children']), modules = table(['Module', 'Symbols', 'Runtime', 'Methods']);
      const methods = table(['Method', 'Token', 'Breakpoint']), breakpoints = table(['Source / module', 'Line / token', 'Status', 'Remove']);
      const invoke = (method, args = {}) => {
        if (!current()) throw new Error('The selected project changed.');
        return ctx.call(`maker.debug.${method}`, { projectId, generation, ...args });
      };
      const buttons = {};
      function updateButtons() {
        const own = activeProject === projectId;
        refreshButtons();
        stateLabel.textContent = own ? `${debugState.status}${debugState.reason ? ' · ' + debugState.reason : ''}` : 'Detached';
      }
      function clearInspection() {
        inspectionVersion++; threadId = 0; frameId = 0; threads.body.replaceChildren(); stack.body.replaceChildren(); values.body.replaceChildren();
      }
      async function refreshProcesses() {
        const list = await ctx.call('maker.processes');
        if (!current()) return;
        const path = ctx.project().executablePath.toLowerCase();
        const matches = list.filter(item => item.executablePath.toLowerCase() === path);
        processes.replaceChildren(h('option', { value: '' }, matches.length ? 'Choose running process' : 'No matching process'),
          ...matches.map(item => h('option', { value: String(item.processId) }, `${item.name} · PID ${item.processId} · ${item.architecture}`)));
        if (matches.length === 1) processes.value = String(matches[0].processId);
      }
      async function refreshBreakpoints() {
        const rows = await invoke('breakpoints'); if (!current()) return;
        breakpoints.body.replaceChildren(...rows.map(item => h('tr', {}, h('td', { class: 'mono' }, item.path),
          h('td', { class: 'mono' }, item.methodToken ? `0x${item.methodToken.toString(16)}` : item.line),
          h('td', {}, item.bound ? 'Bound' : item.message || 'Saved; waiting for symbols'),
          h('td', {}, button('Remove', async () => { await invoke('removeBreakpoint', { breakpointId: item.id }); await refreshBreakpoints(); })))));
      }
      async function openSource(path, sourceChecksum = null, selectedLine = 1) {
        const version = inspectionVersion;
        const result = await invoke('source', { path, sourceChecksum }); if (!current() || version !== inspectionVersion) return;
        if (!result.verified) selectedLine = 1;
        sourcePath = result.path; source.value = result.text; line.value = String(selectedLine);
        sourceLabel.textContent = `${result.path} · ${result.verified ? 'checksum verified by debugger symbols' : sourceChecksum ? 'changed on disk · reference source' : 'reference source; breakpoint binding verifies symbols'}`;
        const lines = result.text.split('\n'), position = lines.slice(0, Math.max(0, selectedLine - 1)).reduce((total, text) => total + text.length + 1, 0);
        source.setSelectionRange(position, position + (lines[selectedLine - 1]?.length || 0));
        source.scrollTop = Math.max(0, (selectedLine - 5) * 20);
      }
      function valueRows(items, label = '', parent = '') {
        return items.map(item => {
          const name = parent && !item.name.startsWith('[') ? parent + '.' + item.name : parent + item.name;
          const actions = h('td', {}), row = h('tr', {}, h('td', { class: 'mono' }, label + name), h('td', {}, item.type),
            h('td', { class: 'mono' }, item.value), actions);
          if (!item.reference || !item.childCount) return row;
          let loaded = 0, pager;
          const expand = button(`Expand (${item.childCount})`, async () => {
            const version = inspectionVersion;
            const children = await invoke('children', { reference: item.reference, start: loaded });
            if (!current() || version !== inspectionVersion || !row.isConnected) return;
            if (!pager) {
              pager = h('tr', {}, h('td', { colSpan: 4 }, expand));
              row.after(pager);
            }
            pager.before(...valueRows(children, label, name));
            loaded += children.length;
            actions.textContent = `${loaded} of ${item.childCount}`;
            if (!children.length || loaded >= item.childCount) pager.remove();
            else expand.textContent = `Load more · ${label}${name} (${loaded}/${item.childCount})`;
          });
          actions.append(expand);
          return row;
        });
      }
      async function inspectFrame(frame) {
        const version = ++inspectionVersion; frameId = frame.id; values.body.replaceChildren();
        sourcePath = ''; source.value = ''; sourceLabel.textContent = 'Loading paused frame…';
        const locals = await invoke('locals', { frameId }); if (!current() || version !== inspectionVersion) return;
        values.body.append(...valueRows(locals));
        for (const expression of preferences.watches) {
          try { const result = await invoke('evaluate', { frameId, expression }); if (!current() || version !== inspectionVersion) return; values.body.append(...valueRows([result], 'Watch: ')); }
          catch (error) { if (!current() || version !== inspectionVersion) return; values.body.append(...valueRows([{ name: expression, type: '', value: error.message }], 'Watch: ')); }
        }
        if (frame.sourceVerified && frame.sourcePath) await openSource(frame.sourcePath, frame.sourceChecksum, frame.line || 1);
        else {
          sourcePath = ''; source.value = `// Original source is unavailable or its checksum does not match.\n// Method: ${frame.method}\n// Module: ${frame.module}\n// Metadata token: 0x${frame.methodToken.toString(16)}\n// IL offset: 0x${frame.ilOffset.toString(16)}\n\n// Configure the matching source root in Project settings and reattach.`;
          sourceLabel.textContent = 'Method metadata · no verified original source';
        }
      }
      async function inspectThread(thread) {
        const version = ++inspectionVersion; threadId = thread.id; frameId = 0; stack.body.replaceChildren(); values.body.replaceChildren();
        const frames = await invoke('stack', { threadId }); if (!current() || version !== inspectionVersion) return;
        stack.body.replaceChildren(...frames.map(frame => h('tr', {}, h('td', { class: 'mono' }, frame.method),
          h('td', {}, frame.sourceVerified ? `${frame.sourcePath}:${frame.line}` : `IL 0x${frame.ilOffset.toString(16)}`), h('td', {}, button('Inspect', () => inspectFrame(frame))))));
        if (frames.length) await inspectFrame(frames.find(frame => frame.sourceVerified) || frames[0]);
      }
      async function refreshThreads() {
        if (activeProject !== projectId || debugState.status !== 'Stopped') return;
        const version = inspectionVersion;
        const result = await invoke('threads'); if (!current() || version !== inspectionVersion) return;
        threads.body.replaceChildren(...result.map(thread => h('tr', {}, h('td', {}, `${thread.name} (${thread.id})`),
          h('td', {}, thread.state), h('td', {}, button('Stack', () => inspectThread(thread))))));
        const thread = result.find(item => item.id === debugState.threadId) || result[0]; if (thread) await inspectThread(thread);
      }
      async function applyState(next, project = activeProject) {
        activeProject = project;
        const changed = debugState.generation !== next.generation || debugState.status !== next.status || debugState.processId !== next.processId;
        debugState = next; generation = next.generation; updateButtons();
        if (changed) { clearInspection(); if (next.status === 'Stopped' && activeProject === projectId) await refreshThreads(); }
      }
      async function refreshModules() {
        const result = await invoke('modules'); if (!current()) return;
        modules.body.replaceChildren(...result.map(module => h('tr', {}, h('td', { title: module.path }, module.name), h('td', {}, module.symbolStatus),
          h('td', {}, module.runtime), h('td', {}, button('Browse', async () => { currentModule = module.path; methodsOffset = 0; await refreshMethods(); })))));
      }
      async function refreshMethods() {
        if (!currentModule) throw new Error('Choose a loaded module first.');
        const path = currentModule, result = await invoke('methods', { path, filter: filter.value, start: methodsOffset });
        if (!current() || path !== currentModule) return;
        methods.body.replaceChildren(...result.map(method => h('tr', {}, h('td', { class: 'mono' }, method.name),
          h('td', { class: 'mono' }, `0x${method.token.toString(16)}`), h('td', {}, method.hasBody ? button('Break on method', async () => {
            await invoke('methodBreakpoint', { path: method.modulePath, methodToken: method.token }); await refreshBreakpoints();
          }) : 'No body'))));
        status.textContent = `${path} · methods ${methodsOffset + 1}–${methodsOffset + result.length}`;
      }
      async function attach(launch) {
        clearInspection();
        const response = await invoke(launch ? 'launch' : 'attach', { processId: processes.value ? Number(processes.value) : null });
        if (!current()) return;
        capabilities = response.capabilities || {};
        await applyState(response.state, response.projectId); await refreshModules(); await refreshBreakpoints();
        status.textContent = `${launch ? 'Launched under' : 'Attached to'} the ${response.state.backend || 'C#'} debugger. Saved breakpoints restored.`;
      }
      async function step(kind) { const selectedThread = threadId; clearInspection(); await invoke('step', { kind, threadId: selectedThread }); }
      async function savePreferences() {
        preferences = await invoke('savePreferences', { preferences: { ...preferences, breakOnThrown: thrown.checked,
          watches: watches.value.split(/\r?\n/).map(text => text.trim()).filter(Boolean) } });
        status.textContent = 'Exception policy and watches saved for this project.';
      }
      const paused = () => activeProject === projectId && debugState.status === 'Stopped';
      const canStep = () => paused() && capabilities.stepping !== false;
      buttons.pause = button('Pause · F6', () => invoke('pause'), '', () => activeProject === projectId && debugState.status === 'Running');
      buttons.continue = button('Continue · F5', async () => { clearInspection(); await invoke('continue'); }, 'primary', paused);
      buttons.into = button('Step in · F11', () => step('into'), '', canStep); buttons.over = button('Step over · F10', () => step('over'), '', canStep); buttons.out = button('Step out', () => step('out'), '', canStep);
      buttons.detach = button('Detach debugger', async () => { await invoke('detach'); clearInspection(); await applyState({ status: 'Detached' }, null); await refreshBreakpoints(); }, '',
        () => activeProject === projectId && ['Running', 'Stopped', 'Error'].includes(debugState.status));
      root.append(h('section', { class: 'tool-card' }, h('div', { class: 'tool-toolbar' }, h('h2', {}, 'Debug session'), stateLabel),
        h('div', { class: 'tool-toolbar' }, processes, button('Refresh processes', refreshProcesses), button('Attach debugger', () => attach(false)), button('Launch debug', () => attach(true))),
        h('div', { class: 'tool-toolbar' }, buttons.pause, buttons.continue, buttons.into, buttons.over, buttons.out, buttons.detach),
        h('p', { class: 'muted' }, 'Source root, runtime backend, and Mono endpoint are configured in Project settings. Stepping and locals depend on runtime support and matching symbols.'), status),
      h('section', { class: 'tool-card' }, h('div', { class: 'tool-toolbar' }, h('h2', {}, 'Original source'),
        button('Open source', async () => { const path = await ctx.api.chooseFile({ title: 'Open original source', extensions: ['cs', 'vb', 'fs', 'cpp', 'h', 'txt'] }); if (path) await openSource(path); }),
        field('Line', line), button('Save breakpoint · F9', async () => {
          if (!sourcePath) throw new Error('Open original source before adding a line breakpoint.');
          await invoke('setBreakpoint', { path: sourcePath, line: Number(line.value) }); await refreshBreakpoints();
        })), sourceLabel, source),
      h('div', { class: 'tool-grid' }, h('section', { class: 'tool-card' }, h('h2', {}, 'Threads'), threads.element),
        h('section', { class: 'tool-card' }, h('h2', {}, 'Call stack'), stack.element)),
      h('section', { class: 'tool-card' }, h('h2', {}, 'Locals & watches'),
        h('div', { class: 'tool-toolbar' }, watch, button('Evaluate', async () => {
          if (!frameId) throw new Error('Pause the debugger and choose a stack frame first.');
          const version = inspectionVersion, result = await invoke('evaluate', { frameId, expression: watch.value });
          if (current() && version === inspectionVersion) values.body.append(...valueRows([result], 'Watch: '));
        })), values.element,
        h('details', {}, h('summary', {}, 'Saved watches & exception policy'), field('One expression per line', watches), field('Break on thrown exceptions', thrown), button('Save debugger preferences', savePreferences))),
      h('section', { class: 'tool-card' }, h('div', { class: 'tool-toolbar' }, h('h2', {}, 'Breakpoints'), button('Refresh breakpoints', refreshBreakpoints)), breakpoints.element),
      h('section', { class: 'tool-card' }, h('div', { class: 'tool-toolbar' }, h('h2', {}, 'Modules'), button('Refresh modules', refreshModules)), modules.element,
        h('details', { open: true }, h('summary', {}, 'Method browser'), h('div', { class: 'tool-toolbar' }, filter,
          button('Search methods', async () => { methodsOffset = 0; await refreshMethods(); }),
          button('← Previous', async () => { methodsOffset = Math.max(0, methodsOffset - 200); await refreshMethods(); }),
          button('Next →', async () => { methodsOffset += 200; await refreshMethods(); })), methods.element)));
      root.tabIndex = -1;
      root.addEventListener('keydown', event => {
        if (!current() || event.ctrlKey || event.altKey || event.metaKey || event.repeat) return;
        const target = event.key === 'F5' ? buttons.continue : event.key === 'F6' ? buttons.pause : event.key === 'F10' ? buttons.over : event.key === 'F11' ? (event.shiftKey ? buttons.out : buttons.into) : null;
        if (target && !target.disabled) { event.preventDefault(); target.click(); }
        if (event.key === 'F9' && sourcePath) {
          event.preventDefault(); void run(async () => {
            const selectedLine = document.activeElement === source ? source.value.slice(0, source.selectionStart).split('\n').length : Number(line.value);
            await invoke('setBreakpoint', { path: sourcePath, line: selectedLine }); await refreshBreakpoints();
          });
        }
      });
      debuggerTool.onEvent = event => {
        if (!root.isConnected || !current()) return;
        if (event.name === 'debug.state') void run(async () => {
          const snapshot = await invoke('status'); if (current()) { capabilities = snapshot.capabilities || {}; await applyState(snapshot.state, snapshot.projectId); }
        });
        if (event.name === 'debug.breakpoint') void run(refreshBreakpoints);
        if ((event.name === 'worker.disconnected' && event.data === 'debug') || event.name === 'maker.disconnected') { clearInspection(); void applyState({ status: 'Detached' }, null); status.textContent = 'The debugger worker disconnected.'; }
      };
      updateButtons();
      void run(async () => {
        preferences = await invoke('preferences'); if (!current()) return;
        thrown.checked = preferences.breakOnThrown; watches.value = preferences.watches.join('\n');
        await refreshProcesses(); await refreshBreakpoints();
        const snapshot = await invoke('status'); if (!current()) return;
        capabilities = snapshot.capabilities || {};
        await applyState(snapshot.state, snapshot.projectId);
        if (snapshot.projectId === projectId && ['Running', 'Stopped'].includes(snapshot.state.status)) await refreshModules();
      });
      return root;
    }
  };
  tools.push(debuggerTool);
})();
