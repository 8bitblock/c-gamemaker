'use strict';
(() => {
  const tools = window.makerTools ||= [];
  const kinds = ['Int8', 'UInt8', 'Int16', 'UInt16', 'Int32', 'UInt32', 'Int64', 'UInt64', 'Float32', 'Float64'];
  const emptyId = '00000000-0000-0000-0000-000000000000';
  const clone = value => structuredClone(value);
  const id = () => crypto.randomUUID();
  const recipe = () => ({ kind: 'ModuleOffset', address: '0', module: '', offset: '0', pointerOffsets: [], pattern: '', patternOffset: '0', patternRelative32: false, sessionId: null });
  const field = () => ({ id: id(), name: 'Value', valueKind: 'Int32', recipe: recipe(), minimum: '', maximum: '' });
  const operand = (value = '0') => ({ kind: 'Literal', value });
  const step = (kind = 'Log') => ({ id: id(), kind, fieldId: emptyId, value: operand(kind === 'Log' ? 'Action completed' : kind === 'Repeat' ? '3' : '0'), alternateValue: operand('1'), resultName: '', valueType: 'Number', valueKind: 'Int32', comparison: 'Equal', steps: [], elseSteps: [], key: 'value', label: 'Value', subject: '', adapterId: emptyId, commandId: '', arguments: {}, adapterResultKey: '' });
  const definition = () => ({ schemaVersion: 1, isToggle: false, customCode: false, generatedScriptSha256: '', generatedDisableScriptSha256: '', fields: [], onSteps: [], offSteps: [] });
  const freshIds = value => { value.id = id(); for (const child of [...(value.steps || []), ...(value.elseSteps || [])]) freshIds(child); return value; };
  const models = { composer: new Map(), helpers: new Map(), adapters: new Map() };
  // MakerHost keeps one built example and one launched sample across all projects.
  let builtSample = null, ownedSample = null;
  const recoveryKey = (kind, projectId) => `trainer-maker.authoring.v1.${kind}.${projectId}`;
  function recover(kind, projectId, fallback) {
    try {
      const text = localStorage.getItem(recoveryKey(kind, projectId));
      if (!text || text.length > 8_000_000) return fallback;
      const saved = JSON.parse(text);
      if (saved.schema !== 1 || saved.projectId !== projectId || saved.kind !== kind || !saved.draft) return fallback;
      const value = saved.draft;
      if (kind === 'composer' && (!value.definition || !Array.isArray(value.definition.onSteps) || !Array.isArray(value.definition.offSteps) || !Array.isArray(value.parameters))) return fallback;
      if (kind === 'helpers' && (!value.helper || !Array.isArray(value.helper.fields))) return fallback;
      if (kind === 'adapters' && value.adapter && (!Array.isArray(value.adapter.sources) || !Array.isArray(value.adapter.commands))) return fallback;
      return { ...fallback, ...value, restored: true };
    } catch { return fallback; }
  }
  function persist(kind, projectId, model) {
    const draft = kind === 'composer' ? { name: model.name, definition: model.definition, parameters: model.parameters, timeoutSeconds: model.timeoutSeconds, controlId: model.controlId, tab: model.tab }
      : kind === 'helpers' ? { helper: model.helper } : { adapter: model.adapter, file: model.file, tab: model.tab, commandJson: model.commandJson ?? null };
    try { localStorage.setItem(recoveryKey(kind, projectId), JSON.stringify({ schema: 1, projectId, kind, draft })); model.persistenceError = false; return true; }
    catch { model.persistenceError = true; return false; }
  }
  function persistAll() {
    let success = true;
    for (const [kind, values] of Object.entries(models)) for (const [projectId, model] of values) success = persist(kind, projectId, model) && success;
    return success;
  }
  function authoringSignature(kind, model) {
    return JSON.stringify(kind === 'composer' ? { name: model.name, definition: model.definition, parameters: model.parameters, timeoutSeconds: model.timeoutSeconds, controlId: model.controlId }
      : kind === 'helpers' ? model.helper : { adapter: model.adapter, commandJson: model.commandJson ?? null });
  }
  function mayReplace(kind, model) {
    return authoringSignature(kind, model) === model.baseline || confirm('Replace this unsaved workspace draft? Save it first if you want to keep it.');
  }
  function watchDraft(u, kind, model) {
    model.baseline ??= model.restored ? '' : authoringSignature(kind, model);
    const note = u.h('p', { class: 'muted' }, model.restored ? 'Recovered this project’s local workspace draft. Save when it is ready.' : 'Workspace edits are recovered locally when you return.');
    u.root.append(note);
    const save = () => {
      const ok = persist(kind, u.projectId, model);
      if (!ok) { note.textContent = 'Local draft recovery is unavailable or full. Save or export this work before closing.'; note.classList.add('error'); }
      return ok;
    };
    for (const event of ['input', 'change', 'click']) u.root.addEventListener(event, save);
    return save;
  }
  window.makerAuthoringDrafts = { persistAll };
  window.addEventListener('beforeunload', persistAll);

  function ui(ctx) {
    const h = ctx.el, projectId = ctx.project().id;
    const root = h('section', { class: 'tool-panel' });
    const message = h('div', { class: 'tool-result', role: 'status' });
    const current = () => ctx.project()?.id === projectId;
    const input = (label, value, changed, props = {}) => {
      const control = h('input', { value: value ?? '', ...props, oninput: event => changed?.(event.target.type === 'checkbox' ? event.target.checked : event.target.value) });
      return h('label', {}, h('span', {}, label), control);
    };
    const select = (label, values, value, changed) => {
      const control = h('select', { onchange: event => changed(event.target.value) }, ...values.map(item => {
        const option = typeof item === 'string' ? { value: item, label: item } : item;
        return h('option', { value: option.value }, option.label);
      }));
      control.value = value ?? '';
      return h('label', {}, h('span', {}, label), control);
    };
    const checkbox = (label, checked, changed) => input(label, '', changed, { type: 'checkbox', checked: !!checked });
    const area = (label, value, changed, props = {}) => h('label', {}, h('span', {}, label), h('textarea', { class: 'mono', rows: 10, value: value ?? '', spellcheck: false, ...props, oninput: event => changed?.(event.target.value) }));
    const button = (label, run, props = {}) => h('button', { type: 'button', ...props, onclick: async event => {
      const button = event.currentTarget;
      if (button.disabled || !current()) return;
      button.disabled = true;
      try { message.textContent = ''; await run(); }
      catch (error) { message.textContent = error?.message || String(error); message.classList.add('error'); }
      finally { button.disabled = false; }
    } }, label);
    const rpc = (method, data = {}) => { if (!current()) throw new Error('The selected project changed.'); return ctx.call(method, { ...data, projectId }); };
    const show = value => {
      if (!current()) return;
      message.classList.remove('error');
      message.textContent = typeof value === 'string' ? value : value.message || JSON.stringify(value, null, 2);
    };
    const toolbar = (...children) => h('div', { class: 'tool-toolbar' }, ...children);
    const card = (title, ...children) => h('section', { class: 'tool-card' }, h('h3', {}, title), ...children);
    return { ctx, h, root, message, projectId, current, input, select, checkbox, area, button, rpc, show, toolbar, card };
  }

  tools.push({
    id: 'composer', title: 'Action composer', kicker: 'VISUAL AUTHORING',
    description: 'Build readable actions from values, conditions, adjustable inputs, and adapter commands.',
    render(ctx) {
      const u = ui(ctx), { h, root, input, select, checkbox, area, button, toolbar, card, rpc } = u;
      let model = models.composer.get(u.projectId);
      if (!model) { model = recover('composer', u.projectId, { name: 'New visual action', definition: definition(), parameters: [], timeoutSeconds: 30, controlId: null, tab: 'on', context: null }); models.composer.set(u.projectId, model); }
      const persistDraft = watchDraft(u, 'composer', model);
      const content = h('div'); root.append(content, u.message);
      const availableFields = () => (model.context?.helpers || []).flatMap(helper => helper.fields.map(f => ({ ...f, group: helper.className })));
      const adapters = () => model.context?.adapters || [];
      const collect = () => ({ name: model.name, definition: model.definition, parameters: model.parameters, timeoutSeconds: model.timeoutSeconds, controlId: model.controlId });
      const fieldChoices = () => [{ value: emptyId, label: 'Choose a helper value…' }, ...model.definition.fields.map(f => ({ value: f.id, label: `${f.name} · ${f.valueKind}` }))];
      const setField = (s, value) => { s.fieldId = value; const f = model.definition.fields.find(f => f.id === value); if (f) { s.valueKind = f.valueKind; s.valueType = f.managed?.isBoolean ? 'Boolean' : 'Number'; } };
      function operandEditor(label, value) {
        return h('div', { class: 'tool-toolbar' }, select(`${label} source`, ['Literal', 'Parameter', 'Variable'], value.kind, v => { value.kind = v; }), input(label, value.value, v => { value.value = v; }, { placeholder: 'Value, input key, or result name' }));
      }
      function renderSteps(items, depth = 0) {
        const list = h('div', { class: 'action-steps' });
        items.forEach((s, index) => {
          const box = card(`${index + 1}. ${s.kind}`);
          box.style.marginLeft = `${depth ? 14 : 0}px`;
          box.append(toolbar(select('Step', ['Read', 'Set', 'Add', 'Toggle', 'If', 'Delay', 'Repeat', 'Log', 'ReportState', 'AdapterCommand'], s.kind, value => {
            const removesSteps = s.steps.length && !['If', 'Repeat'].includes(value);
            const removesElse = s.elseSteps.length && value !== 'If';
            if ((removesSteps || removesElse) && !confirm('Changing this step removes nested steps or its Else branch. Continue?')) { draw(); return; }
            s.kind = value; if (!['If', 'Repeat'].includes(value)) s.steps = []; if (value !== 'If') s.elseSteps = []; draw();
          }), button('↑', () => { if (index) { [items[index - 1], items[index]] = [s, items[index - 1]]; draw(); } }, { title: 'Move step up', disabled: index === 0 }),
          button('↓', () => { if (index < items.length - 1) { [items[index + 1], items[index]] = [s, items[index + 1]]; draw(); } }, { title: 'Move step down', disabled: index === items.length - 1 }),
          button('Duplicate', () => { items.splice(index + 1, 0, freshIds(clone(s))); draw(); }), button('Remove', () => { items.splice(index, 1); draw(); })));
          if (['Read', 'Set', 'Add', 'Toggle'].includes(s.kind)) {
            box.append(select('Helper value', fieldChoices(), s.fieldId, value => { setField(s, value); draw(); }));
            if (s.kind !== 'Read') box.append(operandEditor(s.kind === 'Toggle' ? 'First value' : 'Value', s.value));
            if (s.kind === 'Toggle') box.append(operandEditor('Second value', s.alternateValue));
            box.append(input('Result name (optional)', s.resultName, v => { s.resultName = v; }));
          }
          if (s.kind === 'If') {
            box.append(toolbar(select('Compare as', ['Number', 'Boolean', 'Text'], s.valueType, v => { s.valueType = v; }), select('Numeric type', kinds, s.valueKind, v => { s.valueKind = v; }), select('Condition', ['Equal', 'NotEqual', 'Less', 'LessOrEqual', 'Greater', 'GreaterOrEqual'], s.comparison, v => { s.comparison = v; })), operandEditor('Left side', s.value), operandEditor('Right side', s.alternateValue));
          }
          if (['Delay', 'Repeat', 'Log', 'ReportState'].includes(s.kind)) box.append(operandEditor({ Delay: 'Milliseconds (0–60000)', Repeat: 'Repeat count (1–1000)', Log: 'Message', ReportState: 'Reported value' }[s.kind], s.value));
          if (s.kind === 'ReportState') box.append(toolbar(input('State key', s.key, v => { s.key = v; }), input('Label', s.label, v => { s.label = v; }), input('Subject (optional)', s.subject, v => { s.subject = v; })));
          if (s.kind === 'AdapterCommand') {
            const adapter = adapters().find(a => a.id === s.adapterId);
            box.append(toolbar(select('Adapter', [{ value: emptyId, label: 'Choose adapter…' }, ...adapters().map(a => ({ value: a.id, label: a.name }))], s.adapterId, value => { s.adapterId = value; s.commandId = ''; s.arguments = {}; draw(); }),
              select('Command', [{ value: '', label: 'Choose command…' }, ...(adapter?.commands || []).map(c => ({ value: c.id, label: c.name }))], s.commandId, value => { s.commandId = value; s.arguments = {}; draw(); })));
            const command = adapter?.commands.find(c => c.id === s.commandId);
            for (const argument of command?.arguments || []) {
              s.arguments[argument.key] ||= operand(argument.defaultValue);
              box.append(operandEditor(`${argument.label} (${argument.kind})`, s.arguments[argument.key]));
            }
            box.append(toolbar(input('Result variable (optional)', s.resultName, v => { s.resultName = v; }), select('Result field', [{ value: '', label: 'Completion message' }, ...(command?.results || []).map(r => ({ value: r.key, label: r.label }))], s.adapterResultKey, value => {
              s.adapterResultKey = value; const result = command?.results.find(r => r.key === value); s.valueKind = result?.numericType || 'Int32'; s.valueType = result?.kind === 'Boolean' ? 'Boolean' : result && ['Integer', 'Number'].includes(result.kind) ? 'Number' : 'Text';
            })));
          }
          if (['If', 'Repeat'].includes(s.kind)) {
            box.append(h('h4', {}, s.kind === 'If' ? 'Then' : 'Repeat these steps'), renderSteps(s.steps, depth + 1), button('Add inside', () => { s.steps.push(step()); draw(); }, { disabled: depth >= 7 }));
            if (s.kind === 'If') box.append(h('h4', {}, 'Else'), renderSteps(s.elseSteps, depth + 1), button('Add else step', () => { s.elseSteps.push(step()); draw(); }, { disabled: depth >= 7 }));
          }
          list.append(box);
        });
        return list;
      }
      function parametersEditor() {
        const panel = card('Adjustable inputs');
        panel.append(h('p', { class: 'muted' }, 'Use a Parameter operand with the input key. Exact integer values are preserved as text.'));
        model.parameters.forEach((p, index) => {
          const row = h('div', { class: 'tool-card' }, toolbar(input('Key', p.key, v => { p.key = v; }), input('Label', p.label, v => { p.label = v; }), select('Input kind', ['Number', 'Boolean', 'Choice', 'Identifier'], p.kind, v => { p.kind = v; p.useSlider = false; if (v !== 'Choice') p.textChoices = false; if (v === 'Boolean') p.defaultValue = 'false'; draw(); }), button('Remove input', () => { model.parameters.splice(index, 1); draw(); })));
          if (p.kind === 'Choice') row.append(checkbox('Use text choice values', !!p.textChoices, v => { p.textChoices = v; if (v) p.minimum = p.maximum = p.step = ''; draw(); }));
          row.append(toolbar(p.textChoices ? null : select('Value type', kinds, p.valueKind, v => { p.valueKind = v; }), input('Default', p.defaultValue, v => { p.defaultValue = v; })));
          if (['Number', 'Choice'].includes(p.kind) && !p.textChoices) row.append(toolbar(input('Minimum', p.minimum, v => { p.minimum = v; }), input('Maximum', p.maximum, v => { p.maximum = v; }), input('Step', p.step, v => { p.step = v; })));
          if (p.kind === 'Number') row.append(checkbox('Display as slider', p.useSlider, v => { p.useSlider = v; }));
          if (p.kind === 'Choice') {
            p.choices.forEach((choice, i) => row.append(toolbar(input('Choice label', choice.label, v => { choice.label = v; }), input('Choice value', choice.value, v => { choice.value = v; }), button('Remove choice', () => { p.choices.splice(i, 1); draw(); }))));
            row.append(button('Add choice', () => { p.choices.push({ label: 'Choice', value: String(p.choices.length) }); draw(); }));
          }
          panel.append(row);
        });
        panel.append(button('+ Add input', () => { model.parameters.push({ key: `input${model.parameters.length + 1}`, label: 'Amount', kind: 'Number', valueKind: 'Int32', defaultValue: '100', minimum: '', maximum: '', step: '', useSlider: false, choices: [] }); draw(); }, { disabled: model.parameters.length >= 32 }));
        return panel;
      }
      function bindTemplate(template) {
        const bindings = {}, adapterBindings = {}, box = card('Bind template to this project');
        for (const f of template.definition.fields) {
          const matching = availableFields().filter(candidate => candidate.valueKind === f.valueKind && !!candidate.managed?.isBoolean === !!f.managed?.isBoolean);
          if (matching.some(candidate => candidate.id === f.id)) bindings[f.id] = f.id;
          box.append(select(`${f.name} (${f.valueKind})`, [{ value: '', label: 'Choose current value…' }, ...matching.map(candidate => ({ value: candidate.id, label: `${candidate.group}.${candidate.name}` }))], bindings[f.id] || '', value => { bindings[f.id] = value; }));
        }
        const used = new Set();
        function visit(steps) { for (const s of steps) { if (s.kind === 'AdapterCommand') used.add(s.adapterId); visit(s.steps); visit(s.elseSteps); } }
        visit(template.definition.onSteps); visit(template.definition.offSteps);
        for (const adapterId of used) box.append(select('Current adapter', [{ value: '', label: 'Choose adapter…' }, ...adapters().map(a => ({ value: a.id, label: a.name }))], '', value => { adapterBindings[adapterId] = value; }));
        box.append(button('Use these bindings', async () => {
          if (!mayReplace('composer', model)) return;
          const signature = authoringSignature('composer', model);
          const result = await rpc('maker.authoring.bindTemplate', { templateId: template.id, fields: bindings, adapters: adapterBindings });
          if (!u.current()) return;
          if (authoringSignature('composer', model) !== signature) { u.show('Your action changed while the template was loading. Apply the template again to replace those edits.'); return; }
          Object.assign(model, result, { controlId: null, tab: 'on' }); draw();
        }));
        content.append(box);
      }
      function builtIn(name) {
        if (!mayReplace('composer', model)) return;
        const def = definition(); def.fields = clone(availableFields().slice(0, 32)).map(({ group, ...f }) => f);
        const f = def.fields[0], make = (kind, value) => { const s = step(kind); s.fieldId = f?.id || emptyId; s.value.value = value; return s; };
        if (name === 'Conditional action') {
          const read = make('Read', '0'); read.resultName = 'current';
          const condition = step('If'); condition.value = { kind: 'Variable', value: 'current' }; condition.alternateValue = operand(f?.managed?.isBoolean ? 'false' : '50'); condition.comparison = f?.managed?.isBoolean ? 'Equal' : 'Less'; condition.valueType = f?.managed?.isBoolean ? 'Boolean' : 'Number'; condition.valueKind = f?.valueKind || 'Int32'; condition.steps = [make('Set', f?.managed?.isBoolean ? 'true' : '100')]; def.onSteps = [read, condition];
        } else if (name === 'Delayed sequence') { const delay = step('Delay'); delay.value.value = '1000'; def.onSteps = [make('Set', '100'), delay, make('Read', '0')]; }
        else if (name === 'On / Off toggle') { def.isToggle = true; def.onSteps = [make('Set', f?.managed?.isBoolean ? 'true' : '1')]; def.offSteps = [make('Set', f?.managed?.isBoolean ? 'false' : '0')]; }
        else if (name === 'Set multiple values') def.onSteps = def.fields.slice(0, 3).map(f => ({ ...make('Set', f.managed?.isBoolean ? 'true' : '100'), fieldId: f.id }));
        else def.onSteps = [make(name === 'Add resource' ? 'Add' : 'Set', name === 'Add resource' ? '10' : f?.managed?.isBoolean ? 'true' : '100')];
        model.definition = def; model.name = name; model.parameters = []; model.controlId = null; model.tab = 'on'; draw();
      }
      function draw() {
        if (!u.current()) return;
        persistDraft();
        content.replaceChildren();
        const saved = ctx.project().controls.filter(c => c.actionDefinition);
        content.append(toolbar(select('Open saved visual action', [{ value: '', label: 'New action' }, ...saved.map(c => ({ value: c.id, label: c.name }))], model.controlId || '', value => {
          if (!mayReplace('composer', model)) { draw(); return; }
          const control = saved.find(c => c.id === value);
          if (control) Object.assign(model, { name: control.name, definition: clone(control.actionDefinition), parameters: clone(control.parameters || []), timeoutSeconds: control.timeoutSeconds, controlId: control.id, tab: 'on' });
          else Object.assign(model, { name: 'New visual action', definition: definition(), parameters: [], timeoutSeconds: 30, controlId: null, tab: 'on' });
          model.baseline = authoringSignature('composer', model); draw();
        }), select('Start from template', [{ value: '', label: 'Choose template…' }, ...(model.context?.builtInTemplates || []).map(name => ({ value: `builtin:${name}`, label: name })), ...(model.context?.templates || []).map(t => ({ value: t.id, label: `Personal · ${t.name}` }))], '', value => {
          if (!value) return; if (value.startsWith('builtin:')) builtIn(value.slice(8)); else bindTemplate(model.context.templates.find(t => t.id === value));
        })));
        content.append(toolbar(input('Action name', model.name, v => { model.name = v; }), input('Deadline (seconds)', model.timeoutSeconds, v => { model.timeoutSeconds = Number(v); }, { type: 'number', min: 1, max: 3600 }), checkbox('Separate On / Off actions', model.definition.isToggle, v => { model.definition.isToggle = v; model.tab = 'on'; draw(); })));
        if (model.definition.customCode) content.append(h('p', { class: 'note' }, 'This control has customized C#. Generating again replaces its source with these visual steps.'));
        const fieldPanel = card('Values available to this action');
        fieldPanel.append(h('p', { class: 'muted' }, 'Select helper fields to embed as a snapshot. Later helper edits do not change this action.'));
        const fields = availableFields();
        if (!fields.length) fieldPanel.append(button('Open helper editor', () => ctx.activateTool('helpers')));
        for (const f of fields) fieldPanel.append(checkbox(`${f.group}.${f.name} · ${f.valueKind}`, model.definition.fields.some(item => item.id === f.id), value => {
          if (value && !model.definition.fields.some(item => item.id === f.id)) { const { group, ...item } = f; model.definition.fields.push(clone(item)); }
          else if (!value) model.definition.fields = model.definition.fields.filter(item => item.id !== f.id);
          draw();
        }));
        content.append(h('details', {}, h('summary', {}, `${model.definition.fields.length} bound helper values`), fieldPanel));
        content.append(h('details', {}, h('summary', {}, `${model.parameters.length} adjustable inputs`), parametersEditor()));
        if (model.definition.isToggle) content.append(toolbar(button('On action', () => { model.tab = 'on'; draw(); }, { class: model.tab === 'on' ? 'primary' : '' }), button('Off action', () => { model.tab = 'off'; draw(); }, { class: model.tab === 'off' ? 'primary' : '' })));
        const steps = model.tab === 'off' ? model.definition.offSteps : model.definition.onSteps;
        content.append(renderSteps(steps), button('+ Add step', () => { steps.push(step()); draw(); }));
        const preview = area('Generated C# preview', '', null, { readOnly: true, rows: 14 });
        content.append(toolbar(button('Preview C#', async () => { const control = await rpc('maker.authoring.generate', clone(collect())); if (u.current()) preview.querySelector('textarea').value = control.script + (control.disableScript ? '\n\n// OFF ACTION\n' + control.disableScript : ''); }),
          button('Generate and use action', async () => {
            const signature = authoringSignature('composer', model);
            const control = await rpc('maker.authoring.generate', clone(collect()));
            if (!u.current()) return;
            const diagnostics = [];
            let failed = false;
            for (const code of [control.script, ...(control.kind === 'ScriptToggle' ? [control.disableScript] : [])]) {
              const compiled = await rpc('maker.compile', { code });
              if (!u.current()) return;
              if (compiled?.success === false) { failed = true; diagnostics.push(...(compiled.diagnostics || [])); }
            }
            if (signature !== authoringSignature('composer', model)) { u.show('The action changed while generation was running. Generate again to use your latest edits.'); return; }
            if (await ctx.openDraft(control, ctx.project().controls.find(c => c.id === control.id) || null) === false) return;
            if (diagnostics.length) ctx.log(diagnostics.map(d => `${d.severity}: ${d.message} (${d.line},${d.column})`).join('\n'));
            u.show(failed ? 'Draft generated, but compilation failed. Review the output and compile the source before running.' : 'Draft generated and compiled. Save, test, and publish from the control editor.');
          }, { class: 'primary' }), button('Save personal template', async () => {
            const saved = await rpc('maker.authoring.saveTemplate', clone(collect())); if (!u.current()) return;
            model.context.templates.push(saved); u.show(`Saved template: ${saved.name}`); draw();
          })), preview);
      }
      draw();
      rpc('maker.authoring.context').then(context => { if (!u.current()) return; model.context = context; draw(); }).catch(error => u.show(error.message));
      return root;
    }, persistDraft: persistAll
  });

  tools.push({
    id: 'helpers', title: 'Custom helper recipes', kicker: 'ADVANCED / TYPED VALUES',
    description: 'Manually define memory values and recipes, then build a custom helper DLL.',
    render(ctx) {
      const u = ui(ctx), { h, root, input, select, checkbox, button, toolbar, card, rpc } = u;
      let model = models.helpers.get(u.projectId);
      if (!model) { model = recover('helpers', u.projectId, { helper: clone(ctx.project().helpers?.[0] || { id: id(), className: 'GameHelper', fields: [] }) }); models.helpers.set(u.projectId, model); }
      const persistDraft = watchDraft(u, 'helpers', model);
      const content = h('div'); root.append(content, u.message);
      let action = 'InspectAll', actionField = '', actionValue = '100', alternate = '0';
      function attachedSession() {
        const status = ctx.state.status;
        return status?.projectId === u.projectId && status.memory?.attached ? status.memory.sessionId : null;
      }
      function draw() {
        if (!u.current()) return;
        persistDraft();
        const helper = model.helper; content.replaceChildren();
        content.append(toolbar(select('Saved helper', [{ value: '', label: 'New helper' }, ...(ctx.project().helpers || []).map(item => ({ value: item.id, label: item.className }))], helper.id, value => {
          if (!mayReplace('helpers', model)) { draw(); return; }
          model.helper = clone(ctx.project().helpers.find(item => item.id === value) || { id: id(), className: 'GameHelper', fields: [] }); model.baseline = authoringSignature('helpers', model); draw();
        }), input('C# class name', helper.className, v => { helper.className = v; }, { maxLength: 64 }), button('+ New helper', () => { if (!mayReplace('helpers', model)) return; model.helper = { id: id(), className: 'GameHelper', fields: [] }; model.baseline = authoringSignature('helpers', model); draw(); })));
        for (const [index, f] of helper.fields.entries()) {
          const row = card(`${index + 1}. ${f.name}`);
          row.append(toolbar(input('Value name', f.name, v => { f.name = v; }, { maxLength: 64 }), select('Numeric type', kinds, f.valueKind, value => { f.valueKind = value; }), input('Minimum', f.minimum, v => { f.minimum = v; }), input('Maximum', f.maximum, v => { f.maximum = v; }), button('Remove', () => { helper.fields.splice(index, 1); draw(); })));
          if (f.managed) {
            row.querySelector('select').disabled = true;
            row.append(h('p', { class: 'muted mono' }, 'Managed field binding · ' + (f.managed.displayPath || f.managed.rootType || f.name)), h('p', { class: 'muted' }, 'This binding resolves afresh at execution. Use Game API discovery to choose a different managed field.'));
          } else {
            row.append(toolbar(select('Recipe', ['ModuleOffset', 'PointerChain', 'Pattern', 'PatternPointerChain'], f.recipe.kind, value => { f.recipe.kind = value; if (value !== 'PatternPointerChain') f.recipe.patternRelative32 = false; draw(); }), input('Module name', f.recipe.module, v => { f.recipe.module = v; }),
              button('Read current value', async () => {
                const sessionId = attachedSession(), before = JSON.stringify(f);
                if (!sessionId) throw new Error('Attach this project to check the recipe.');
                const current = () => u.current() && row.isConnected && model.helper === helper && before === JSON.stringify(f) && attachedSession() === sessionId;
                const resolved = await rpc('maker.memory.resolve', { sessionId, recipe: captureRecipe(f.recipe) });
                if (!current() || resolved.sessionId !== sessionId) return;
                const sample = await rpc('maker.memory.read', { sessionId, address: resolved.address, valueKind: f.valueKind });
                if (current() && sample.sessionId === sessionId) u.show(`${f.name} = ${sample.value} at ${sample.address}`);
              })));
            const offsets = toolbar();
            if (!f.recipe.kind.startsWith('Pattern')) offsets.append(input('Module offset (decimal or 0x)', String(f.recipe.offset || 0), v => { f.recipe.offset = v; }));
            if (f.recipe.kind.endsWith('PointerChain')) offsets.append(input('Pointer offsets, comma-separated', f.recipe.pointerOffsets.join(', '), v => { f.recipe.pointerOffsets = v.split(',').map(item => item.trim()).filter(Boolean); }));
            if (offsets.childElementCount) row.append(offsets);
            if (f.recipe.kind.startsWith('Pattern')) {
              const inputs = toolbar(input('Byte pattern', f.recipe.pattern, v => { f.recipe.pattern = v; }), input('Pattern result offset', String(f.recipe.patternOffset || 0), v => { f.recipe.patternOffset = v; }));
              if (f.recipe.kind === 'PatternPointerChain') inputs.append(checkbox('Signed relative32 displacement', f.recipe.patternRelative32, v => { f.recipe.patternRelative32 = v; }));
              row.append(inputs);
            }
            let address = '', enteredSession = null;
            row.append(h('details', {}, h('summary', {}, 'Use an address from the attached game'), toolbar(
              input('Live address', '', value => { address = value.trim(); enteredSession = attachedSession(); }, { placeholder: '0x…' }),
              button('Convert to module offset', async () => {
                if (!address || !enteredSession || enteredSession !== attachedSession()) throw new Error('Attach this project and enter an address from that session.');
                const submitted = address, sessionId = enteredSession, before = JSON.stringify(f);
                const result = await rpc('maker.memory.moduleRecipe', { address, sessionId, valueKind: f.valueKind });
                if (!u.current() || !row.isConnected || model.helper !== helper || before !== JSON.stringify(f) || submitted !== address || sessionId !== attachedSession() || result.sessionId !== sessionId) return;
                f.recipe = result.recipe;
                draw(); u.show(`${f.name} read ${result.value} at ${submitted}. Its recipe now uses ${f.recipe.module} + ${f.recipe.offset}.`);
              }))));
          }
          content.append(row);
        }
        const controls = ctx.project().controls.filter(c => !['Script', 'ScriptToggle'].includes(c.kind) && c.recipe.kind !== 'Absolute');
        function newField() {
          const names = new Set(helper.fields.map(f => f.name.toLowerCase()));
          let name = 'Value';
          for (let index = 2; names.has(name.toLowerCase()); index++) name = 'Value' + index;
          return { ...field(), name };
        }
        content.append(toolbar(button('+ Add value', () => { helper.fields.push(newField()); draw(); }, { disabled: helper.fields.length >= 32 }), select('Copy recipe from saved control', [{ value: '', label: 'Choose persistent control…' }, ...controls.map(c => ({ value: c.id, label: c.name }))], '', value => {
          const control = controls.find(c => c.id === value); if (!control || helper.fields.length >= 32) return;
          helper.fields.push({ ...newField(), valueKind: control.valueKind, recipe: clone(control.recipe) }); draw();
        })));
        function captureRecipe(raw) {
          const numeric = value => {
            const text = String(value).trim();
            if (!/^-?(?:0x[\da-f]+|\d+)$/i.test(text)) throw new Error('Offsets must be decimal or hexadecimal integers.');
            const n = text.startsWith('-') ? -BigInt(text.slice(1)) : BigInt(text);
            if (BigInt.asIntN(64, n) !== n) throw new Error('Offsets must fit in a signed 64-bit integer.');
            return n.toString();
          };
          const pattern = raw.kind.startsWith('Pattern');
          return { ...raw, offset: pattern ? '0' : numeric(raw.offset ?? 0),
            pointerOffsets: raw.kind.endsWith('PointerChain') ? (raw.pointerOffsets ?? []).map(numeric) : [],
            pattern: pattern ? raw.pattern : '', patternOffset: pattern ? numeric(raw.patternOffset ?? 0) : '0',
            patternRelative32: raw.kind === 'PatternPointerChain' && !!raw.patternRelative32 };
        }
        function capture() {
          const copy = clone(helper);
          for (const f of copy.fields) if (!f.managed) f.recipe = captureRecipe(f.recipe);
          return copy;
        }
        content.append(toolbar(button('Save helper', async () => { const signature = authoringSignature('helpers', model); await rpc('maker.authoring.helper.save', { helper: capture() }); if (u.current() && model.helper === helper) { model.baseline = signature; await ctx.refreshLibrary(); if (model.helper === helper) u.show('Helper saved.'); } }, { class: 'primary' }),
          button('Build helper DLL', async () => {
            if (model.activeBuild) return;
            const signature = authoringSignature('helpers', model);
            const snapshot = capture(), operationId = id();
            model.activeBuild = { helperId: helper.id, operationId };
            draw();
            try {
              const result = await rpc('maker.authoring.helper.build', { helper: snapshot, operationId });
              if (!u.current() || model.helper !== helper) return;
              model.baseline = signature;
              model.built = { helperId: helper.id, starter: result.starter, reference: result.reference };
              await ctx.refreshLibrary();
              if (u.current() && model.helper === helper) u.show('Compiled helper: ' + result.build.dllPath);
            } finally { model.activeBuild = null; if (u.current()) model.draw(); }
          }, { disabled: !!model.activeBuild }), button('Cancel build', async () => {
            const build = model.activeBuild;
            if (build?.helperId === helper.id) await rpc('maker.authoring.helper.cancel', { operationId: build.operationId });
          }, { disabled: model.activeBuild?.helperId !== helper.id })));
        if (model.built?.helperId === helper.id) {
          const built = model.built;
          content.append(card('Last compiled DLL', input('Script reference', `#r "${built.reference}"`, null, { readOnly: true, class: 'mono' }),
            button('Open linked starter', () => ctx.openDraft({ ...clone(built.starter), id: id() }, null))));
        }
        const actionPanel = card('Create a script from this helper', toolbar(select('Action', ['InspectAll', 'Read', 'Set', 'Add', 'Toggle', 'Freeze'], action, value => { action = value; }),
          select('Value', [{ value: '', label: 'All values (InspectAll)' }, ...helper.fields.map(f => ({ value: f.id, label: f.name }))], actionField, v => { actionField = v; }), input('Value', actionValue, v => { actionValue = v; }), input('Alternate value', alternate, v => { alternate = v; })),
          button('Create control draft', async () => { const control = await rpc('maker.authoring.helper.control', { helper: capture(), action, fieldId: actionField || null, value: actionValue, alternateValue: alternate }); if (u.current()) await ctx.openDraft(control, null); }));
        content.append(actionPanel);
      }
      model.draw = draw;
      draw(); return root;
    }, persistDraft: persistAll
  });

  tools.push({
    id: 'adapters', title: 'Adapter workspace', kicker: 'GAME INTEGRATION',
    description: 'Edit C# or C++ source, declare game commands, build adapters, and test the included examples.',
    render(ctx) {
      const u = ui(ctx), { h, root, input, select, checkbox, area, button, toolbar, card, rpc } = u;
      let model = models.adapters.get(u.projectId);
      if (!model) { model = recover('adapters', u.projectId, { adapter: clone(ctx.project().adapters?.[0] || null), file: 0, tab: 'source', output: [] }); models.adapters.set(u.projectId, model); }
      const selectedOwner = owner => owner?.projectId === u.projectId && owner.adapterId === model.adapter?.id;
      const persistDraft = watchDraft(u, 'adapters', model);
      const content = h('div'), output = h('div', { class: 'tool-result mono', style: 'max-height: 210px; overflow: auto; white-space: pre-wrap' });
      model.outputNode = output;
      root.append(content, output, u.message);
      let target = selectedOwner(ownedSample) ? 'sample' : 'project', collection = 'entities', offset = 0, hasMore = false;
      const entities = h('div');
      function paintOutput() {
        output.replaceChildren();
        for (const line of model.output) {
          const match = /^(?:Error|Warning): (.+?): .* \((\d+),(\d+)\)$/.exec(line) || /^(.+?)\((\d+),(\d+)\):/.exec(line);
          const index = match ? model.adapter?.sources.findIndex(file => file.name === match[1] || file.name.split(/[\\/]/).pop() === match[1].split(/[\\/]/).pop()) : -1;
          if (match && index >= 0) output.append(button(line, () => {
            model.file = index; model.tab = 'source'; draw();
            const editor = [...content.querySelectorAll('textarea')].find(node => node.parentElement.firstElementChild.textContent === 'Editable source');
            if (editor) {
              const lines = editor.value.split('\n'), lineNumber = Math.min(lines.length, Math.max(1, Number(match[2])));
              const position = lines.slice(0, lineNumber - 1).reduce((length, text) => length + text.length + 1, 0) + Math.min(lines[lineNumber - 1].length, Math.max(0, Number(match[3]) - 1));
              editor.focus(); editor.setSelectionRange(position, position);
            }
          }, { class: 'source-diagnostic', title: 'Open source location' }));
          else output.append(h('div', {}, line));
        }
        output.scrollTop = output.scrollHeight;
      }
      model.paintOutput = paintOutput;
      function showResult(result) {
        if (!u.current()) return;
        hasMore = !!result.hasMore; entities.replaceChildren();
        for (const command of result.commands || []) entities.append(card(command.name, h('p', {}, command.description || command.id)));
        for (const item of result.collections || []) entities.append(button(`Browse ${item.name}`, () => { collection = item.id; offset = 0; return inspect('$browse'); }));
        const values = Object.entries(result.values || {});
        if (values.length) entities.append(card('Returned values', ...values.map(([key, value]) => h('p', {}, h('b', {}, key + ': '), value))));
        for (const entity of result.entities || []) entities.append(card(`${entity.name} [${entity.id}]`, ...Object.entries(entity.values).map(([key, value]) => h('p', {}, h('b', {}, key + ': '), value))));
        u.show(`${result.message} · Page ${offset / 25 + 1}${hasMore ? ' · More available' : ''}`);
      }
      async function inspect(commandId) {
        if (!model.adapter) throw new Error('Create or select an adapter first.');
        const adapterId = model.adapter.id, selectedTarget = target, sample = ownedSample, selectedCollection = collection, selectedOffset = offset;
        if (target === 'sample' && !selectedOwner(sample)) throw new Error("Launch this adapter's owned sample first.");
        const result = await rpc('maker.adapter.inspect', { adapterId, commandId, sample: target === 'sample', arguments: commandId === '$browse' ? { collection, offset: String(offset), count: '25' } : null });
        if (!u.current() || model.adapter?.id !== adapterId || selectedTarget !== target || ownedSample !== sample || selectedCollection !== collection || selectedOffset !== offset) return;
        if (!result.success) throw new Error(result.message);
        if (sample && target === 'sample' && commandId === '$browse') {
          sample.entities = result.entities || [];
          draw();
        }
        showResult(result);
      }
      function sampleCommandForm(sample) {
        const command = sample.commands.find(item => item.id === sample.commandId) || sample.commands[0];
        if (!command) return card('Test a sample command', h('p', {}, 'This sample build declares no commands.'));
        const form = card('Test a sample command', select('Command from running sample', sample.commands.map(item => ({ value: item.id, label: item.name })), command.id, value => {
          sample.commandId = value; sample.values = null; draw();
        }), h('p', {}, command.description || command.id));
        const ids = h('datalist', { id: `sample-entities-${sample.sessionId}` }, ...sample.entities.map(entity => h('option', { value: entity.id, label: entity.name })));
        form.append(ids);
        const values = sample.values ||= Object.create(null);
        for (const arg of command.arguments) {
          const label = `${arg.label} (${arg.numericType || arg.kind})`;
          const choices = arg.kind === 'Choice' ? arg.choices : arg.kind === 'Boolean' ? ['false', 'true'] : null;
          let initial = arg.defaultValue;
          if (arg.kind === 'Boolean') initial = /^(1|true)$/i.test(initial) ? 'true' : 'false';
          values[arg.key] ??= initial || choices?.[0] || '';
          const changed = value => { values[arg.key] = value; };
          const editor = choices ? select(label, choices, values[arg.key], changed) : input(label, values[arg.key], changed);
          if (arg.kind === 'Text') editor.querySelector('input').setAttribute('list', ids.id);
          if (arg.minimum || arg.maximum) editor.append(h('small', {}, [arg.minimum && `Min ${arg.minimum}`, arg.maximum && `Max ${arg.maximum}`].filter(Boolean).join(' · ')));
          form.append(editor);
        }
        form.append(button('Run command on sample', async () => {
          if (sample.pending || ownedSample !== sample || !selectedOwner(sample)) return;
          sample.result = null;
          sample.pending = true;
          try {
            const result = await rpc('maker.adapter.runSampleCommand', { adapterId: model.adapter.id, sampleSessionId: sample.sessionId, commandId: command.id, arguments: { ...values } });
            sample.result = { name: command.name, ...result };
          } finally {
            sample.pending = false;
            if (u.current() && ownedSample === sample && selectedOwner(sample)) draw();
          }
        }, { disabled: !!sample.pending }));
        if (sample.result) {
          const result = sample.result;
          form.append(card(`${result.name} · ${result.success ? 'completed' : 'failed'}`, h('p', {}, result.message),
            ...Object.entries(result.values).map(([key, value]) => h('div', {}, `${key} = ${value}`))));
        }
        return form;
      }
      function argumentEditor(argument, items, index, result) {
        return h('div', { class: 'tool-card' }, toolbar(input('Key', argument.key, v => { argument.key = v; }), input('Label', argument.label, v => { argument.label = v; }), select('Kind', ['Integer', 'Number', 'Boolean', 'Text', 'Choice'], argument.kind, value => { argument.kind = value; argument.numericType = value === 'Integer' ? 'Int32' : value === 'Number' ? 'Float64' : null; draw(); }), button('Remove', () => { items.splice(index, 1); draw(); })),
          toolbar(select('Exact numeric type', [{ value: '', label: 'Not numeric' }, ...kinds], argument.numericType || '', v => { argument.numericType = v || null; }), input(result ? 'Example value (optional)' : 'Default', argument.defaultValue, v => { argument.defaultValue = v; }), input('Minimum', argument.minimum, v => { argument.minimum = v; }), input('Maximum', argument.maximum, v => { argument.maximum = v; })),
          argument.kind === 'Choice' ? input('Choices, one per comma', argument.choices.join(', '), v => { argument.choices = v.split(',').map(s => s.trim()).filter(Boolean); }) : null);
      }
      function commandEditor() {
        const panel = h('div');
        for (const [index, command] of model.adapter.commands.entries()) {
          const row = card(command.name || 'Command');
          row.append(toolbar(input('Command ID', command.id, v => { command.id = v; }), input('Name', command.name, v => { command.name = v; }), checkbox('Changes game state', command.mutates, v => { command.mutates = v; }), button('Remove command', () => { model.adapter.commands.splice(index, 1); draw(); })), input('Description', command.description, v => { command.description = v; }));
          for (const [name, result] of [['arguments', false], ['results', true]]) {
            row.append(h('h4', {}, result ? 'Returned fields' : 'Arguments'));
            command[name].forEach((argument, i) => row.append(argumentEditor(argument, command[name], i, result)));
            row.append(button(result ? '+ Add result' : '+ Add argument', () => { command[name].push({ key: `value${command[name].length + 1}`, label: 'Value', kind: 'Integer', numericType: 'Int32', defaultValue: result ? '' : '0', minimum: '', maximum: '', choices: [] }); draw(); }));
          }
          panel.append(row);
        }
        panel.append(button('+ Add command', () => { model.adapter.commands.push({ id: `action${model.adapter.commands.length + 1}`, name: 'New action', description: '', mutates: false, arguments: [], results: [] }); draw(); }));
        const advanced = h('details', {}, h('summary', {}, 'Advanced command JSON'));
        const json = area('Commands', model.commandJson ?? JSON.stringify(model.adapter.commands, null, 2), value => { model.commandJson = value; }, { rows: 18 });
        advanced.append(h('p', { class: 'muted' }, 'JSON edits are preserved locally. Apply JSON before saving or building the adapter to include them.'), json, button('Apply JSON', () => {
          const commands = JSON.parse(json.querySelector('textarea').value);
          if (!Array.isArray(commands) || commands.length > 128 || commands.some(command => !command || typeof command.id !== 'string' || typeof command.name !== 'string' || !Array.isArray(command.arguments) || !Array.isArray(command.results) || [...command.arguments, ...command.results].some(argument => !argument || typeof argument.key !== 'string' || !Array.isArray(argument.choices))))
            throw new Error('Use up to 128 command objects with IDs, names, argument/result arrays, and choice arrays.');
          model.adapter.commands = commands; model.commandJson = null; draw();
        }));
        panel.append(advanced); return panel;
      }
      async function save(build) {
        if (!model.adapter) return;
        const captured = clone(model.adapter), signature = JSON.stringify(model.adapter);
        const result = await rpc(build ? 'maker.adapter.build' : 'maker.adapter.save', { adapter: captured });
        if (!u.current()) return;
        await ctx.refreshLibrary();
        if (JSON.stringify(model.adapter) === signature) model.adapter = result.adapter;
        else u.show('The saved snapshot succeeded; newer edits remain in this workspace.');
        model.baseline = authoringSignature('adapters', { adapter: result.adapter, commandJson: null });
        draw(); u.show((build ? 'Adapter compiled and saved. Enable Load on next launch, save, then launch the game.' : 'Adapter saved.') +
          (model.commandJson != null ? ' Unapplied command JSON is still in this workspace; apply it to include those changes.' : ''));
      }
      function draw() {
        if (!u.current()) return;
        persistDraft();
        content.replaceChildren(); paintOutput();
        content.append(toolbar(select('Saved adapter', [{ value: '', label: 'Choose adapter…' }, ...(ctx.project().adapters || []).map(a => ({ value: a.id, label: a.name }))], model.adapter?.id || '', value => {
          if (!mayReplace('adapters', model)) { draw(); return; }
          const found = ctx.project().adapters.find(a => a.id === value); if (found) { model.adapter = clone(found); model.commandJson = null; model.file = 0; entities.replaceChildren(); model.baseline = authoringSignature('adapters', model); draw(); }
        }), ...[['CoreClr', '+ New .NET'], ['Native', '+ New C++'], ['UnityIl2Cpp', '+ New Unity IL2CPP']].map(([runtime, label]) => button(label, async () => {
          if (!mayReplace('adapters', model)) return;
          const signature = authoringSignature('adapters', model);
          const adapter = await rpc('maker.adapter.starter', { runtime }); if (!u.current()) return;
          if (authoringSignature('adapters', model) !== signature) { u.show('Your adapter changed while the starter was loading. Choose the starter again to replace those edits.'); return; }
          model.adapter = adapter; model.commandJson = null; model.file = 0; entities.replaceChildren(); model.baseline = ''; draw();
        }))));
        const adapter = model.adapter;
        if (!adapter) { content.append(h('p', { class: 'muted' }, 'Choose a starter to create an editable source project. CoreCLR uses a startup hook; C++ and IL2CPP need game-specific integration.')); return; }
        const sample = selectedOwner(ownedSample) ? ownedSample : null;
        const running = ownedSample?.projectId === u.projectId ? ownedSample : null;
        content.append(toolbar(input('Adapter name', adapter.name, v => { adapter.name = v; }), checkbox('Load on next launch', adapter.launchEnabled, value => { adapter.launchEnabled = value; }), h('span', { class: 'muted' }, adapter.runtime)));
        content.append(toolbar(...[['source', 'Source files'], ['commands', 'Command catalog'], ['live', 'Live catalog / entities']].map(([tab, label]) => button(label, () => { model.tab = tab; draw(); }, { class: model.tab === tab ? 'primary' : '' }))));
        if (model.tab === 'source') {
          const file = adapter.sources[model.file];
          const files = card('Source tree', ...adapter.sources.map((f, index) => button(f.name, () => { model.file = index; draw(); }, { class: model.file === index ? 'primary' : '' })));
          let name = '';
          files.append(input('Relative filename', '', v => { name = v; }, { placeholder: adapter.runtime === 'CoreClr' ? 'Feature.cs' : 'feature.cpp' }), button('Add file', () => {
            if (!name || /^(?:[a-z]:|[\\/])|(^|[\\/])\.\.([\\/]|$)/i.test(name) || adapter.sources.some(f => f.name.toLowerCase() === name.toLowerCase())) throw new Error('Use a unique relative filename within the source project.');
            adapter.sources.push({ name, content: '' }); model.file = adapter.sources.length - 1; draw();
          }));
          const source = file ? card(file.name, input('Rename file', file.name, value => { file.name = value; }), area('Editable source', file.content, value => { file.content = value; }, { rows: 25 }), button('Delete file', () => { adapter.sources.splice(model.file, 1); model.file = Math.max(0, model.file - 1); draw(); })) : card('Source', h('p', {}, 'Add a source file.'));
          content.append(h('div', { class: 'tool-grid' }, files, source));
        } else if (model.tab === 'commands') content.append(commandEditor());
        else {
          content.append(toolbar(select('Inspect target', [{ value: 'project', label: 'Attached project' }, { value: 'sample', label: 'Owned sample' }], target, value => { target = value; offset = 0; hasMore = false; entities.replaceChildren(); }), button('Describe connected adapter', () => inspect('$describe')), input('Collection', collection, value => { collection = value; offset = 0; }), button('Browse entities', () => { offset = 0; return inspect('$browse'); }), button('Previous page', () => { offset = Math.max(0, offset - 25); return inspect('$browse'); }), button('Next page', () => { if (hasMore) { offset += 25; return inspect('$browse'); } })), entities);
        }
        content.append(toolbar(button('Save adapter', () => save(false), { class: 'primary' }), button('Build adapter', () => save(true)), button('Cancel build', () => rpc('maker.adapter.cancel')), button('Export SDK project', async () => {
          const directory = await ctx.api.chooseFolder(); if (directory) u.show(await rpc('maker.adapter.export', { adapter: clone(adapter), directory }));
        })));
        content.append(card('Owned example game', h('p', { class: 'muted' }, 'Build a separate SDK example to test the dispatcher. Test sample actions adds 5 resources, spawns one entity, and moves the sample player; it does not target the attached game.'), toolbar(
          button('Build example game', async () => {
            const directory = await ctx.api.chooseFolder(); if (!directory) return;
            let unityEditor = null;
            if (adapter.runtime === 'UnityIl2Cpp') { unityEditor = await ctx.api.chooseFile({ title: 'Choose the licensed Unity Editor', extensions: ['exe'] }); if (!unityEditor) return; }
            if (!u.current() || model.adapter !== adapter) return;
            const snapshot = clone(adapter);
            builtSample = null; ownedSample = null; draw();
            const result = await rpc('maker.adapter.buildSample', { adapter: snapshot, directory, unityEditor });
            builtSample = { projectId: u.projectId, adapterId: snapshot.id }; ownedSample = null;
            if (u.current()) { draw(); if (selectedOwner(builtSample)) u.show(result); }
          }), button('Launch sample', async () => {
            const build = builtSample;
            if (!selectedOwner(build) || build.launching) return;
            build.launching = true; ownedSample = null; draw();
            try {
              const launched = await rpc('maker.adapter.launchSample', { adapter: clone(adapter) });
              ownedSample = { projectId: u.projectId, adapterId: adapter.id, adapterName: adapter.name, sessionId: launched.sampleSessionId, commands: launched.commands, entities: [] };
              if (u.current() && selectedOwner(ownedSample)) {
                entities.replaceChildren(); target = 'sample'; offset = 0; hasMore = false; u.show(launched);
              }
            } finally { build.launching = false; draw(); }
          }, { disabled: !selectedOwner(builtSample) || !!builtSample.launching }),
          button('Test sample actions', async () => {
            if (!sample || ownedSample !== sample || !selectedOwner(sample)) return;
            const result = await rpc('maker.adapter.testSample', { adapterId: adapter.id, sampleSessionId: sample.sessionId });
            if (u.current() && ownedSample === sample && selectedOwner(sample)) { model.tab = 'live'; target = 'sample'; draw(); showResult(result); }
          }, { disabled: !sample }), button(running && !sample ? 'Stop sample for ' + running.adapterName : 'Stop sample', async () => {
            if (!running || ownedSample !== running) return;
            const result = await rpc('maker.adapter.stopSample', { adapterId: running.adapterId, sampleSessionId: running.sessionId });
            if (ownedSample === running) ownedSample = null;
            if (u.current()) { entities.replaceChildren(); draw(); u.show(result); }
          }, { disabled: !running }))));
        if (sample) content.append(sampleCommandForm(sample));
      }
      draw(); return root;
    },
    persistDraft: persistAll,
    onEvent(event, ctx) {
      if (event.name !== 'maker.authoring.log') return;
      const model = models.adapters.get(event.data?.projectId);
      if (!model) return;
      model.output.push(event.data.message); if (model.output.length > 500) model.output.shift();
      if (model.outputNode?.isConnected) model.paintOutput?.();
    }
  });

  tools.push({
    id: 'unity', title: 'Unity & debug setup', kicker: 'RUNTIME SETUP',
    description: 'Configure source paths and the debugging backend, or prepare a compatible Unity Mono game.',
    render(ctx) {
      const u = ui(ctx), { h, root, input, select, checkbox, button, toolbar, card, rpc } = u;
      const profile = ctx.project(); let sourceRoot = profile.sourceRoot || '', backend = profile.backend || 'Auto', monoEndpoint = profile.monoEndpoint || '127.0.0.1:10000', port = 10000, waitForDebugger = false;
      const source = input('Original source root', sourceRoot, value => { sourceRoot = value; });
      const backendField = select('Backend', ['Auto', 'Clr', 'Mono'], backend, value => { backend = value; });
      const endpointField = input('Mono endpoint', monoEndpoint, value => { monoEndpoint = value; });
      async function updateSettings(action) {
        save.disabled = true; prepare.disabled = true;
        try {
          const message = await action();
          if (!u.current()) return;
          await ctx.refreshLibrary();
          if (!u.current()) return;
          const saved = ctx.project();
          backend = saved.backend; monoEndpoint = saved.monoEndpoint;
          backendField.querySelector('select').value = backend;
          endpointField.querySelector('input').value = monoEndpoint;
          u.show(message);
        } finally { save.disabled = false; prepare.disabled = false; }
      }
      const save = button('Save debugger settings', () => updateSettings(async () => {
        await rpc('maker.authoring.debugSettings', { sourceRoot, backend, monoEndpoint });
        return 'Debugger settings saved.';
      }), { class: 'primary' });
      const prepare = button('Prepare Unity debugging', () => updateSettings(() => rpc('maker.authoring.unity.prepare', { port, waitForDebugger })));
      root.append(card('Debugger configuration', toolbar(source, button('Browse source folder', async () => { const path = await ctx.api.chooseFolder(); if (path) { sourceRoot = path; source.querySelector('input').value = path; } })),
        toolbar(backendField, endpointField), save));
      root.append(card('Unity Mono preparation', h('p', { class: 'muted' }, 'Inspect compatibility first. Preparation adds the packaged UnityDoorstop component, notices, and local debugger configuration beside a stopped game. Existing loader files are preserved. Restore removes unchanged files made by this setup.'),
        toolbar(input('Local port', port, value => { port = Number(value); }, { type: 'number', min: 1025, max: 65535 }), checkbox('Wait for debugger before game scripts', waitForDebugger, value => { waitForDebugger = value; })),
        toolbar(button('Inspect Unity installation', async () => {
          const info = await rpc('maker.authoring.unity.inspect'); u.show(`Unity ${info.unityVersion || 'unknown'} · ${info.architecture || 'unknown'}\n${info.message}\n${info.isPrepared ? 'Already prepared.' : info.canPrepare ? 'Compatible with preparation.' : 'Preparation unavailable for this installation.'}`);
        }), prepare, button('Restore Unity installation', async () => { u.show(await rpc('maker.authoring.unity.restore')); }))));
      root.append(u.message); return root;
    }
  });
})();
