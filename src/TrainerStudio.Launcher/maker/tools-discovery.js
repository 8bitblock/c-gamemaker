'use strict';
(() => {
  const workspaces = new Map();
  const kinds = ['Int8', 'UInt8', 'Int16', 'UInt16', 'Int32', 'UInt32', 'Int64', 'UInt64', 'Float32', 'Float64'];
  const workspace = id => {
    if (!workspaces.has(id)) workspaces.set(id, { selected: new Set(), snapshotId: null });
    return workspaces.get(id);
  };
  function create(ctx, title, description, cancelMethod = 'maker.discovery.cancel') {
    const { el } = ctx, projectId = ctx.project().id, state = workspace(projectId);
    const root = el('div', { class: 'tool-panel' });
    const status = el('p', { class: 'tool-result', role: 'status' }, description);
    const header = el('div', { class: 'tool-toolbar' }, el('h2', {}, title));
    const body = el('div', { class: 'inspection-content' });
    root.append(header, status, body);
    async function invoke(method, parameters = {}) {
      const result = await ctx.call(method, { projectId, snapshotId: state.snapshotId, ...parameters });
      if (ctx.project()?.id !== projectId || !root.isConnected) throw new Error('Selection changed; this result has been kept with its original project.');
      if (result?.snapshotId) state.snapshotId = result.snapshotId;
      return result;
    }
    async function run(action, message = 'Working…') {
      if (root.dataset.working === 'true') return;
      root.dataset.working = 'true'; status.textContent = message;
      const buttons = [...root.querySelectorAll('button, input, select, textarea')].filter(button => !button.dataset.cancel);
      const disabled = buttons.map(button => button.disabled); buttons.forEach(button => { button.disabled = true; });
      try { await action(); }
      catch (error) { if (root.isConnected) status.textContent = error.message || String(error); }
      finally { root.dataset.working = 'false'; buttons.forEach((button, index) => { button.disabled = disabled[index]; }); }
    }
    function button(label, action, primary = false) {
      return el('button', { class: primary ? 'primary' : '', type: 'button', onclick: () => void run(action) }, label);
    }
    function input(label, value = '', props = {}) {
      const control = el('input', { value, ...props });
      return { node: el('label', {}, label, control), control };
    }
    function select(label, values, initial) {
      const control = el('select', {}, ...values.map(item => typeof item === 'string' ? el('option', { value: item }, item) : el('option', { value: item.value }, item.label)));
      if (initial != null) control.value = initial;
      return { node: el('label', {}, label, control), control };
    }
    function table(headings, rows) {
      return el('div', { class: 'tool-table-wrap' }, el('table', { class: 'tool-table' },
        el('thead', {}, el('tr', {}, ...headings.map(label => el('th', {}, label)))),
        el('tbody', {}, ...rows.map(cells => el('tr', {}, ...cells.map(cell => el('td', {}, cell)))))));
    }
    function warning(summary) {
      status.textContent = [summary.truncated ? 'Partial catalog: discovery limits reached.' : '', ...(summary.warnings || [])].filter(Boolean).join(' ') || 'Ready.';
    }
    const cancel = el('button', { type: 'button', onclick: () => { void ctx.call(cancelMethod, { projectId }).catch(() => {}); } }, 'Cancel operation');
    cancel.dataset.cancel = 'true'; header.append(cancel);
    return { ctx, el, root, header, body, status, state, projectId, invoke, run, button, input, select, table, warning };
  }

  function renderDiscovery(ctx) {
    const ui = create(ctx, 'Discover game API', 'Browse compiled types and reachable fields, then read values or create a reusable helper.');
    const { el, root, body, status, state, run, button, input, select, table } = ui;
    let catalogId = state.discovery?.snapshotId ?? null;
    const invoke = (method, parameters = {}) => ui.invoke(method, { snapshotId: catalogId, ...parameters });
    const summary = el('div', { class: 'tool-card' });
    const category = select('Browse', [{ value: 'values', label: 'Reachable values' }, { value: 'types', label: 'Types and members' },
      { value: 'methods', label: 'Methods across all types' }, { value: 'collections', label: 'Inventory / entities' }], 'values');
    const query = input('Search catalog', '', { type: 'search', placeholder: 'Player, health, inventory…' });
    const results = el('div'), details = el('div', { class: 'tool-card' });
    const pageLabel = el('span', { class: 'muted' });
    const className = input('Helper class', 'GameValues');
    const selectionLabel = el('span', { class: 'muted' });
    let offset = 0, total = 0;
    function selectedCount() { selectionLabel.textContent = `${state.selected.size} of 32 values selected`; }
    function showSummary() {
      const data = state.discovery;
      summary.replaceChildren(data ? el('p', {}, `${data.assemblies.length} assemblies · ${data.types.toLocaleString()} types · ${data.values.toLocaleString()} values · ${data.collections.toLocaleString()} collections`) :
        el('p', {}, 'Choose Discover to inspect this game’s compiled metadata.'));
      if (data?.assemblies?.length) summary.append(el('details', {}, el('summary', {}, 'Assembly locations'), ...data.assemblies.map(assembly => el('p', { class: 'mono' }, `${assembly.module} — ${assembly.path}`))));
      if (data?.warnings?.length) summary.append(el('details', {}, el('summary', {}, 'Catalog notes'), ...data.warnings.map(note => el('p', {}, note))));
    }
    async function discover(parameters = {}) {
      state.discovery = await invoke('maker.discovery.scan', { snapshotId: parameters.category === 'target' ? catalogId : null, ...parameters });
      catalogId = state.discovery.snapshotId; state.selected.clear(); offset = 0;
      showSummary(); selectedCount(); details.replaceChildren(); await search();
    }
    async function showType(type, memberKind = 'fields', memberName = '') {
      const value = await invoke('maker.discovery.type', { index: type.index });
      const category = select('Members', ['fields', 'methods', 'properties'], memberKind);
      const query = input('Filter members', memberName, { type: 'search' });
      const rows = el('div'), count = el('span', { class: 'muted' }); let memberOffset = 0, memberTotal = 0;
      async function loadMembers() {
        const kind = category.control.value;
        const page = await invoke('maker.discovery.members', { index: type.index, category: kind === 'methods' ? 'methodDetails' : kind, query: query.control.value, offset: memberOffset });
        memberOffset = page.offset; memberTotal = page.total;
        count.textContent = page.total ? `${page.offset + 1}–${Math.min(page.offset + 100, page.total)} of ${page.total}` : 'No members';
        rows.replaceChildren(category.control.value === 'fields' ?
          table(['Field', 'Type', 'Storage', 'Constant value', 'Availability'], page.items.map(field => [field.displayName || field.name, field.fieldType,
            field.isStatic ? 'Static' : 'Instance', field.constantValue ?? '—', field.limitation || (field.isReadOnly ? 'Read only' : 'Declared field')])) :
          kind === 'methods' ? table(['Method signature'], page.items.map(method => [methodDisclosure(method)])) :
            table(['Declared ' + kind], page.items.map(name => [name])));
        status.textContent = `Showing ${value.fullName}.`;
      }
      category.control.onchange = () => void run(async () => { memberOffset = 0; await loadMembers(); });
      details.replaceChildren(el('h3', {}, value.fullName), el('p', { class: 'muted' }, `${value.module} · base ${value.baseType || 'none'}`),
        button('Find reachable paths to this type', () => discover({ category: 'target', index: type.index }), true),
        el('p', { class: 'muted' }, `${value.fields} fields · ${value.methods} methods · ${value.properties} properties. Browse overloads by name, parameter or result type. The helper inspector shows which calls this game's helper exposes.`),
        el('div', { class: 'tool-toolbar' }, category.node, query.node, button('Filter', async () => { memberOffset = 0; await loadMembers(); })),
        rows, el('div', { class: 'tool-toolbar' }, button('Previous members', async () => { memberOffset = Math.max(0, memberOffset - 100); await loadMembers(); }), count,
          button('Next members', async () => { if (memberOffset + 100 < memberTotal) { memberOffset += 100; await loadMembers(); } })));
      await loadMembers();
    }
    function methodDisclosure(method) {
      const disclosure = el('details', { class: 'game-api-method' }, el('summary', {}, el('code', {}, method.signature)));
      disclosure.addEventListener('toggle', () => {
        if (disclosure.open && disclosure.children.length === 1) {
          disclosure.append(window.MakerMethodArguments.render(el, method.details));
          if (method.limitation) disclosure.append(el('p', { class: 'muted' }, method.limitation));
        }
      });
      return disclosure;
    }
    function showCollection(collection) {
      let page = null;
      const keys = select('Identify items by', [
        ...collection.keys.map((key, index) => ({ value: String(index), label: `Unique ${key.field.name}` })),
        { value: '', label: 'Slot index (position can change)' }
      ], collection.keys.length ? '0' : '');
      const items = el('div'), objectFields = el('div'), info = el('p', { class: 'muted' }, 'Browse the attached game to select a current item.');
      const keyIndex = () => keys.control.value === '' ? null : Number(keys.control.value);
      const named = (raw, meaning) => meaning ? `${raw} — ${meaning}` : raw;
      async function inspect(item, fieldOffset) {
        objectFields.replaceChildren();
        const fields = await invoke('maker.discovery.collection', { index: collection.index, keyIndex: keyIndex(), offset: item.index,
          expectedSessionId: page.sessionId, expectedKey: item.keyValue, fieldOffset });
        objectFields.append(el('h4', {}, `Slot ${item.index} · ${fields.runtimeType}`));
        if (fields.count) {
          objectFields.append(table(['Field', 'Declared by', 'Type', 'Live value'], fields.items.map(field =>
            [field.name, field.declaringType, field.enumModule ? `${field.fieldType} · ${field.enumModule}` : field.fieldType,
              named(field.value ?? field.error ?? '—', field.meaning)])));
          const end = fields.offset + fields.items.length;
          objectFields.append(el('div', { class: 'tool-toolbar' },
            fields.offset ? button('Previous fields', () => inspect(item, Math.max(0, fields.offset - 32))) : null,
            el('span', {}, `${fields.offset + 1}–${end} of ${fields.count} fields`),
            end < fields.count ? button('Next fields', () => inspect(item, end)) : null));
        } else objectFields.append(el('p', {}, 'This item has no instance fields to display.'));
        status.textContent = 'Live field inspection completed.';
      }
      async function browse(start, expectedSessionId = null) {
        page = null; items.replaceChildren(); objectFields.replaceChildren(); info.textContent = 'Reading items…';
        page = await invoke('maker.discovery.collection', { index: collection.index, keyIndex: keyIndex(), offset: start, expectedSessionId });
        info.textContent = page.items.length ? `${page.count} current items · slots ${page.offset}–${page.offset + page.items.length - 1}. Keyed bindings require a unique match each time.` :
          page.count ? 'This page is now empty. Browse items again to return to the first slot.' : 'The collection is empty.';
        const scalar = !collection.objectsOnly;
        items.replaceChildren(table(['Slot', 'Key', ...(scalar ? ['Value'] : []), 'Type', 'Inspect'], page.items.map(item => [String(item.index), named(item.keyValue ?? '', item.keyMeaning),
          ...(scalar ? [named(item.value ?? item.error ?? '—', item.valueMeaning)] : []), item.runtimeType || '',
          item.isNull || (keyIndex() !== null && item.keyValue == null) ? item.error || 'Unavailable' : el('div', { class: 'tool-toolbar' },
            button('Inspect fields', () => inspect(item, 0)), item.error || collection.objectsOnly ? null : button('Add value', async () => {
            if (state.selected.size >= 32) throw new Error('A script helper supports up to 32 selected values.');
            const result = await invoke('maker.discovery.bindCollection', { index: collection.index, keyIndex: keyIndex(), itemIndex: item.index,
              expectedSessionId: page.sessionId, expectedKey: item.keyValue ?? null });
            state.selected.add(result.candidate.id); selectedCount();
            status.textContent = `${result.candidate.displayPath} = ${named(result.value.value, result.value.meaning)}. Added to the helper selection.`;
          }))])));
        items.append(el('div', { class: 'tool-toolbar' },
          page.offset > 0 ? button('Previous 64', () => browse(Math.max(0, page.offset - 64), page.sessionId)) : null,
          page.offset + 64 < page.count ? button('Next 64', () => browse(page.offset + 64, page.sessionId)) : null));
        status.textContent = 'Collection read completed.';
      }
      keys.control.onchange = () => { page = null; items.replaceChildren(); objectFields.replaceChildren(); info.textContent = 'Binding changed. Browse again.'; };
      details.replaceChildren(el('h3', {}, collection.displayPath), keys.node,
        button('Browse items', () => browse(0), true), info, items, objectFields);
    }
    async function search() {
      if (!state.discovery) { status.textContent = 'Discover game API first.'; return; }
      const page = await invoke('maker.discovery.search', { category: category.control.value, query: query.control.value, offset });
      offset = page.offset; total = page.total; pageLabel.textContent = total ? `${offset + 1}–${Math.min(offset + 100, total)} of ${total.toLocaleString()}` : 'No matches';
      if (category.control.value === 'types') {
        results.replaceChildren(table(['Type', 'Module', 'Fields / methods', ''], page.items.map(type => [type.fullName, type.module, `${type.fields} / ${type.methods}`, button('Inspect', () => showType(type))])));
      } else if (category.control.value === 'methods') {
        results.replaceChildren(table(['Method signature', 'Declaring type', 'Module', ''], page.items.map(method => [methodDisclosure(method), method.fullName,
          method.module, button('Inspect overloads', () => showType(method, 'methods', method.name))])));
      } else if (category.control.value === 'collections') {
        results.replaceChildren(table(['Collection path', 'Type', ''], page.items.map(collection => [collection.displayPath, collection.objectsOnly ? 'Object fields' : collection.valueKind,
          button('Browse', async () => { showCollection(collection); status.textContent = 'Choose a key or explicit slot, then browse items.'; })])));
      } else {
        results.replaceChildren(table(['Select', 'Reachable field', 'Type', 'Access', 'Live value'], page.items.map(candidate => {
          const check = el('input', { type: 'checkbox', checked: state.selected.has(candidate.id), ariaLabel: `Select ${candidate.displayPath}` });
          check.onchange = () => {
            if (check.checked && state.selected.size >= 32) { check.checked = false; status.textContent = 'A script helper supports up to 32 selected values.'; return; }
            if (check.checked) state.selected.add(candidate.id); else state.selected.delete(candidate.id); selectedCount();
          };
          const value = el('span', { class: 'mono' }, 'Not read');
          return [check, el('span', { title: candidate.note }, candidate.displayPath), candidate.valueKind, candidate.canWrite ? 'Read / write' : 'Read only',
            el('div', { class: 'tool-toolbar' }, value, button('Read', async () => {
              const read = await invoke('maker.discovery.read', { candidateId: candidate.id }); value.textContent = read.meaning ? `${read.value} — ${read.meaning}` : read.value;
              status.textContent = `${candidate.displayPath} read from the attached game at ${new Date().toLocaleTimeString()}.`;
            }))];
        })));
      }
      status.textContent = `Found ${total.toLocaleString()} ${category.control.selectedOptions[0].textContent.toLowerCase()}.`;
    }
    ui.header.append(button('Discover', () => discover(), true));
    body.append(summary, el('div', { class: 'tool-toolbar' }, category.node, query.node, button('Search', async () => { offset = 0; await search(); })),
      results, el('div', { class: 'tool-toolbar' }, button('Previous', async () => { offset = Math.max(0, offset - 100); await search(); }),
        pageLabel, button('Next', async () => { if (offset + 100 < total) { offset += 100; await search(); } })),
      el('div', { class: 'tool-card' }, el('h3', {}, 'Turn selected values into a helper'),
        el('div', { class: 'tool-toolbar' }, className.node, selectionLabel,
          button('Create selected helper', async () => {
            const result = await invoke('maker.discovery.helper', { className: className.control.value, candidateIds: [...state.selected] });
            ctx.invalidateTool?.('helpers');
            await ctx.refreshLibrary();
            status.textContent = `Saved ${result.definition.fields.length} helper values and compiled ${result.dllPath}.`;
            details.replaceChildren(el('p', { class: 'mono' }, result.dllPath), button('Open inspection control', async () => {
              if (await ctx.openDraft(result.control, null) === false) status.textContent = 'Control draft was not opened. Your current edits are unchanged.';
            }),
              button('Edit helper', async () => ctx.activateTool('helpers')));
          }, true),
          button('Build complete catalog DLL', async () => {
            const build = await invoke('maker.discovery.library'); status.textContent = `Compiled ${build.values} values in ${build.classes} classes: ${build.dllPath}`;
          }))), details);
    category.control.onchange = () => void run(async () => { offset = 0; details.replaceChildren(); await search(); });
    query.control.onkeydown = event => { if (event.key === 'Enter') void run(async () => { offset = 0; await search(); }); };
    showSummary(); selectedCount();
    if (state.discovery) setTimeout(() => { if (root.isConnected) void run(search); }, 0);
    return root;
  }

  function renderNetworkMethods(ctx) {
    const { el } = ctx, { id: projectId, executablePath, sourceRoot } = ctx.project();
    const root = el('section', { class: 'tool-panel network-methods' });
    const query = el('input', { type: 'search', maxLength: 256, placeholder: 'e.g. send_account_update' });
    const status = el('p', { class: 'tool-result', role: 'status' });
    const results = el('div', { class: 'tool-table-wrap network-results' });
    const details = el('section', { class: 'network-method-detail', id: 'network-selected-method', ariaLabel: 'Selected method details' });
    const browser = el('div', { class: 'network-browser', hidden: true }, results, details);
    const count = el('span', { class: 'muted' });
    const previous = el('button', { type: 'button', title: 'Previous page (Alt+Left)', onclick: () => void load(Math.max(0, offset - limit), false, true) }, 'Previous');
    const next = el('button', { type: 'button', title: 'Next page (Alt+Right)', onclick: () => void load(offset + limit, false, true) }, 'Next');
    const evidenceKinds = { declared: 'Network declaration', verified: 'Verified script behavior', indicator: 'Network indicator', metadata: 'Method metadata only' };
    let offset = 0, limit = 50, revision = 0, timer, pending = Promise.resolve(), selectedRow = null;
    let inserting = false, insertButton = null;
    function sameProject() {
      const project = ctx.project();
      return project?.id === projectId && project.executablePath === executablePath && project.sourceRoot === sourceRoot;
    }
    const current = sequence => sequence === revision && sameProject();
    function loading(message) {
      results.setAttribute('aria-busy', 'true'); results.replaceChildren(); count.textContent = '';
      selectedRow = insertButton = null; details.replaceChildren(); browser.hidden = true;
      previous.disabled = next.disabled = true; status.textContent = message;
    }
    function insertionAction(node, method) {
      const sequence = revision, known = Array.isArray(method.parameters);
      const target = method.hasOutboundVariant ? el('select', { ariaLabel: 'HUSTLE call to insert' },
        el('option', { value: 'local' }, method.name + ' — call locally'),
        el('option', { value: 'outbound' }, method.name + '_to_opponent — send to opponent')) : null;
      const receiver = el('select', { ariaLabel: 'Game object to call' });
      const receiverLabel = el('label', { hidden: true }, 'Game object to call', receiver);
      const feedback = el('span', { class: 'muted', role: 'status', id: 'network-insert-feedback' },
        known ? '' : 'Insertion needs a recorded argument list.');
      const button = el('button', { class: 'small primary', type: 'button', disabled: !known || inserting,
        title: 'Add this overload at the script cursor.' }, 'Insert into script');
      button.setAttribute('aria-describedby', feedback.id);
      insertButton = known ? button : null;
      const sameSelection = () => current(sequence) && selectedRow === node && insertButton === button;
      button.onclick = async () => {
        const chosen = target?.value;
        const path = receiver.value || null;
        const stillSelected = () => sameSelection() && target?.value === chosen && (receiver.value || null) === path &&
          button.isConnected && !button.closest('[hidden]');
        if (inserting || !stillSelected()) return;
        inserting = button.disabled = true; feedback.textContent = 'Preparing the C# binding…';
        try {
          const inserted = await ctx.insertNetworkMethod(method, stillSelected, chosen === 'outbound', path);
          if (inserted?.kind === 'receiver' && stillSelected()) {
            receiver.replaceChildren(el('option', { value: '' }, 'Choose a receiver'),
              ...inserted.receiverChoices.map(value => el('option', { value }, value)));
            receiverLabel.hidden = false;
            feedback.textContent = inserted.message;
            receiver.focus();
          } else if (sameSelection()) feedback.textContent = inserted === true ? 'Inserted into the script.' : 'Insertion canceled.';
        } catch (error) {
          if (sameSelection()) feedback.textContent = error.message || String(error);
        } finally {
          inserting = false;
          if (insertButton) insertButton.disabled = false;
        }
      };
      return el('div', { class: 'tool-toolbar' }, target ? el('label', {}, 'Call to insert', target) : null, receiverLabel, button, feedback);
    }
    function selectMethod(node, method) {
      if (!sameProject() || !results.contains(node) || node === selectedRow) return;
      if (selectedRow) {
        selectedRow.tabIndex = -1; selectedRow.setAttribute('aria-selected', 'false');
      }
      selectedRow = node; node.tabIndex = 0; node.setAttribute('aria-selected', 'true');
      const evidence = evidenceKinds[method.evidenceKind] || 'Method metadata';
      details.replaceChildren(el('h3', {}, method.name),
        method.owner ? el('div', { class: 'network-owner mono' }, method.owner) : null,
        method.signature ? el('pre', { class: 'network-signature', tabIndex: 0 }, method.signature) : null,
        insertionAction(node, method),
        window.MakerMethodArguments.render(el, method),
        el('dl', { class: 'network-method-evidence' },
          el('dt', {}, 'Evidence'), el('dd', {}, evidence, method.evidence ? el('div', { class: 'muted' }, method.evidence) : null),
          method.system ? el('dt', {}, 'System') : null, method.system ? el('dd', {}, method.system) : null,
          el('dt', {}, 'Source'), el('dd', { class: 'mono' }, method.source || 'Unavailable')));
      details.scrollTop = 0;
    }
    function row(method) {
      const node = el('tr', { tabIndex: -1, title: method.signature || method.name },
        el('td', {}, el('strong', {}, method.name), method.owner ? el('div', { class: 'muted' }, method.owner) : null),
        el('td', {}, Array.isArray(method.parameters) ? String(method.parameters.length) : 'Unavailable'),
        el('td', {}, evidenceKinds[method.evidenceKind] || 'Method metadata'));
      node.setAttribute('aria-selected', 'false'); node.setAttribute('aria-controls', details.id);
      node.onclick = () => { selectMethod(node, method); node.focus(); };
      node.onfocus = () => selectMethod(node, method);
      return node;
    }
    async function load(start = 0, refresh = false, focusResult = false) {
      clearTimeout(timer);
      const sequence = ++revision, text = query.value.trim();
      loading(refresh ? 'Refreshing the project’s method catalog…' : 'Reading network methods from the project’s files…');
      try {
        // Share the initial index build and skip searches superseded while it was reading.
        await pending.catch(() => {});
        if (!current(sequence)) return;
        pending = ctx.call('maker.discovery.networkMethods', { projectId, query: text, offset: start, limit, refresh }, { quiet: true });
        const page = await pending;
        if (!current(sequence)) return;
        offset = page.offset; limit = page.limit;
        if (page.methods.length) {
          results.append(el('table', { class: 'tool-table', role: 'grid', ariaLabel: 'Network method results', ariaReadOnly: 'true' },
            el('thead', {}, el('tr', {}, ...['Method', 'Arguments', 'Evidence'].map(label => el('th', { scope: 'col' }, label)))),
            el('tbody', {}, ...page.methods.map(row))));
          browser.hidden = false;
          selectMethod(results.querySelector('tbody tr'), page.methods[0]);
          if (focusResult) selectedRow.focus();
          count.textContent = `${(offset + 1).toLocaleString()}–${(offset + page.methods.length).toLocaleString()} of ${page.total.toLocaleString()}`;
        } else if (page.provider !== 'Unavailable') {
          count.textContent = text ? `No matches for “${text}”` : 'No indexed network matches';
        }
        previous.disabled = offset === 0;
        next.disabled = offset + limit >= page.total;
        status.textContent = [page.provider, page.message || 'Enter part of a method or type name to search the catalog.'].filter(Boolean).join(' · ');
      } catch (error) {
        if (current(sequence)) status.textContent = error.message || String(error);
      } finally {
        if (current(sequence)) results.removeAttribute('aria-busy');
      }
    }
    query.oninput = () => {
      ++revision; clearTimeout(timer); loading('Searching the project’s method catalog…');
      timer = setTimeout(() => void load(), 200);
    };
    query.onkeydown = event => {
      if (event.key === 'Enter') { event.preventDefault(); void load(); }
      if (event.key === 'ArrowDown' && selectedRow) { event.preventDefault(); selectedRow.focus(); }
    };
    root.onkeydown = event => {
      if (event.ctrlKey && event.key.toLowerCase() === 'f') { event.preventDefault(); query.focus(); query.select(); return; }
      if (event.altKey && event.key === 'ArrowLeft' && !previous.disabled) { event.preventDefault(); previous.click(); return; }
      if (event.altKey && event.key === 'ArrowRight' && !next.disabled) { event.preventDefault(); next.click(); return; }
      if (!selectedRow || event.target !== selectedRow) return;
      const target = { ArrowUp: selectedRow.previousElementSibling, ArrowDown: selectedRow.nextElementSibling,
        Home: selectedRow.parentElement.firstElementChild, End: selectedRow.parentElement.lastElementChild };
      if (Object.hasOwn(target, event.key)) { event.preventDefault(); (target[event.key] || selectedRow).focus(); }
    };
    root.append(el('div', { class: 'tool-toolbar', role: 'search' }, el('label', {}, 'Method, type or network system', query),
      el('button', { type: 'button', class: 'primary', onclick: () => void load() }, 'Search'),
      el('button', { type: 'button', onclick: () => void load(0, true) }, 'Refresh catalog')),
      status, browser, el('div', { class: 'tool-toolbar' }, previous, count, next));
    void load();
    return root;
  }

  function renderIds(ctx) {
    const ui = create(ctx, 'ID lookup', 'Look up numeric IDs and enum values from this game’s compiled metadata. The game can be closed.');
    const { el, root, body, status, invoke, run, button, input, table, state } = ui;
    const query = input('Number, name or category', '', { type: 'search', placeholder: '71, 0x47, 0b0100_0111, Copper Coin…' });
    const results = el('div'), notes = el('p', { class: 'muted' }), pageLabel = el('span', { class: 'muted' });
    let offset = 0, total = 0, snapshotId = null;
    async function copy(value, label) {
      await ctx.api.copyText(value);
      status.textContent = `Copied ${label}: ${value}`;
    }
    async function search() {
      results.replaceChildren(); pageLabel.textContent = 'Loading…';
      const page = await invoke('maker.discovery.ids', { snapshotId, query: query.control.value, offset });
      snapshotId = page.snapshotId; offset = page.offset; total = page.total;
      pageLabel.textContent = total ? `${offset + 1}–${Math.min(offset + 100, total)} of ${total.toLocaleString()}` : 'No matches';
      notes.textContent = [page.truncated ? 'Partial catalog: discovery limits reached.' : '', ...(page.warnings || [])].filter(Boolean).join(' ');
      results.replaceChildren(total ? table(['ID / value', 'Name', 'Category / type', 'Module', 'Copy'], page.items.map(entry => [
        el('code', {}, entry.value), el('span', { title: entry.name }, entry.displayName || entry.name),
        el('span', {}, entry.typeName, entry.isEnum ? ' (enum)' : ''), entry.module,
        el('div', { class: 'tool-toolbar' }, button('Copy ID', () => copy(entry.value, 'ID')),
          button('Copy symbol', () => copy(entry.qualifiedName || `${entry.typeName}.${entry.name}`, 'symbol')))
      ])) : el('p', { class: 'tool-card' }, 'No matching numeric IDs were found in this game’s compiled constants. Try a number, name or category. Runtime and modded IDs may not be declared here.'));
      status.textContent = `Found ${total.toLocaleString()} named numeric values. Numbers match exact values; combine a category and number to narrow the results.`;
    }
    ui.header.append(button('Reload catalog', async () => {
      state.discovery = await invoke('maker.discovery.scan', { snapshotId: null }); state.selected.clear();
      ctx.invalidateTool?.('discovery'); snapshotId = state.snapshotId; offset = 0; await search();
    }));
    body.append(el('p', { class: 'muted' }, 'Search the ID number to see its name, or search a name to find its number. Categories distinguish item IDs from NPCs, projectiles and other values. Names come from the selected game’s constants and enums; an unknown number stays unnamed.'),
      el('div', { class: 'tool-toolbar' }, query.node, button('Search', async () => { offset = 0; await search(); }, true)), notes,
      results, el('div', { class: 'tool-toolbar' }, button('Previous', async () => { if (offset > 0) { offset = Math.max(0, offset - 100); await search(); } }),
        pageLabel, button('Next', async () => { if (offset + 100 < total) { offset += 100; await search(); } })));
    query.control.onkeydown = event => { if (event.key === 'Enter') void run(async () => { offset = 0; await search(); }); };
    setTimeout(() => { if (root.isConnected) void run(search, 'Reading named IDs from the game’s compiled metadata…'); }, 0);
    return root;
  }

  function renderArmaData(ctx) {
    const { el } = ctx, profile = ctx.project(), projectId = profile.id, executable = profile.executablePath;
    const root = el('section', { class: 'tool-panel arma-data' });
    const search = el('input', { type: 'search', maxLength: 256, placeholder: 'Item name, resource ID or player method', ariaLabel: 'Search Arma data' });
    const refresh = el('button', { type: 'button', onclick: () => { index = null; void load(0); } }, 'Reindex files');
    const status = el('p', { class: 'tool-result', role: 'status' });
    const warnings = el('div', { class: 'muted' });
    const results = el('div', { class: 'tool-table-wrap' });
    const pageLabel = el('span', { class: 'muted' });
    const previous = el('button', { type: 'button', onclick: () => void load(Math.max(0, offset - 100)) }, 'Previous');
    const next = el('button', { type: 'button', onclick: () => void load(offset + 100) }, 'Next');
    const filters = el('div', { role: 'group', ariaLabel: 'Data categories', class: 'tool-toolbar arma-data-filters' });
    const categories = { all: 'All', items: 'Items', players: 'Player lists', resources: 'Resources', bindings: 'Native bindings', types: 'Types' };
    const kindNames = { item: 'Item', resource: 'Resource', playerArray: 'Player array definition', binding: 'Native binding', type: 'Native type' };
    let category = 'all', index = null, revision = 0, timer, offset = 0;
    const sameProject = () => ctx.project()?.id === projectId && ctx.project().executablePath === executable;
    for (const [value, label] of Object.entries(categories)) {
      const button = el('button', { type: 'button', onclick: () => {
        category = value;
        for (const filter of filters.children) filter.setAttribute('aria-pressed', String(filter === button));
        void load(0);
      } }, label);
      button.dataset.category = value; button.setAttribute('aria-pressed', String(value === category)); filters.append(button);
    }
    function indexPage() {
      if (!index) {
        refresh.disabled = true;
        const pending = ctx.call('maker.discovery.gameData', { projectId, query: '', category: 'all', offset: 0 }, { quiet: true });
        index = pending;
        pending.then(() => { if (index === pending) refresh.disabled = false; },
          () => { if (index === pending) { index = null; refresh.disabled = false; } });
      }
      return index;
    }
    function copyButton(label, text) {
      return el('button', { type: 'button', onclick: async () => {
        const selection = revision;
        try {
          await ctx.api.copyText(text);
          if (selection === revision && sameProject()) status.textContent = 'Copied ' + text;
        } catch (error) {
          if (selection === revision && sameProject()) status.textContent = 'Could not copy the value. ' + error.message;
        }
      } }, label);
    }
    function resultRow(entry) {
      const resource = entry.kind === 'item' || entry.kind === 'resource';
      const actions = resource
        ? [copyButton('Copy ID', entry.value), copyButton('Copy reference', entry.detail)]
        : [copyButton('Copy symbol', entry.value)];
      return el('tr', {},
        el('td', {}, el('strong', {}, entry.name), el('div', { class: 'muted' }, entry.path)),
        el('td', {}, kindNames[entry.kind] || entry.kind),
        el('td', {}, el('code', {}, entry.value), resource ? null : el('div', { class: 'muted' }, entry.detail)),
        el('td', {}, entry.source), el('td', {}, el('div', { class: 'arma-data-copy' }, ...actions)));
    }
    function loading() {
      root.setAttribute('aria-busy', 'true'); results.replaceChildren(); warnings.replaceChildren();
      pageLabel.textContent = ''; previous.disabled = next.disabled = true;
      status.textContent = refresh.disabled || !index ? 'Indexing installed Arma files…' : 'Searching Arma data…';
    }
    async function load(start) {
      clearTimeout(timer);
      const request = ++revision, query = search.value.trim(), selected = category;
      loading();
      const current = () => request === revision && sameProject();
      try {
        // Share the first scan even if the user types or changes category before it finishes.
        const first = await indexPage();
        if (!current()) return;
        const page = !query && selected === 'all' && !start ? first : await ctx.call('maker.discovery.gameData',
          { projectId, snapshotId: first.snapshotId, query, category: selected, offset: start }, { quiet: true });
        if (!current()) return;
        offset = page.offset;
        for (const filter of filters.children) {
          const key = filter.dataset.category, count = page.counts?.[key];
          filter.textContent = categories[key] + (Number.isInteger(count) ? ' (' + count.toLocaleString() + ')' : '');
        }
        for (const warning of page.warnings || []) warnings.append(el('p', {}, warning));
        if (page.items.length) {
          results.append(el('table', { class: 'tool-table', ariaLabel: 'Arma data results' },
            el('thead', {}, el('tr', {}, ...['Name / path', 'Kind', 'ID / definition', 'Source', 'Copy'].map(label => el('th', {}, label)))),
            el('tbody', {}, ...page.items.map(resultRow))));
          pageLabel.textContent = (offset + 1).toLocaleString() + '–' + (offset + page.items.length).toLocaleString() + ' of ' + page.total.toLocaleString();
          status.textContent = selected === 'players' ? 'These definitions show how PlayerManager fills arrays of player IDs.'
            : 'Search by name, resource ID, game path or native symbol.';
        } else {
          status.textContent = 'No results. Try another search or data category.';
        }
        previous.disabled = offset === 0; next.disabled = offset + 100 >= page.total;
      } catch (error) {
        if (current()) status.textContent = error.message || String(error);
      } finally {
        if (current()) root.removeAttribute('aria-busy');
      }
    }
    search.oninput = () => {
      ++revision; clearTimeout(timer); loading(); timer = setTimeout(() => void load(0), 180);
    };
    search.onkeydown = event => { if (event.key === 'Enter') { event.preventDefault(); void load(0); } };
    root.append(el('div', { class: 'tool-toolbar' }, search, el('button', { type: 'button', onclick: () => void load(0) }, 'Search'), refresh),
      filters, status, warnings, results, el('div', { class: 'tool-toolbar' }, previous, pageLabel, next));
    void load(0);
    return root;
  }

  function renderRecovery(ctx) {
    const ui = create(ctx, 'Code recovery', 'Inspect compiled files offline. Recovered code and type layouts are separate from verified debugger source.', 'maker.recovery.cancel');
    const { el, root, body, status, state, run, button, input, select, table } = ui;
    let viewSnapshotId;
    const invoke = (method, args = {}) => ui.invoke(method, { snapshotId: viewSnapshotId, ...args });
    const mode = select('Recovery mode', [{ value: 'managed', label: 'Managed C# / IL' }, { value: 'native', label: 'Native x86 / x64' }, { value: 'il2cpp', label: 'Unity IL2CPP layouts' }], state.recoveryMode || 'managed');
    const path = input('Assembly or native binary', '', { placeholder: 'Choose .dll or .exe', readOnly: true });
    const metadata = input('IL2CPP metadata', '', { placeholder: 'global-metadata.dat', readOnly: true });
    const unity = input('Unity version', '', { placeholder: 'e.g. 6000.0.23f1' });
    const language = select('Recovered text', [{ value: 'CSharp', label: 'C# reconstruction' }, { value: 'IL', label: 'IL disassembly' }], 'CSharp');
    const managedCategory = select('Managed catalog', [{ value: 'types', label: 'Types' }, { value: 'allMethods', label: 'Methods across assembly' }], 'types');
    const nativeCategory = select('Native catalog', ['functions', 'sections', 'imports', 'exports', 'strings'], 'functions');
    const query = input('Search', '', { type: 'search', placeholder: 'Type, method, symbol or string…' });
    const rva = input('Relative virtual address', '0x0');
    const bytes = input('Disassembly bytes', '512', { type: 'number', min: '1', max: '65536' });
    const document = el('pre', { class: 'tool-result mono recovered-source', tabIndex: 0, ariaLabel: 'Recovered document' });
    const results = el('div'), members = el('div', { class: 'tool-card' }), summary = el('div', { class: 'tool-card' });
    const pageLabel = el('span', { class: 'muted' }); let offset = 0, total = 0, documentToken = null, documentId = null, documentExtension = '';
    function showDocument(value, extension, token = null) {
      document.textContent = value.text; documentId = value.documentId; documentExtension = extension; documentToken = token;
    }
    function clearCatalogView() {
      results.replaceChildren(); members.replaceChildren(); pageLabel.textContent = ''; offset = 0; total = 0;
      document.textContent = ''; documentId = null; documentToken = null; documentExtension = '';
    }
    async function chooseFile(target, title, extensions) {
      const selected = await ctx.api.chooseFile({ title, extensions }); if (selected) target.value = selected;
      status.textContent = selected ? 'File selected. Open to inspect it.' : 'File selection cancelled.';
    }
    const metadataRow = el('div', { class: 'tool-toolbar' }, metadata.node, button('Choose metadata…', () => chooseFile(metadata.control, 'Choose IL2CPP metadata', ['dat'])), unity.node);
    const nativeRow = el('div', { class: 'tool-toolbar' }, rva.node, bytes.node,
      button('Disassemble', async () => {
        const value = await invoke('maker.recovery.disassemble', { rva: rva.control.value, byteCount: Number(bytes.control.value) });
        showDocument(value, 'asm'); status.textContent = value.warnings.join(' ') || 'Native disassembly recovered from file bytes.';
      }));
    const draftName = input('Draft name', 'Recovered value'), valueKind = select('Numeric type', kinds, 'Int32');
    const writable = select('Control kind', [{ value: 'false', label: 'Read-only watch' }, { value: 'true', label: 'Set value button' }], 'false');
    const writeValue = input('Set value', '0');
    const nativeDraft = el('details', { class: 'tool-card' }, el('summary', {}, 'Create a control from a data RVA'),
      el('p', { class: 'muted' }, 'The module must uniquely match this game. A data RVA must fit a readable data section; executable code and IL2CPP instance-field offsets are not value addresses.'),
      el('div', { class: 'tool-toolbar' }, draftName.node, valueKind.node, writable.node, writeValue.node,
        button('Create memory draft', async () => {
          const draft = await invoke('maker.recovery.nativeDraft', { name: draftName.control.value, valueKind: valueKind.control.value,
            writable: writable.control.value === 'true', value: writeValue.control.value, rva: rva.control.value });
          if (await ctx.openDraft(draft, null) === false) status.textContent = 'Control draft was not opened. Your current edits are unchanged.';
        }, true)));
    function currentSummary() { return state[mode.control.value + 'Recovery']; }
    function showSummary() {
      const data = currentSummary();
      summary.replaceChildren();
      if (!data) { summary.append(el('p', {}, 'Choose the compiled file and select Open.')); return; }
      const label = mode.control.value === 'managed' ? `${data.module} · ${data.types.toLocaleString()} types` :
        mode.control.value === 'native' ? `${data.module} · ${data.architecture} · ${data.functions.toLocaleString()} functions · ${data.strings.toLocaleString()} strings` :
          `Unity ${data.unityVersion} · metadata ${data.metadataVersion} · ${data.types.toLocaleString()} types`;
      summary.append(el('strong', {}, label));
      if (data.sha256) summary.append(el('p', { class: 'mono' }, 'SHA-256 ' + data.sha256));
      for (const warning of data.warnings || []) summary.append(el('p', { class: 'muted' }, warning));
    }
    function showMode() {
      viewSnapshotId = state.snapshotId;
      state.recoveryMode = mode.control.value; metadataRow.hidden = mode.control.value !== 'il2cpp';
      language.node.hidden = managedCategory.node.hidden = mode.control.value !== 'managed'; nativeCategory.node.hidden = mode.control.value !== 'native';
      nativeRow.hidden = nativeDraft.hidden = mode.control.value !== 'native';
      clearCatalogView();
      path.control.value = state[mode.control.value + 'Path'] || ''; showSummary();
    }
    async function recover(token) {
      const value = await invoke('maker.recovery.document', { metadataToken: token, language: language.control.value });
      showDocument(value, language.control.value === 'IL' ? 'il' : 'cs', token);
      status.textContent = [`${value.typeFullName}${value.memberName ? '.' + value.memberName : ''} recovered as ${language.control.value}.`, ...(value.warnings || [])].join(' ');
    }
    async function search() {
      if (!currentSummary()) { status.textContent = 'Open a compiled file first.'; return; }
      const acrossMethods = mode.control.value === 'managed' && managedCategory.control.value === 'allMethods';
      const methods = { managed: acrossMethods ? 'maker.recovery.managedMethods' : 'maker.recovery.managedTypes', native: 'maker.recovery.nativeItems', il2cpp: 'maker.recovery.il2CppTypes' };
      const page = await invoke(methods[mode.control.value], { query: query.control.value, category: acrossMethods ? 'allMethods' : nativeCategory.control.value, offset });
      if (page.snapshotId) viewSnapshotId = page.snapshotId;
      offset = page.offset; total = page.total; pageLabel.textContent = total ? `${offset + 1}–${Math.min(offset + 100, total)} of ${total.toLocaleString()}` : 'No matches';
      if (acrossMethods) results.replaceChildren(table(['Declaring type', 'Method', 'Body', ''], page.items.map(method => [method.fullName, method.displayName,
        method.hasBody ? 'Compiled IL' : 'No IL body', button('Recover', () => recover(method.metadataToken))])));
      else if (mode.control.value === 'managed') results.replaceChildren(table(['Type', 'Methods', ''], page.items.map(type => [type.fullName, String(type.methodCount),
        button('Select type', async () => {
          const methodQuery = input('Find a method', '', { type: 'search' }), methodRows = el('div'), methodCount = el('span', { class: 'muted' });
          let methodOffset = 0, methodTotal = 0;
          async function loadMethods() {
            const page = await invoke('maker.recovery.managedMethods', { metadataToken: type.metadataToken, query: methodQuery.control.value, offset: methodOffset });
            methodOffset = page.offset; methodTotal = page.total;
            methodCount.textContent = page.total ? `${page.offset + 1}–${Math.min(page.offset + 100, page.total)} of ${page.total}` : 'No methods';
            methodRows.replaceChildren(table(['Method', 'Body', ''], page.items.map(method => [method.displayName, method.hasBody ? 'Compiled IL' : 'No IL body', button('Recover', () => recover(method.metadataToken))])));
          }
          members.replaceChildren(el('h3', {}, type.fullName), el('div', { class: 'tool-toolbar' },
            button('Recover whole type', () => recover(type.metadataToken), true),
            button('Find helper fields in this game', async () => {
              state.discovery = await invoke('maker.recovery.exploreType', { metadataToken: type.metadataToken }); state.selected.clear();
              ctx.invalidateTool?.('discovery');
              ctx.activateTool('discovery');
            })),
          el('div', { class: 'tool-toolbar' }, methodQuery.node, button('Filter methods', async () => { methodOffset = 0; await loadMethods(); })), methodRows,
          el('div', { class: 'tool-toolbar' }, button('Previous methods', async () => { methodOffset = Math.max(0, methodOffset - 100); await loadMethods(); }), methodCount,
            button('Next methods', async () => { if (methodOffset + 100 < methodTotal) { methodOffset += 100; await loadMethods(); } })));
          await loadMethods();
          await recover(type.metadataToken);
        })])));
      else if (mode.control.value === 'il2cpp') results.replaceChildren(table(['Type', 'Image', ''], page.items.map(type => [type.fullName, type.imageName || '',
        button('Recover layout', async () => { const value = await invoke('maker.recovery.il2CppType', { index: type.index }); showDocument(value, 'txt'); status.textContent = 'Type schema recovered. Offsets describe layout, not live object addresses.'; })])));
      else {
        const category = nativeCategory.control.value;
        const columns = category === 'sections' ? ['name', 'rva', 'virtualSize', 'readable', 'writable', 'executable'] :
          category === 'imports' ? ['module', 'name', 'iatRva'] : category === 'exports' ? ['name', 'rva', 'forwarder'] :
            category === 'strings' ? ['rva', 'text', 'encoding'] : ['name', 'rva', 'size', 'source'];
        results.replaceChildren(table([...columns, ''], page.items.map(item => [...columns.map(key => key.toLowerCase().endsWith('rva') ? `0x${Number(item[key]).toString(16).toUpperCase()}` : String(item[key] ?? '')),
          button('Use RVA', async () => { rva.control.value = `0x${Number(item.rva ?? item.iatRva).toString(16).toUpperCase()}`; status.textContent = 'RVA selected. Choose Disassemble for executable sections, or create a data control.'; })])));
      }
      status.textContent = `${total.toLocaleString()} matches.`;
    }
    body.append(el('div', { class: 'tool-toolbar' }, mode.node, path.node,
      button('Browse…', () => chooseFile(path.control, 'Choose compiled executable or library', ['dll', 'exe'])),
      button('Open', async () => {
        const method = { managed: 'maker.recovery.openManaged', native: 'maker.recovery.openNative', il2cpp: 'maker.recovery.openIl2Cpp' }[mode.control.value];
        const value = await invoke(method, { snapshotId: null, path: path.control.value, metadataPath: metadata.control.value, unityVersion: unity.control.value });
        viewSnapshotId = value.snapshotId;
        state[mode.control.value + 'Recovery'] = value; state[mode.control.value + 'Path'] = path.control.value;
        if (value.unityVersion) unity.control.value = value.unityVersion;
        if (value.entryPointRva != null) rva.control.value = '0x' + value.entryPointRva.toString(16);
        clearCatalogView(); showSummary(); await search();
      }, true)), metadataRow, summary,
      el('div', { class: 'tool-toolbar' }, query.node, language.node, managedCategory.node, nativeCategory.node, button('Search', async () => { offset = 0; await search(); })),
      results, el('div', { class: 'tool-toolbar' }, button('Previous', async () => { offset = Math.max(0, offset - 100); await search(); }), pageLabel,
        button('Next', async () => { if (offset + 100 < total) { offset += 100; await search(); } })),
      nativeRow, nativeDraft, members,
      el('div', { class: 'tool-toolbar' }, el('h3', {}, 'Recovered document'), button('Export document…', async () => {
        if (!document.textContent) throw new Error('Recover and review a document before exporting.');
        const extension = documentExtension;
        const selected = await ctx.api.saveFile({ title: 'Export recovered document', defaultPath: `Recovered.${extension}`, extensions: [extension, 'txt'] });
        if (!selected) { status.textContent = 'Export cancelled.'; return; }
        const result = await invoke('maker.recovery.export', { path: selected, documentId }); status.textContent = result.message;
      })), document);
    mode.control.onchange = () => { showMode(); if (currentSummary()) void run(search); };
    nativeCategory.control.onchange = () => void run(async () => { offset = 0; await search(); });
    managedCategory.control.onchange = () => void run(async () => { offset = 0; members.replaceChildren(); await search(); });
    language.control.onchange = () => { if (documentToken) void run(() => recover(documentToken)); };
    query.control.onkeydown = event => { if (event.key === 'Enter') void run(async () => { offset = 0; await search(); }); };
    showMode();
    if (currentSummary()) setTimeout(() => { if (root.isConnected) void run(search); }, 0);
    return root;
  }

  window.makerTools ||= [];
  window.makerTools.push(
    { id: 'discovery', title: 'Game API', kicker: 'INSPECT', description: 'Types, fields and entities', render: renderDiscovery },
    { id: 'network', title: 'Network methods', kicker: 'INSPECT', description: 'Search network declarations and possible matches in this game’s files. Select a method to inspect its arguments and source.', render: renderNetworkMethods },
    { id: 'ids', title: 'ID lookup', kicker: 'INSPECT', description: 'Names for item IDs, constants and enum values', render: renderIds,
      forProject(profile) {
        return /(?:^|[\\/])ArmaReforgerSteam\.exe$/i.test(profile?.executablePath || '') ? {
          id: 'ids', title: 'Find Arma data', kicker: 'INSPECT', description: 'Item IDs, resource references and player-array definitions from your installed game.',
          overviewAction: true, render: renderArmaData
        } : this;
      } },
    { id: 'recovery', title: 'Code recovery', kicker: 'INSPECT', description: 'C#, IL, native and IL2CPP', render: renderRecovery }
  );
})();
