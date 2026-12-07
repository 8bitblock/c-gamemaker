'use strict';
(() => {
  const size = bytes => bytes < 1024 ? `${bytes} B` : bytes < 1048576 ? `${(bytes / 1024).toFixed(1)} KB` : `${(bytes / 1048576).toFixed(1)} MB`;
  const fileRevision = (ctx, projectId) => ctx.state.fileRevisions?.get(projectId) || 0;
  function queueFileWrite(ctx, projectId, run) {
    const queues = ctx.state.fileWriteQueues ||= new Map(), revisions = ctx.state.fileRevisions ||= new Map();
    const changed = () => revisions.set(projectId, fileRevision(ctx, projectId) + 1);
    changed();
    const pending = (queues.get(projectId) || Promise.resolve()).catch(() => {}).then(run).finally(changed);
    queues.set(projectId, pending); (ctx.state.pendingFileWrites ||= new Set()).add(pending);
    const complete = () => { ctx.state.pendingFileWrites.delete(pending); if (queues.get(projectId) === pending) queues.delete(projectId); };
    void pending.then(complete, complete);
    return pending;
  }
  function fileRow(ctx, profile, file, changed, status) {
    const h = ctx.el;
    const check = h('input', { type: 'checkbox', checked: !!file.includeInNextBuild && !file.builderOnly, disabled: !!file.builderOnly });
    check.setAttribute('aria-label', `Include ${file.relativePath} in next build`);
    check.dataset.builderOnly = String(!!file.builderOnly);
    check.onchange = async () => {
      if (!check.isConnected || check.closest('[hidden]') || (ctx.project()?.id !== profile.id && !check.closest('[data-build-files]')) || ctx.state.portableBuilding) return;
      const included = check.checked; check.disabled = true; check.dataset.fileWritePending = 'true';
      try {
        await queueFileWrite(ctx, profile.id, async () => {
          const updated = await ctx.call('maker.files.include', { projectId: profile.id, fileId: file.id, included });
          const saved = updated.files?.find(item => item.id === file.id);
          const current = ctx.state.library.profiles.find(item => item.id === profile.id)?.files?.find(item => item.id === file.id);
          if (current && saved) current.includeInNextBuild = saved.includeInNextBuild;
          file.includeInNextBuild = saved?.includeInNextBuild ?? included;
        });
        changed?.();
        status.textContent = included ? `${file.relativePath} selected for the next build.` : `${file.relativePath} kept in Maker and excluded from the next build.`;
      } catch (error) { check.checked = !included; status.textContent = error.message; }
      finally { delete check.dataset.fileWritePending; check.disabled = !!file.builderOnly || ctx.state.portableBuilding === true; }
    };
    const uses = (profile.controls || []).filter(control => [control.script, control.disableScript].some(code => code && [file.relativePath, ...(file.referenceAliases || [])].some(alias => code.includes(alias) || code.includes(alias.replaceAll('\\', '/'))))).map(control => control.name);
    return h('tr', {}, h('td', {}, check), h('td', {}, h('b', {}, file.relativePath), h('div', { class: 'muted' }, file.builderOnly ? 'Builder only · source / symbols / documentation' : file.relativePath.split('.').pop().toUpperCase())), h('td', {}, size(file.size)), h('td', {}, uses.length ? uses.join(', ') : file.builderOnly ? 'Retained with build history' : 'Optional or indirect dependency'));
  }
  (window.makerTools ||= []).push({
    id: 'files', title: 'Project files', kicker: 'BUILD / PROJECT FILES',
    description: 'Keep files in Maker and choose which runtime files travel with the next trainer build.',
    render(ctx) {
      const h = ctx.el, projectId = ctx.project().id, root = h('section', { class: 'tool-panel' });
      const status = h('pre', { class: 'tool-result', role: 'status' }), body = h('tbody');
      const name = h('input', { placeholder: 'Optional relative name, e.g. data/settings.json' });
      const builderOnly = h('input', { type: 'checkbox' });
      const current = () => root.isConnected && !root.closest('[hidden]') && ctx.project()?.id === projectId;
      let loadRevision = 0;
      function renderFiles(profile) {
        if (!current()) return;
        const files = profile.files || [];
        body.replaceChildren(...files.map(file => fileRow(ctx, profile, file, null, status)));
        if (!files.length) body.append(h('tr', {}, h('td', { colSpan: 4 }, 'No files yet. Import supporting files or generate a helper DLL.')));
      }
      async function load() {
        const request = ++loadRevision;
        await (ctx.state.fileWriteQueues?.get(projectId) || Promise.resolve()).catch(() => {});
        if (!current() || request !== loadRevision) return;
        const revision = fileRevision(ctx, projectId);
        const files = await ctx.call('maker.files.list', { projectId });
        if (!current() || request !== loadRevision || revision !== fileRevision(ctx, projectId)) return;
        const profile = ctx.state.library.profiles.find(item => item.id === projectId);
        if (!profile) return;
        profile.files = files;
        renderFiles(profile);
      }
      const add = h('button', { class: 'primary', onclick: async () => {
        if (!current() || ctx.state.busy) return;
        add.disabled = true;
        try {
          const relativePath = name.value.trim() || null, keepInBuilder = builderOnly.checked;
          const path = await ctx.api.chooseFile({ title: 'Import a project file' }); if (!path || !current() || ctx.state.busy) return;
          await queueFileWrite(ctx, projectId, async () => {
            const updated = await ctx.call('maker.files.import', { projectId, path, relativePath, builderOnly: keepInBuilder });
            const expectedPath = (relativePath || path.split(/[\\/]/).pop()).replaceAll('\\', '/').toLowerCase();
            const imported = updated.files?.find(file => file.relativePath.replaceAll('\\', '/').toLowerCase() === expectedPath);
            const profile = ctx.state.library.profiles.find(item => item.id === projectId);
            if (!profile || !imported) return;
            const index = (profile.files ||= []).findIndex(file => file.id === imported.id);
            if (index < 0) profile.files.push(imported); else profile.files[index] = imported;
            renderFiles(profile);
          });
          if (!current()) return;
          name.value = '';
          status.textContent = 'A copy is stored in Maker. The original file is no longer needed by the project.';
        } catch (error) { status.textContent = error.message; }
        finally { add.disabled = false; }
      } }, 'Import file');
      root.append(h('div', { class: 'tool-card' }, h('h3', {}, 'Files for this game'), h('p', { class: 'muted' }, 'Unchecked files stay saved here. Builds report any required file that is missing or unchecked. Use AssetPath("relative/name") in scripts to read bundled data.'),
        h('div', { class: 'tool-grid' }, h('label', {}, 'Name inside the project', name), h('label', { class: 'checkbox-label' }, builderOnly, 'Keep in builder only')),
        h('div', { class: 'tool-toolbar' }, add, h('button', { onclick: () => load().catch(error => { status.textContent = error.message; }) }, 'Refresh')),
        h('table', { class: 'tool-table' }, h('thead', {}, h('tr', {}, ...['Include', 'File', 'Size', 'Used by'].map(label => h('th', {}, label)))), body)), status);
      void load().catch(error => { status.textContent = error.message; });
      return root;
    }
  }, {
    id: 'portable', title: 'Build trainer EXE', kicker: 'BUILD / PORTABLE TRAINER',
    description: 'Bundle selected saved games into one EXE. Keep source files and matching PDBs in Maker.',
    render(ctx) {
      const h = ctx.el, projectId = ctx.project().id, root = h('section', { class: 'tool-panel' }), games = h('div');
      const status = h('pre', { class: 'tool-result', role: 'status' }); status.dataset.buildProgress = 'false';
      root.dataset.buildFiles = 'true';
      const output = h('input', { readOnly: true, placeholder: 'Choose the output EXE' });
      let settings, loading = true, picking = false, running = false, preparing = false, cancelled = false, dispatched = false, cancellationRequest;
      const current = () => root.isConnected && !root.closest('[hidden]') && ctx.project()?.id === projectId;
      const selected = new Set();
      function request() {
        return { ...settings, projectIds: [...selected], outputPath: output.value,
          selectedFileIds: Object.fromEntries([...selected].map(id => [id, (ctx.state.library.profiles.find(profile => profile.id === id)?.files || []).filter(file => file.includeInNextBuild && !file.builderOnly).map(file => file.id)])) };
      }
      function save() {
        if (!settings) return Promise.resolve();
        const value = request();
        const pending = (ctx.state.portableSettingsWrite || Promise.resolve()).catch(() => {}).then(async () => { settings = await ctx.call('maker.build.saveSettings', value); return settings; });
        ctx.state.portableSettingsWrite = pending;
        return pending;
      }
      function updateButtons() {
        root.querySelectorAll('input,button').forEach(node => { node.disabled = loading || picking || running || preparing || node.dataset.builderOnly === 'true' || node.dataset.fileWritePending === 'true'; });
        cancel.disabled = !running || cancelled;
      }
      function setRunning(value) { running = value; status.dataset.buildProgress = String(value); ctx.state.portableBuilding = value; ctx.state.busy = value; updateButtons(); }
      const browse = h('button', { onclick: async () => {
        if (!current() || picking || loading || preparing || running || ctx.state.busy) return;
        picking = true; updateButtons();
        try {
          const path = await ctx.api.saveFile({ title: 'Build trainer EXE', defaultPath: output.value || 'My Trainers.exe', extensions: ['exe'] });
          if (path && current() && !ctx.state.busy) { output.value = path; await save(); }
        } catch (error) { if (current()) status.textContent = error.message; }
        finally { picking = false; updateButtons(); }
      } }, 'Choose output');
      async function execute(create) {
        if (!current() || !settings || loading || picking || running || preparing || ctx.state.busy) return;
        preparing = true; updateButtons();
        try { if (!(await ctx.prepareLeave()) || !current() || ctx.state.busy) return; }
        catch (error) { status.textContent = error.message; return; }
        finally { preparing = false; updateButtons(); }
        cancelled = false; dispatched = false; cancellationRequest = null;
        setRunning(true);
        try {
          await Promise.all([...(ctx.state.pendingFileWrites || [])]);
          await save();
          if (cancelled) { status.textContent = 'Build cancelled before packaging started.'; return; }
          const buildRequest = request();
          status.textContent = 'Checking saved projects and selected files…';
          dispatched = true;
          if (!create) {
            const errors = await ctx.call('maker.build.validate', buildRequest);
            status.textContent = errors.length ? errors.join('\n') : 'Ready to build. Selected scripts compile and their required files are included.';
          } else {
            const result = await ctx.call('maker.build.create', buildRequest);
            status.textContent = `Built: ${result.exePath}\nBuild: ${result.buildId}\nSource and PDBs: ${result.symbolsDirectory}${result.diagnostics?.length ? '\n' + result.diagnostics.join('\n') : ''}\nDistribute the EXE. Its runtime cache is created automatically.`;
            ctx.log(`Trainer EXE built: ${result.exePath}`, 'ok');
          }
        } catch (error) { status.textContent = error.message; }
        finally { status.dataset.buildProgress = 'false'; await cancellationRequest; setRunning(false); }
      }
      const cancel = h('button', { disabled: true, onclick: () => {
        if (!running || cancelled) return;
        cancelled = true; updateButtons(); status.textContent = 'Cancelling build…';
        if (dispatched) cancellationRequest = ctx.call('maker.build.cancel').catch(error => { status.textContent = error.message; });
      } }, 'Cancel build');
      root.append(h('div', { class: 'tool-card' }, h('h3', {}, 'Choose games and files'), h('p', { class: 'muted' }, 'Builds use saved controls. Archived games are excluded. Game installations stay on your computer; the trainer carries its own runtime and selected supporting files.'), games),
        h('div', { class: 'tool-card' }, h('label', {}, 'Output executable', output), h('div', { class: 'tool-toolbar' }, browse, h('button', { onclick: () => execute(false) }, 'Validate build'), h('button', { class: 'primary', onclick: () => execute(true) }, 'Build EXE'), cancel)), status);
      updateButtons(); status.textContent = 'Loading saved build selections…';
      void (async () => {
        await (ctx.state.portableSettingsWrite || Promise.resolve()).catch(() => {});
        if (!current()) return;
        settings = await ctx.call('maker.build.settings');
        if (!current()) return;
        output.value = settings.outputPath || '';
        const profiles = ctx.state.library.profiles.filter(profile => !profile.archived);
        for (const id of settings.projectIds || []) if (profiles.some(profile => profile.id === id)) selected.add(id);
        for (const profile of profiles) {
          const check = h('input', { type: 'checkbox', checked: selected.has(profile.id) });
          check.setAttribute('aria-label', `Include ${profile.displayName}`);
          check.onchange = () => { if (!current() || running || preparing || picking) return; if (check.checked) selected.add(profile.id); else selected.delete(profile.id); void save().catch(error => { if (current()) status.textContent = error.message; }); };
          const rows = (profile.files || []).map(file => fileRow(ctx, profile, file, null, status));
          games.append(h('section', { class: 'tool-card' }, h('label', { class: 'checkbox-label' }, check, `${profile.displayName} · ${profile.controls.length} controls`), ...(rows.length ? [h('details', {}, h('summary', {}, `${rows.length} project files`), h('table', { class: 'tool-table' }, h('tbody', {}, ...rows)))] : [])));
        }
        if (!profiles.length) games.append(h('p', {}, 'Add or restore a game before building.'));
        loading = false; updateButtons(); status.textContent = '';
      })().catch(error => { status.textContent = error.message; });
      return root;
    },
    onEvent(event) { if (event.name === 'maker.build.progress') for (const node of document.querySelectorAll('[data-build-progress="true"]')) node.textContent = event.data.message || event.data.phase; }
  });
})();
