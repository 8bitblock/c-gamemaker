'use strict';
(() => {
  (window.makerTools ||= []).push({
    id: 'project', title: 'Project overview', kicker: 'PROJECT / THE WORKBENCH',
    description: 'Set up your game, test saved controls, and publish or export an update-proof trainer.',
    render(ctx) {
      const h = ctx.el, profile = structuredClone(ctx.project()), projectId = profile.id;
      const root = h('div', { class: 'tool-panel' }), status = h('pre', { class: 'tool-result', role: 'status' });
      const current = () => root.isConnected && !root.closest('[hidden]') && ctx.project()?.id === projectId;
      const rpc = (method, values = {}) => ctx.call(method, { projectId, ...values });
      const action = (label, run, style = '') => h('button', { class: style, onclick: async event => {
        if (!current()) return; const button = event.currentTarget; button.disabled = true;
        try { const result = await run(button); if (result != null && current()) status.textContent = typeof result === 'string' ? result : JSON.stringify(result, null, 2); }
        catch (error) { status.textContent = error.message; }
        finally { button.disabled = false; }
      } }, label);
      const fields = {};
      function field(label, key, options = {}) {
        const input = h('input', { value: profile[key] || '', ...options }); fields[key] = input;
        return h('label', {}, label, input);
      }
      const settings = h('section', { class: 'tool-card' }, h('h3', {}, 'Game & launch settings'));
      const target = field('Target executable', 'executablePath');
      target.append(action('Browse executable', async () => { const path = await ctx.api.chooseExecutable(); if (path && current()) fields.executablePath.value = path; }));
      const icon = field('Custom icon', 'iconPath');
      icon.append(action('Choose image', async () => { const path = await ctx.api.chooseFile({ title: 'Choose project icon', extensions: ['png', 'jpg', 'jpeg', 'ico', 'bmp', 'gif', 'webp'] }); if (path && current()) fields.iconPath.value = path; }));
      settings.append(h('div', { class: 'tool-grid' }, field('Project name', 'displayName', { maxLength: 128 }), target,
        field('Launch executable (path or project-file:tools/launcher.exe)', 'launchExecutablePath'), field('Launch arguments', 'launchArguments'), field('Working directory', 'workingDirectory'), icon));
      settings.append(h('div', { class: 'tool-toolbar' }, action('Save project settings', async () => {
        const values = Object.fromEntries(Object.entries(fields).map(([key, input]) => [key, input.value.trim()]));
        await rpc('maker.project.save', { ...ctx.project(), ...values, projectId });
        await ctx.refreshLibrary(); return 'Project settings saved. A changed executable requires a new attachment and build review.';
      }, 'primary'), action('Duplicate project', async () => {
        if (!(await ctx.prepareLeave()) || !current()) return;
        const copy = await rpc('maker.project.duplicate'); await ctx.refreshLibrary(); return `Created ${copy.displayName}.`;
      }), action('Archive game', async () => {
        if (!(await ctx.prepareLeave()) || !current()) return;
        if (!confirm('Archive this project? Restore it from Projects → Show archived.')) return;
        await rpc('maker.project.archive'); await ctx.refreshLibrary();
      }, 'danger')));

      // Update-proof export & auto-rebind controls
      const autoRebindToggle = h('input', { type: 'checkbox', checked: true });
      const resiliencePolicy = h('select', { 'aria-label': 'Export helper update policy' },
        h('option', { value: 'auto-rebind' }, 'Auto-rebind helper on game update (Recommended)'),
        h('option', { value: 'hybrid-cache' }, 'Hybrid cache + live symbol rebind'),
        h('option', { value: 'strict-pinned' }, 'Strict pinned build hash')
      );
      const resilienceSummary = h('p', { class: 'muted mono', 'data-testid': 'resilience-summary' }, 'Loading update-proof export manifest…');
      const rebindReportBox = h('div', { class: 'resilience-report', 'data-testid': 'rebind-report' });

      const renderResilience = data => {
        if (!data?.manifest || !current()) return;
        const m = data.manifest;
        autoRebindToggle.checked = m.autoRebindOnGameUpdate !== false;
        resiliencePolicy.value = m.helperPolicy || 'auto-rebind';
        resilienceSummary.textContent = m.autoRebindOnGameUpdate
          ? `Update-proof active · #r "${m.helperReference}" · ${m.anchors.length} symbolic anchors · Auto-rebounds: ${m.autoReboundCount}`
          : `Strict pinned mode · #r "${m.helperReference}" · Game updates will require rebuilding the helper.`;
        if (data.lastReport) {
          const r = data.lastReport;
          rebindReportBox.replaceChildren(
            h('div', { class: `resilience-banner ${r.reexportRequired ? 'warn' : 'ok'}` },
              h('strong', {}, r.reexportRequired ? 'Re-export required (Strict mode): ' : 'Zero-re-export auto-rebind verified — '),
              h('span', {}, r.summary)
            )
          );
        } else {
          rebindReportBox.replaceChildren();
        }
      };

      const syncResilience = async changes => {
        const res = await rpc('maker.export.resilience', changes);
        renderResilience(res);
        return res;
      };
      autoRebindToggle.onchange = () => {
        const enabled = autoRebindToggle.checked;
        if (!enabled) resiliencePolicy.value = 'strict-pinned';
        else if (resiliencePolicy.value === 'strict-pinned') resiliencePolicy.value = 'auto-rebind';
        void syncResilience({ autoRebindOnGameUpdate: enabled, helperPolicy: resiliencePolicy.value });
      };
      resiliencePolicy.onchange = () => {
        autoRebindToggle.checked = resiliencePolicy.value !== 'strict-pinned';
        void syncResilience({ autoRebindOnGameUpdate: autoRebindToggle.checked, helperPolicy: resiliencePolicy.value });
      };
      void syncResilience({}).catch(() => {});

      const readiness = h('div');
      const publication = h('section', { class: 'tool-card' }, h('h3', {}, 'Review, update-proof export & publish'),
        h('p', { class: 'muted' }, 'Exported packages and portable trainers embed symbolic helper anchors (#r "trainer-helper:auto") so when the game updates, helpers rebind automatically without re-making the helper or re-exporting.'),
        h('div', { class: 'resilience-box' },
          h('div', { class: 'tool-grid' },
            h('label', { class: 'checkbox-label' }, autoRebindToggle, 'Keep exported trainer working across game updates (auto-rebind helper)'),
            h('label', {}, 'Helper binding policy', resiliencePolicy)
          ),
          resilienceSummary,
          rebindReportBox
        ),
        h('div', { class: 'tool-toolbar' }, action('Readiness report', async () => {
          const report = await rpc('maker.project.readiness');
          readiness.replaceChildren(h('p', {}, report.buildStatus), h('p', { class: 'muted' }, report.changes), ...(report.blocker ? [h('p', { class: 'error' }, report.blocker)] : []),
            h('table', { class: 'tool-table' }, h('thead', {}, h('tr', {}, ...['Control', 'Changes', 'Readiness'].map(text => h('th', {}, text)))),
              h('tbody', {}, ...report.controls.map(row => h('tr', {}, h('td', {}, row.name), h('td', {}, row.change), h('td', {}, row.readiness))))));
        }), action('Validate recipes', async () => rpc('maker.control.validate', { controlId: '00000000-0000-0000-0000-000000000000' })),
        action('Simulate game update & test rebind', async () => {
          const res = await rpc('maker.export.simulateGameUpdate');
          renderResilience({ manifest: res.manifest, lastReport: res.report });
          return res.report.summary;
        }),
        action('Accept current build', async () => { if (!confirm('Accept the executable currently on disk as the tested build for this project?')) return; await rpc('maker.acceptBuild'); await ctx.refreshLibrary(); return 'Current build accepted.'; }),
        action('Publish to Launcher', button => ctx.publishProject(button), 'primary'),
        action('Export update-proof package', async () => {
          if (!current() || !(await ctx.prepareLeave()) || !current()) return;
          const path = await ctx.api.saveFile({ title: 'Export update-proof trainer package', defaultPath: profile.displayName + '.zip', extensions: ['zip'] });
          if (path && current()) {
            const exported = await rpc('maker.project.export', {
              path,
              autoRebindOnGameUpdate: autoRebindToggle.checked,
              helperPolicy: resiliencePolicy.value
            });
            if (exported.manifest) renderResilience({ manifest: exported.manifest, lastReport: null });
            if (exported.downloadUrl) {
              const dlLink = h('a', {
                class: 'artifact-download-link',
                href: exported.downloadUrl,
                download: exported.downloadFileName || 'trainer-package.json',
                'data-testid': 'export-download-link'
              }, `⬇ Download ${exported.downloadFileName || 'update-proof package'}`);
              rebindReportBox.append(
                h('div', { class: 'resilience-banner ok' },
                  h('strong', {}, 'Export package ready — '),
                  dlLink
                )
              );
            }
            return exported.message;
          }
        }),
        action('Unpublish', async () => { if (confirm('Remove the published snapshot from Launcher? The saved project remains.')) return (await rpc('maker.project.unpublish')).message; })), readiness);

      const testing = h('details', { class: 'tool-card' }, h('summary', {}, 'Test saved controls'), h('p', { class: 'muted' }, 'Attach this project first. Actions use the saved version; use Trainer workshop for unfinished edits.'));
      for (const control of profile.controls) {
        const inputs = {}, inputForm = h('div', { class: 'tool-toolbar' });
        for (const parameter of control.parameters || []) {
          const input = parameter.kind === 'Boolean' ? h('input', { type: 'checkbox', checked: String(parameter.defaultValue).toLowerCase() === 'true' }) : parameter.choices?.length ? h('select', {}, ...parameter.choices.map(choice => h('option', { value: choice.value }, choice.label))) : parameter.useSlider ? h('input', { type: 'range', min: parameter.minimum, max: parameter.maximum, step: parameter.step || '1' }) : h('input', { type: 'text' });
          input.value = parameter.defaultValue ?? ''; inputs[parameter.key] = input; inputForm.append(h('label', {}, parameter.label || parameter.key, input));
        }
        const readInputs = () => Object.fromEntries(Object.entries(inputs).map(([key, input]) => [key, input.type === 'checkbox' ? String(input.checked) : input.value]));
        const buttons = h('div', { class: 'row' }, action(control.kind === 'Watch' ? 'Watch' : control.kind === 'Toggle' ? 'Enable freeze' : 'Run', async () => rpc('maker.control.activate', { controlId: control.id, inputs: readInputs() }), 'primary'));
        if (control.kind === 'ScriptToggle') buttons.append(action('Apply Off', async () => rpc('maker.control.activate', { controlId: control.id, off: true, inputs: readInputs() })));
        if (['Toggle', 'Watch'].includes(control.kind)) buttons.append(action('Disable', async () => rpc('maker.control.disable', { controlId: control.id })));
        if (control.kind === 'Slider') {
          const slider = h('input', { type: 'range', min: control.minimum, max: control.maximum, step: control.step }); slider.value = control.value;
          const output = h('output', {}, slider.value); slider.oninput = () => { output.textContent = slider.value; };
          buttons.append(slider, output, action('Apply value', async () => rpc('maker.control.activate', { controlId: control.id, value: slider.value })));
        }
        testing.append(h('div', { class: 'test-control-card' }, h('div', {}, h('b', {}, control.name), h('div', { class: 'muted' }, `${control.kind}${control.hotkey ? ' · ' + control.hotkey : ''}`), inputForm), buttons));
      }
      if (!profile.controls.length) testing.append(h('p', { class: 'muted' }, 'No saved controls yet.'), action('Open Trainer workshop →', () => ctx.activateTool('studio')));
      root.append(h('div', { class: 'project-summary' }, ...[[profile.controls.length, 'Saved controls'], [profile.helpers.length, 'Helper definitions'], [profile.adapters.length, 'Game adapters']].map(([count, label]) => h('div', {}, h('b', {}, count), h('span', { class: 'muted' }, label)))), settings, publication, testing, status,
        h('div', { class: 'tool-toolbar' }, action('Restore library backup', async () => {
          const snapshot = await rpc('maker.project.captureBackup');
          if (!current() || !(await ctx.prepareLeave()) || !current()) return;
          if (confirm('Restore the previous saved library? The current library is preserved in a separate recovery file.')) { await rpc('maker.project.restoreBackup', { snapshotId: snapshot.snapshotId }); await ctx.refreshLibrary({ resetEditor: true }); return 'Library backup restored.'; }
        })));
      return root;
    }
  });
})();
