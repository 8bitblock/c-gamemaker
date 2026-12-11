'use strict';
(() => {
  const size = bytes => bytes < 1024 ? `${bytes} B` : bytes < 1048576 ? `${(bytes / 1024).toFixed(1)} KB` : `${(bytes / 1048576).toFixed(1)} MB`;
  const formatElapsed = ms => {
    const secs = Math.max(0, Math.floor((ms || 0) / 1000));
    const mins = Math.floor(secs / 60);
    return `${String(mins).padStart(2, '0')}:${String(secs % 60).padStart(2, '0')}`;
  };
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

  /**
   * Reusable real-time progress bar component for Gradle compile tasks and mod/EXE bundling.
   */
  function createRealtimeProgressBar(h, { id, label }) {
    const titleEl = h('strong', { class: 'rt-progress-title' }, label);
    const taskBadge = h('span', { class: 'rt-progress-task mono' }, 'Idle');
    const percentEl = h('span', { class: 'rt-progress-pct mono' }, '0%');
    const timeEl = h('span', { class: 'rt-progress-time muted mono' }, '00:00');
    const fillEl = h('div', { class: 'rt-progress-fill' });
    fillEl.style.width = '0%';
    const trackEl = h('div', {
      class: 'rt-progress-track',
      role: 'progressbar',
      'aria-label': label,
      'aria-valuemin': '0',
      'aria-valuemax': '100',
      'aria-valuenow': '0'
    }, fillEl);
    const msgEl = h('div', { class: 'rt-progress-msg muted', role: 'status' }, 'Ready to compile and bundle.');
    const stagesEl = h('div', { class: 'rt-progress-stages' });
    const logEl = h('pre', { class: 'rt-progress-log mono' });
    logEl.hidden = true;

    const root = h('div', { class: 'rt-progress-card', 'data-testid': id },
      h('div', { class: 'rt-progress-head' },
        h('div', { class: 'rt-progress-head-left' }, titleEl, taskBadge),
        h('div', { class: 'rt-progress-head-right' }, timeEl, percentEl)
      ),
      trackEl,
      msgEl,
      stagesEl,
      logEl
    );

    const logLines = [];
    let tickTimer = null;
    let startedAt = 0;

    function stopTicker() {
      if (tickTimer !== null) {
        clearInterval(tickTimer);
        tickTimer = null;
      }
    }

    function reset(stageLabels = []) {
      stopTicker();
      logLines.length = 0;
      logEl.textContent = '';
      logEl.hidden = true;
      root.classList.remove('is-running', 'is-done', 'is-cancelled', 'is-error');
      fillEl.style.width = '0%';
      trackEl.setAttribute('aria-valuenow', '0');
      percentEl.textContent = '0%';
      taskBadge.textContent = 'Starting…';
      timeEl.textContent = '00:00';
      msgEl.textContent = 'Preparing build tasks…';
      stagesEl.replaceChildren(...stageLabels.map((name, i) =>
        h('span', { class: 'rt-stage-chip', 'data-stage-index': String(i + 1) }, name)
      ));
      startedAt = Date.now();
      root.classList.add('is-running');
      tickTimer = setInterval(() => {
        timeEl.textContent = formatElapsed(Date.now() - startedAt);
      }, 250);
    }

    function update(payload) {
      if (!payload) return;
      const pct = Math.max(0, Math.min(100, Math.round(Number(payload.percent) || 0)));
      fillEl.style.width = `${pct}%`;
      trackEl.setAttribute('aria-valuenow', String(pct));
      percentEl.textContent = `${pct}%`;
      taskBadge.textContent = payload.task || payload.phase || 'Running';
      msgEl.textContent = payload.message || payload.phase || '';
      if (typeof payload.elapsedMs === 'number') {
        const etaSuffix = payload.etaMs > 0 && payload.status === 'running' ? ` · ETA ~${Math.max(1, Math.ceil(payload.etaMs / 1000))}s` : '';
        timeEl.textContent = `${formatElapsed(payload.elapsedMs)}${etaSuffix}`;
      }
      if (payload.logLine) {
        logLines.push(payload.logLine);
        if (logLines.length > 14) logLines.shift();
        logEl.hidden = false;
        logEl.textContent = logLines.join('\n');
        logEl.scrollTop = logEl.scrollHeight;
      }
      const stepIdx = Number(payload.stepIndex) || 0;
      for (const chip of stagesEl.querySelectorAll('.rt-stage-chip')) {
        const idx = Number(chip.dataset.stageIndex) || 0;
        chip.classList.toggle('done', idx < stepIdx || (payload.status === 'completed' && idx <= stepIdx));
        chip.classList.toggle('active', idx === stepIdx && payload.status === 'running');
      }
      if (payload.status === 'completed') {
        stopTicker();
        root.classList.remove('is-running', 'is-cancelled', 'is-error');
        root.classList.add('is-done');
        taskBadge.textContent = 'Completed';
      } else if (payload.status === 'cancelled') {
        stopTicker();
        root.classList.remove('is-running', 'is-done', 'is-error');
        root.classList.add('is-cancelled');
        taskBadge.textContent = 'Cancelled';
      } else if (payload.status === 'failed') {
        stopTicker();
        root.classList.remove('is-running', 'is-done', 'is-cancelled');
        root.classList.add('is-error');
        taskBadge.textContent = 'Failed';
      }
    }

    function fail(message) {
      update({ status: 'failed', message, task: 'Failed', logLine: `ERROR: ${message}` });
    }

    return { root, reset, update, fail, stopTicker };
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

  // Track active real-time progress listeners for Gradle & Portable EXE
  const activeGradleBars = new Set();
  const activePortableBars = new Set();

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
    id: 'portable', title: 'Build & mod bundler', kicker: 'BUILD / GRADLE, MOD BUNDLING & UPDATE-PROOF EXE',
    description: 'Track long Gradle compile and mod bundling tasks in real time, and export update-proof portable trainers that auto-rebind when games patch.',
    render(ctx) {
      const h = ctx.el, projectId = ctx.project().id, root = h('section', { class: 'tool-panel' }), games = h('div');
      const status = h('pre', { class: 'tool-result', role: 'status' }); status.dataset.buildProgress = 'false';
      root.dataset.buildFiles = 'true';

      // ==================== 1. GRADLE COMPILE & MOD BUNDLING CARD ====================
      const modProjectSelect = h('select', { 'aria-label': 'Gradle or mod project' });
      const modTaskSelect = h('select', { 'aria-label': 'Gradle compile or bundle task' });
      const modMetaText = h('p', { class: 'muted' }, 'Loading workspace Gradle and mod projects…');
      const gradleProgress = createRealtimeProgressBar(h, {
        id: 'gradle-progress-bar',
        label: 'Gradle compile & mod bundling'
      });
      let modProjects = [];
      let gradleRunning = false;
      let currentGradleJobId = null;

      const gradleHandler = payload => {
        if (!root.isConnected) { activeGradleBars.delete(gradleHandler); return; }
        if (currentGradleJobId && payload.jobId && payload.jobId !== currentGradleJobId) return;
        gradleProgress.update(payload);
      };
      activeGradleBars.add(gradleHandler);

      const populateModTasks = () => {
        const proj = modProjects.find(p => p.id === modProjectSelect.value) || modProjects[0];
        if (!proj) return;
        modTaskSelect.replaceChildren(...proj.tasks.map(t => h('option', { value: t.id }, t.label)));
        modMetaText.textContent = `${proj.targetGame} · ${proj.buildFile} · v${proj.version}`;
      };
      modProjectSelect.onchange = populateModTasks;

      const runGradleBtn = h('button', {
        class: 'primary',
        onclick: async () => {
          if (gradleRunning) return;
          const proj = modProjects.find(p => p.id === modProjectSelect.value) || modProjects[0];
          if (!proj) return;
          gradleRunning = true;
          runGradleBtn.disabled = true;
          cancelGradleBtn.disabled = false;
          currentGradleJobId = crypto.randomUUID ? crypto.randomUUID() : String(Date.now());
          const stageNames = proj.kind === 'lua-mod'
            ? ['Metadata', 'Validate Lua', 'Bundle ZIP', 'Verify']
            : modTaskSelect.value.includes('clean')
              ? ['Clean', 'Configure', 'Compile', 'Client', 'Resources', 'Remap JAR', 'Bundle']
              : ['Configure', 'Compile', 'Client', 'Resources', 'Remap JAR', 'Bundle'];
          gradleProgress.reset(stageNames);
          try {
            const result = await ctx.call('maker.gradle.build', {
              modProjectId: proj.id,
              task: modTaskSelect.value,
              jobId: currentGradleJobId
            });
            if (result?.cancelled) {
              ctx.log(`Gradle task cancelled for ${proj.name}.`, 'info');
            } else {
              ctx.log(`Gradle bundle ready: ${result.artifactPath}`, 'ok');
              if (result?.downloadUrl) {
                gradleDownloadSlot.replaceChildren(
                  h('a', {
                    class: 'artifact-download-link',
                    href: result.downloadUrl,
                    download: result.downloadFileName || 'gradle-build-manifest.json',
                    'data-testid': 'gradle-download-link'
                  }, `⬇ Download ${result.downloadFileName || 'build manifest'}`)
                );
              }
            }
          } catch (error) {
            gradleProgress.fail(error.message);
          } finally {
            gradleRunning = false;
            runGradleBtn.disabled = false;
            cancelGradleBtn.disabled = true;
          }
        }
      }, 'Run Gradle build & bundle');

      const gradleDownloadSlot = h('div', { class: 'rt-download-slot' });

      const cancelGradleBtn = h('button', {
        disabled: true,
        onclick: () => {
          if (!gradleRunning) return;
          cancelGradleBtn.disabled = true;
          void ctx.call('maker.gradle.cancel', { jobId: currentGradleJobId }).catch(() => {});
        }
      }, 'Cancel task');

      const gradleCard = h('div', { class: 'tool-card' },
        h('h3', {}, 'Gradle compile & mod bundling'),
        modMetaText,
        h('div', { class: 'tool-grid' },
          h('label', {}, 'Mod project', modProjectSelect),
          h('label', {}, 'Gradle / bundle task', modTaskSelect)
        ),
        h('div', { class: 'tool-toolbar' }, runGradleBtn, cancelGradleBtn),
        gradleProgress.root,
        gradleDownloadSlot
      );

      void ctx.call('maker.gradle.projects', {}, { quiet: true }).then(res => {
        modProjects = res?.projects || [];
        modProjectSelect.replaceChildren(...modProjects.map(p => h('option', { value: p.id }, p.name)));
        populateModTasks();
      }).catch(error => { modMetaText.textContent = error.message; });

      // ==================== 2. UPDATE-PROOF PORTABLE TRAINER EXE ====================
      const output = h('input', { readOnly: true, placeholder: 'Choose the output EXE' });
      const autoRebindCheck = h('input', { type: 'checkbox', checked: true });
      const policySelect = h('select', { 'aria-label': 'Game update helper policy' },
        h('option', { value: 'auto-rebind' }, 'Auto-rebind on game update (Recommended — zero re-export)'),
        h('option', { value: 'hybrid-cache' }, 'Hybrid cache + automatic live rebind'),
        h('option', { value: 'strict-pinned' }, 'Strict pinned build hash (re-export after updates)')
      );
      const portableProgress = createRealtimeProgressBar(h, {
        id: 'portable-progress-bar',
        label: 'Portable Trainer EXE bundling'
      });

      let settings, loading = true, picking = false, running = false, preparing = false, cancelled = false, dispatched = false, cancellationRequest;
      let currentPortableJobId = null;
      const current = () => root.isConnected && !root.closest('[hidden]') && ctx.project()?.id === projectId;
      const selected = new Set();

      const portableHandler = payload => {
        if (!root.isConnected) { activePortableBars.delete(portableHandler); return; }
        if (currentPortableJobId && payload.jobId && payload.jobId !== currentPortableJobId) return;
        portableProgress.update(payload);
        if (status.dataset.buildProgress === 'true') {
          status.textContent = `${payload.percent ?? 0}% · ${payload.message || payload.phase}`;
        }
      };
      activePortableBars.add(portableHandler);

      function request() {
        return {
          ...settings,
          projectIds: [...selected],
          outputPath: output.value,
          autoRebindOnGameUpdate: autoRebindCheck.checked,
          helperPolicy: autoRebindCheck.checked ? (policySelect.value === 'strict-pinned' ? 'auto-rebind' : policySelect.value) : 'strict-pinned',
          selectedFileIds: Object.fromEntries([...selected].map(id => [id, (ctx.state.library.profiles.find(profile => profile.id === id)?.files || []).filter(file => file.includeInNextBuild && !file.builderOnly).map(file => file.id)]))
        };
      }
      function save() {
        if (!settings) return Promise.resolve();
        const value = request();
        const pending = (ctx.state.portableSettingsWrite || Promise.resolve()).catch(() => {}).then(async () => { settings = await ctx.call('maker.build.saveSettings', value); return settings; });
        ctx.state.portableSettingsWrite = pending;
        return pending;
      }
      autoRebindCheck.onchange = () => {
        if (!autoRebindCheck.checked) policySelect.value = 'strict-pinned';
        else if (policySelect.value === 'strict-pinned') policySelect.value = 'auto-rebind';
        void save();
      };
      policySelect.onchange = () => {
        autoRebindCheck.checked = policySelect.value !== 'strict-pinned';
        void save();
      };

      function updateButtons() {
        root.querySelectorAll('[data-portable-ctrl] input, [data-portable-ctrl] button, [data-portable-ctrl] select').forEach(node => {
          node.disabled = loading || picking || running || preparing || node.dataset.builderOnly === 'true' || node.dataset.fileWritePending === 'true';
        });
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
            status.textContent = errors.length ? errors.join('\n') : 'Ready to build. Selected scripts compile, update-proof helper manifests are prepared, and required files are included.';
          } else {
            currentPortableJobId = crypto.randomUUID ? crypto.randomUUID() : String(Date.now());
            portableProgress.reset(['Validate', 'Auto-Rebind Manifest', 'Bundle Helpers', 'Pack EXE', 'Verify']);
            const result = await ctx.call('maker.build.create', { ...buildRequest, jobId: currentPortableJobId });
            status.textContent = `Built: ${result.exePath}\nBuild: ${result.buildId}\nUpdate resilience: ${result.autoRebindOnGameUpdate ? `Active (${result.helperPolicy} — game updates auto-rebind without re-making helper or re-exporting)` : 'Strict pinned'}\nSource and PDBs: ${result.symbolsDirectory}${result.diagnostics?.length ? '\n' + result.diagnostics.join('\n') : ''}`;
            ctx.log(`Trainer EXE built: ${result.exePath}`, 'ok');
          }
        } catch (error) {
          portableProgress.fail(error.message);
          status.textContent = error.message;
        } finally {
          status.dataset.buildProgress = 'false';
          await cancellationRequest;
          setRunning(false);
        }
      }

      const cancel = h('button', { disabled: true, onclick: () => {
        if (!running || cancelled) return;
        cancelled = true; updateButtons(); status.textContent = 'Cancelling build…';
        if (dispatched) cancellationRequest = ctx.call('maker.build.cancel', { jobId: currentPortableJobId }).catch(error => { status.textContent = error.message; });
      } }, 'Cancel build');

      const portableGamesCard = h('div', { class: 'tool-card', 'data-portable-ctrl': 'true' },
        h('h3', {}, 'Choose games and files for Portable EXE'),
        h('p', { class: 'muted' }, 'Builds use saved controls. Archived games are excluded. Game installations stay on your computer; the exported trainer embeds symbolic helper anchors so future game updates auto-rebind without re-exporting.'),
        games
      );

      const portableActionCard = h('div', { class: 'tool-card', 'data-portable-ctrl': 'true' },
        h('h3', {}, 'Update-proof export & EXE bundling'),
        h('div', { class: 'tool-grid' },
          h('label', {}, 'Output executable', output),
          h('label', {}, 'Game update compatibility', policySelect)
        ),
        h('label', { class: 'checkbox-label resilience-toggle' }, autoRebindCheck, 'Auto-rebind helper on game update (no helper rebuild or re-export required when game patches)'),
        h('div', { class: 'tool-toolbar' }, browse, h('button', { onclick: () => execute(false) }, 'Validate build'), h('button', { class: 'primary', onclick: () => execute(true) }, 'Build update-proof EXE'), cancel),
        portableProgress.root
      );

      root.append(gradleCard, portableActionCard, portableGamesCard, status);
      updateButtons(); status.textContent = 'Loading saved build selections…';

      void (async () => {
        await (ctx.state.portableSettingsWrite || Promise.resolve()).catch(() => {});
        if (!current()) return;
        settings = await ctx.call('maker.build.settings');
        if (!current()) return;
        output.value = settings.outputPath || '';
        autoRebindCheck.checked = settings.autoRebindOnGameUpdate !== false;
        policySelect.value = settings.helperPolicy || (autoRebindCheck.checked ? 'auto-rebind' : 'strict-pinned');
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
    onEvent(event) {
      if (event.name === 'maker.gradle.progress') {
        for (const fn of [...activeGradleBars]) fn(event.data || {});
      } else if (event.name === 'maker.build.progress') {
        for (const fn of [...activePortableBars]) fn(event.data || {});
      }
    }
  });
})();
