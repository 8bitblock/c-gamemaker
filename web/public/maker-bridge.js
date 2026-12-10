'use strict';

(() => {
  const listeners = new Set();
  const seenEventIds = new Set();

  function rememberEventId(eventId) {
    if (typeof eventId !== 'number') return true;
    if (seenEventIds.has(eventId)) return false;
    seenEventIds.add(eventId);
    if (seenEventIds.size > 2000) {
      const oldest = seenEventIds.values().next().value;
      seenEventIds.delete(oldest);
    }
    return true;
  }

  function dispatchBridgeEvent(evt) {
    if (!evt || typeof evt.name !== 'string') return;
    if (!rememberEventId(evt.eventId)) return;
    for (const cb of [...listeners]) {
      try {
        cb({ name: evt.name, data: evt.data });
      } catch (err) {
        console.error('[Trainer Maker] Event handler error:', err);
      }
    }
  }

  async function invokeRpc(method, parameters) {
    const response = await fetch('/api/maker/invoke', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ method, parameters: parameters ?? {} })
    });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) {
      throw new Error(body?.error || `Maker request "${method}" failed (${response.status})`);
    }
    if (Array.isArray(body?.events) && body.events.length > 0) {
      for (const evt of body.events) {
        dispatchBridgeEvent(evt);
      }
    }
    return body.result;
  }

  try {
    const source = new EventSource('/api/events?channel=maker');
    source.onmessage = message => {
      try {
        dispatchBridgeEvent(JSON.parse(message.data));
      } catch {
        // Ignore malformed heartbeats
      }
    };
  } catch {
    // RPC responses still deliver synchronous event batches
  }

  async function openPathPickerDialog({ title, description, defaultValue, presets }) {
    return await new Promise(resolve => {
      const dialog = document.createElement('dialog');
      dialog.className = 'web-picker-dialog';
      dialog.setAttribute('aria-label', title);

      const heading = document.createElement('h2');
      heading.textContent = title;

      const desc = document.createElement('p');
      desc.textContent = description;

      const presetBox = document.createElement('div');
      presetBox.className = 'web-picker-presets';

      const fieldLabel = document.createElement('label');
      fieldLabel.className = 'web-picker-field';
      fieldLabel.textContent = 'Selected path';

      const input = document.createElement('input');
      input.type = 'text';
      input.value = defaultValue || (presets[0]?.path ?? '');
      fieldLabel.append(input);

      for (const item of presets) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'web-picker-preset';
        const strong = document.createElement('strong');
        strong.textContent = item.label;
        const small = document.createElement('small');
        small.textContent = item.path;
        btn.append(strong, small);
        btn.addEventListener('click', () => {
          input.value = item.path;
          input.focus();
        });
        presetBox.append(btn);
      }

      const actions = document.createElement('div');
      actions.className = 'web-picker-actions';

      const cancelBtn = document.createElement('button');
      cancelBtn.type = 'button';
      cancelBtn.textContent = 'Cancel';

      const confirmBtn = document.createElement('button');
      confirmBtn.type = 'button';
      confirmBtn.className = 'primary';
      confirmBtn.textContent = 'Select';

      let chosen = null;
      cancelBtn.addEventListener('click', () => {
        chosen = null;
        dialog.close();
      });
      confirmBtn.addEventListener('click', () => {
        const trimmed = input.value.trim();
        chosen = trimmed || null;
        dialog.close();
      });
      input.addEventListener('keydown', evt => {
        if (evt.key === 'Enter') {
          evt.preventDefault();
          confirmBtn.click();
        }
      });

      actions.append(cancelBtn, confirmBtn);
      dialog.append(heading, desc, ...(presets.length ? [presetBox] : []), fieldLabel, actions);
      document.body.append(dialog);

      dialog.addEventListener(
        'close',
        () => {
          dialog.remove();
          resolve(chosen);
        },
        { once: true }
      );
      dialog.showModal();
      input.focus();
      input.select();
    });
  }

  async function fetchExecutablePresets() {
    try {
      const response = await fetch('/api/maker/presets');
      if (!response.ok) return [];
      const data = await response.json();
      return (data.executables || []).map(item => ({
        label: `${item.name} (${item.runtime})`,
        path: item.executablePath
      }));
    } catch {
      return [];
    }
  }

  window.maker = {
    invoke: (method, parameters) => invokeRpc(method, parameters),
    chooseExecutable: async () => {
      const presets = await fetchExecutablePresets();
      presets.push({
        label: 'Custom Unity / Native Game Executable',
        path: 'C:\\Games\\CustomGame\\CustomGame.exe'
      });
      return await openPathPickerDialog({
        title: 'Choose target game executable',
        description: 'Pick one of the workspace game installations or enter a custom executable path.',
        defaultValue: presets[0]?.path || 'C:\\Games\\CustomGame\\CustomGame.exe',
        presets
      });
    },
    chooseFile: async (options = {}) => {
      const ext = Array.isArray(options.extensions) && options.extensions.length ? options.extensions[0] : 'json';
      const presets = ext === 'zip'
        ? [{ label: 'Sample Trainer Package (.zip)', path: 'C:\\TrainerStudio\\Packages\\SampleTrainer.zip' }]
        : ext === 'png'
          ? [{ label: 'Custom Project Icon (.png)', path: 'C:\\TrainerStudio\\Assets\\custom-icon.png' }]
          : [{ label: 'Supporting Data File (.json)', path: 'C:\\TrainerStudio\\Assets\\settings.json' }];
      return await openPathPickerDialog({
        title: options.title || 'Choose file',
        description: 'Select a workspace asset or enter a file path.',
        defaultValue: presets[0].path,
        presets
      });
    },
    chooseFolder: async () => {
      return await openPathPickerDialog({
        title: 'Choose workspace folder',
        description: 'Select or enter a target folder path.',
        defaultValue: 'C:\\TrainerStudio\\Exports',
        presets: [
          { label: 'Workspace Exports', path: 'C:\\TrainerStudio\\Exports' },
          { label: 'Portable Builds', path: 'C:\\TrainerStudio\\Builds' }
        ]
      });
    },
    saveFile: async (options = {}) => {
      const fallback = options.defaultPath || 'C:\\TrainerStudio\\Exports\\TrainerPackage.zip';
      const normalized = fallback.includes('\\') || fallback.includes('/')
        ? fallback
        : `C:\\TrainerStudio\\Exports\\${fallback}`;
      return await openPathPickerDialog({
        title: options.title || 'Choose destination file',
        description: 'Confirm where Maker should save the generated artifact.',
        defaultValue: normalized,
        presets: [{ label: 'Default output destination', path: normalized }]
      });
    },
    initialProject: async () => {
      const param = new URLSearchParams(window.location.search).get('project');
      return param || null;
    },
    projectIcon: async projectId => {
      if (!projectId) return null;
      const response = await fetch(`/api/maker/icon/${encodeURIComponent(projectId)}`);
      if (!response.ok) return null;
      const body = await response.json().catch(() => null);
      return body?.icon || null;
    },
    copyText: async text => {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(String(text ?? ''));
      }
      return true;
    },
    ready: async () => true,
    confirmClose: async () => true,
    setHotkeys: async () => [],
    showFolder: async folder => {
      dispatchBridgeEvent({
        eventId: undefined,
        name: 'maker.log',
        data: `Artifact path: ${folder}`
      });
      return true;
    },
    openClassic: async () => false,
    onEvent: callback => {
      listeners.add(callback);
      return () => listeners.delete(callback);
    }
  };

  window.addEventListener('DOMContentLoaded', () => {
    const header = document.querySelector('header.app-header');
    if (!header || header.querySelector('.web-studio-nav')) return;

    const nav = document.createElement('nav');
    nav.className = 'web-studio-nav';
    nav.setAttribute('aria-label', 'Trainer Studio views');

    const links = [
      { href: '/', label: 'Launcher', current: false },
      { href: '/maker/', label: 'Trainer Maker', current: true },
      { href: '/guide', label: 'Module Guide (190)', current: false }
    ];
    for (const item of links) {
      const a = document.createElement('a');
      a.href = item.href;
      a.textContent = item.label;
      if (item.current) a.setAttribute('aria-current', 'page');
      nav.append(a);
    }

    const target = header.querySelector('.app-target');
    if (target) {
      header.insertBefore(nav, target);
    } else {
      header.append(nav);
    }
  });
})();
