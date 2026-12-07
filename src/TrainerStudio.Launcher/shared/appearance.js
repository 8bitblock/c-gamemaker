(function (window) {
  'use strict';
  const document = window.document;
  const overlay = new URLSearchParams(window.location.search).get('overlay') === '1' || document.body?.classList.contains('overlay-mode');
  if (window.StudioAppearance) return;

  const storageKey = 'trainer-studio-appearance-v1';
  const defaults = Object.freeze({ preset: 'dark', animations: true, speed: 1,
    controlHeight: 40, shadowStrength: 1, buttonRounding: null, fieldRounding: null, warning: null, danger: null });
  const presets = Object.freeze([
    { id: 'dark', label: 'Launcher dark', family: 'Essentials', description: 'Charcoal surfaces with quiet silver accents.' },
    { id: 'light', label: 'Light', family: 'Essentials', description: 'Neutral white cards and charcoal ink.' },
    { id: 'instrument', label: 'Instrument', family: 'Essentials', description: 'Compact graphite controls with machined edges.' },
    ...window.ElectUIMaterials
  ].map(value => Object.freeze(value)));
  const legacy = Object.freeze({ vivid: 'Vivid', glass: 'Glass', porcelain: 'Porcelain' });
  const materials = new Set(window.ElectUIMaterials.map(material => material.id));
  const names = new Set([...presets.map(value => value.id), ...Object.keys(legacy)]);
  const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
  const keys = Object.keys(defaults);
  const number = (value, min, max) => typeof value === 'number' && Number.isFinite(value) && value >= min && value <= max;
  const rounding = value => value === null || number(value, 0, 24);
  const color = value => value === null || (typeof value === 'string' && /^#[0-9a-f]{6}$/i.test(value));
  const valid = value => object(value) && Object.keys(value).length === keys.length &&
    Object.keys(value).every(key => keys.includes(key)) &&
    names.has(value.preset) && typeof value.animations === 'boolean' &&
    number(value.speed, .25, 4) && number(value.controlHeight, 28, 56) && number(value.shadowStrength, 0, 2) &&
    rounding(value.buttonRounding) && rounding(value.fieldRounding) && color(value.warning) && color(value.danger);
  function decode(raw) {
    if (typeof raw !== 'string' || raw.length > 4096) return null;
    try {
      const value = JSON.parse(raw);
      // Version-one saves contain only the original three fields. Never rewrite a save just by reading it.
      if (!object(value) || !['preset', 'animations', 'speed'].every(key => Object.hasOwn(value, key))) return null;
      const next = { ...defaults, ...value };
      return valid(next) ? next : null;
    } catch { return null; }
  }

  let preferences = { ...defaults }, storageAvailable = true, dialog, openingButton;
  let motionQuery;
  try { preferences = decode(window.localStorage.getItem(storageKey)) || preferences; }
  catch { storageAvailable = false; }
  try { motionQuery = window.matchMedia?.('(prefers-reduced-motion: reduce)'); } catch { /* Motion preferences are optional. */ }
  const snapshot = () => Object.freeze({ ...preferences });
  const speedLabel = value => `${Number(value.toFixed(2))}\u00d7`;

  function renderDialog() {
    if (!dialog) return;
    const saved = dialog.querySelector('#appearance-legacy');
    saved.hidden = !Object.hasOwn(legacy, preferences.preset);
    saved.textContent = saved.hidden ? '' : `Your saved ${legacy[preferences.preset]} theme is active.`;
    for (const button of dialog.querySelectorAll('[data-appearance-preset]')) {
      const selected = button.dataset.appearancePreset === preferences.preset;
      button.setAttribute('aria-pressed', String(selected));
      button.classList.toggle('selected', selected);
    }
    dialog.querySelector('#appearance-animations').checked = preferences.animations;
    const speed = dialog.querySelector('#appearance-speed');
    speed.value = preferences.speed;
    speed.disabled = !preferences.animations || Boolean(motionQuery?.matches);
    const value = dialog.querySelector('#appearance-speed-value');
    value.value = speedLabel(preferences.speed);
    value.textContent = speedLabel(preferences.speed);
    dialog.querySelector('#appearance-motion-note').textContent = motionQuery?.matches
      ? 'Your system requests reduced motion. Animations stay off while that setting is enabled.'
      : 'Controls respond immediately. Motion only changes their visual feedback.';
    dialog.querySelector('#appearance-status').textContent = storageAvailable
      ? 'Saved on this device.'
      : 'Applied for this window. Settings could not be saved on this device.';
    for (const input of dialog.querySelectorAll('[name=appearance-density]')) input.checked = Number(input.value) === preferences.controlHeight;
    for (const [key, suffix] of [['controlHeight', 'px'], ['shadowStrength', '\u00d7'], ['buttonRounding', 'px'], ['fieldRounding', 'px']]) {
      const input = dialog.querySelector('#appearance-' + key);
      input.value = preferences[key] ?? -1;
      dialog.querySelector('#appearance-' + key + '-value').textContent = preferences[key] === null ? 'Theme' : `${preferences[key]}${suffix}`;
    }
    for (const key of ['warning', 'danger']) {
      const input = dialog.querySelector('#appearance-' + key);
      const inherited = window.getComputedStyle(document.documentElement).getPropertyValue('--' + key).trim();
      input.value = preferences[key] || (/^#[0-9a-f]{6}$/i.test(inherited) ? inherited : key === 'warning' ? '#f0b85c' : '#f07070');
      dialog.querySelector('#appearance-' + key + '-reset').disabled = preferences[key] === null;
    }
  }

  function apply() {
    const root = document.documentElement;
    const motion = preferences.animations && !motionQuery?.matches;
    root.dataset.uiMotion = motion ? 'on' : 'off';
    root.style.setProperty('--ui-motion-speed', String(preferences.speed));
    root.style.setProperty('--ui-duration', motion ? `${Number((160 / preferences.speed).toFixed(3))}ms` : '0ms');
    root.style.setProperty('--ui-fast-duration', motion ? `${Number((100 / preferences.speed).toFixed(3))}ms` : '0ms');
    root.style.setProperty('--ui-control-height', preferences.controlHeight + 'px');
    root.style.setProperty('--ui-shadow-strength', String(preferences.shadowStrength));
    for (const key of ['buttonRounding', 'fieldRounding']) {
      const property = key === 'buttonRounding' ? '--ui-button-rounding' : '--ui-field-rounding';
      if (preferences[key] === null) root.style.removeProperty(property);
      else root.style.setProperty(property, preferences[key] + 'px');
    }
    for (const key of ['warning', 'danger']) {
      if (preferences[key] === null) root.style.removeProperty('--ui-' + key + '-override');
      else root.style.setProperty('--ui-' + key + '-override', preferences[key]);
    }
    if (overlay) return;
    root.dataset.uiPreset = preferences.preset;
    if (materials.has(preferences.preset)) root.dataset.uiMaterial = preferences.preset;
    else delete root.dataset.uiMaterial;
    for (const id of names) root.classList.toggle('ui-preset-' + id, id === preferences.preset);
    renderDialog();
    window.dispatchEvent(new window.CustomEvent('studio-appearance-change', { detail: snapshot() }));
  }

  function set(patch) {
    if (!object(patch) || !Object.keys(patch).length ||
        Object.keys(patch).some(key => !keys.includes(key))) return false;
    const next = { ...preferences, ...patch };
    if (!valid(next)) return false;
    preferences = next;
    try { window.localStorage.setItem(storageKey, JSON.stringify(preferences)); storageAvailable = true; }
    catch { storageAvailable = false; }
    apply();
    return true;
  }

  function element(tag, className, text) {
    const value = document.createElement(tag);
    if (className) value.className = className;
    if (text !== undefined) value.textContent = text;
    return value;
  }
  function button(className, text, onClick) {
    const value = element('button', className, text); value.type = 'button'; value.addEventListener('click', onClick); return value;
  }
  function close() { if (dialog?.open) dialog.close(); }
  function open(trigger) {
    createDialog();
    if (!dialog || dialog.open || document.querySelector('dialog[open]')) return false;
    openingButton = trigger instanceof window.HTMLElement ? trigger : document.activeElement;
    dialog.showModal();
    (dialog.querySelector('[data-appearance-preset][aria-pressed="true"]') || dialog.querySelector('[data-appearance-preset]')).focus();
    return true;
  }
  function createDialog() {
    if (dialog || !document.body) return;
    dialog = element('dialog', 'appearance-dialog'); dialog.id = 'appearance-dialog';
    dialog.setAttribute('aria-labelledby', 'appearance-title'); dialog.setAttribute('aria-describedby', 'appearance-intro');
    const heading = element('div', 'appearance-header');
    const title = element('h2', '', 'Appearance'); title.id = 'appearance-title';
    const closeButton = button('appearance-close', '\u00d7', close); closeButton.setAttribute('aria-label', 'Close appearance');
    heading.append(title, closeButton);
    const intro = element('p', 'appearance-intro', 'Choose a finish, control spacing and motion. Changes preview immediately.'); intro.id = 'appearance-intro';
    const saved = element('p', 'appearance-intro'); saved.id = 'appearance-legacy';
    const choices = element('div', 'appearance-families');
    let family, grid;
    for (const preset of presets) {
      if (family !== preset.family) {
        family = preset.family;
        const group = element('section', 'appearance-family');
        const heading = element('h3', '', family); heading.id = 'appearance-family-' + preset.id;
        group.setAttribute('aria-labelledby', heading.id);
        grid = element('div', 'appearance-presets');
        group.append(heading, grid); choices.append(group);
      }
      const choice = button('appearance-preset ui-preset-' + preset.id, undefined, () => set({ preset: preset.id }));
      choice.dataset.appearancePreset = preset.id;
      if (materials.has(preset.id)) choice.dataset.uiMaterial = preset.id;
      const swatch = element('span', 'appearance-swatch'); swatch.setAttribute('aria-hidden', 'true');
      swatch.append(element('span', 'appearance-swatch-line'), element('span', 'appearance-swatch-control'));
      const copy = element('span', 'appearance-preset-copy');
      copy.append(element('span', 'appearance-name', preset.label), element('span', 'appearance-description', preset.description));
      choice.append(swatch, copy); grid.append(choice);
    }
    const layout = element('section', 'appearance-layout'); layout.setAttribute('aria-labelledby', 'appearance-layout-title');
    const layoutTitle = element('h3', '', 'Controls'); layoutTitle.id = 'appearance-layout-title';
    const density = element('fieldset', 'appearance-density'); density.append(element('legend', '', 'Spacing'));
    for (const [label, height] of [['Compact', 32], ['Default', 40], ['Roomy', 48]]) {
      const option = element('label'); const input = element('input'); input.type = 'radio'; input.name = 'appearance-density'; input.value = String(height);
      input.addEventListener('change', () => { if (input.checked) set({ controlHeight: height }); });
      option.append(input, element('span', '', label)); density.append(option);
    }
    const advanced = element('details', 'appearance-advanced'); advanced.append(element('summary', '', 'Fine-tune controls'));
    function rangeSetting(key, label, min, max, step) {
      const row = element('div', 'appearance-setting'); const caption = element('label', '', label); caption.htmlFor = 'appearance-' + key;
      const input = element('input'); input.type = 'range'; input.id = caption.htmlFor; input.min = String(min); input.max = String(max); input.step = String(step);
      input.addEventListener('input', () => set({ [key]: Number(input.value) < 0 ? null : Number(input.value) }));
      const readout = element('output'); readout.id = input.id + '-value'; readout.htmlFor = input.id;
      row.append(caption, input, readout); advanced.append(row);
    }
    rangeSetting('controlHeight', 'Control height', 28, 56, 1);
    rangeSetting('shadowStrength', 'Shadow strength', 0, 2, .1);
    rangeSetting('buttonRounding', 'Button corners', -1, 24, 1);
    rangeSetting('fieldRounding', 'Field corners', -1, 24, 1);
    advanced.append(element('p', 'appearance-motion-note', 'Move a corner slider fully left to use the theme. Spacing, corners and shadows stay the same when you switch finishes.'));
    for (const [key, label] of [['warning', 'Warning color'], ['danger', 'Error color']]) {
      const row = element('div', 'appearance-color-setting'); const caption = element('label', '', label); caption.htmlFor = 'appearance-' + key;
      const input = element('input'); input.type = 'color'; input.id = caption.htmlFor;
      input.addEventListener('input', () => set({ [key]: input.value }));
      const reset = button('', 'Use theme', () => set({ [key]: null })); reset.id = input.id + '-reset'; reset.setAttribute('aria-label', 'Use theme ' + label.toLowerCase());
      row.append(caption, input, reset); advanced.append(row);
    }
    layout.append(layoutTitle, density, advanced);
    const motion = element('section', 'appearance-motion'); motion.setAttribute('aria-labelledby', 'appearance-motion-title');
    const motionTitle = element('h3', '', 'Motion'); motionTitle.id = 'appearance-motion-title';
    const animationsLabel = element('label', 'appearance-motion-toggle');
    const animations = element('input'); animations.type = 'checkbox'; animations.id = 'appearance-animations';
    animations.addEventListener('change', () => set({ animations: animations.checked }));
    animationsLabel.append(animations, element('span', '', 'Animate controls'));
    const note = element('p', 'appearance-motion-note'); note.id = 'appearance-motion-note';
    const speedRow = element('div', 'appearance-speed');
    const speedLabelElement = element('label', '', 'Animation speed'); speedLabelElement.htmlFor = 'appearance-speed';
    const speed = element('input'); speed.type = 'range'; speed.id = 'appearance-speed'; speed.min = '.25'; speed.max = '4'; speed.step = '.25';
    speed.setAttribute('aria-describedby', 'appearance-motion-note');
    speed.addEventListener('input', () => set({ speed: Number(speed.value) }));
    const readout = element('output', 'appearance-speed-value'); readout.id = 'appearance-speed-value'; readout.htmlFor = speed.id;
    speedRow.append(speedLabelElement, speed, readout);
    motion.append(motionTitle, animationsLabel, note, speedRow);
    const status = element('p', 'appearance-status'); status.id = 'appearance-status'; status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite');
    const actions = element('div', 'appearance-actions');
    actions.append(button('appearance-reset', 'Reset defaults', () => set(defaults)), button('appearance-done primary', 'Done', close));
    dialog.append(heading, intro, saved, layout, choices, motion, status, actions);
    // Keep ordinary range/checkbox keyboard behavior, while containing app shortcuts in this modal.
    dialog.addEventListener('keydown', event => event.stopPropagation());
    dialog.addEventListener('close', () => { if (openingButton?.isConnected) openingButton.focus(); openingButton = null; });
    document.body.append(dialog); renderDialog();
  }

  if (!overlay) {
    window.StudioAppearance = Object.freeze({ get: snapshot, set, open, close, presets, defaults });
    document.addEventListener('click', event => {
      const trigger = event.target instanceof window.Element && event.target.closest('[data-open-appearance]');
      if (trigger) { event.preventDefault(); open(trigger); }
    });
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', createDialog, { once: true });
    else createDialog();
  }
  apply();
  const motionChanged = () => apply();
  if (motionQuery?.addEventListener) motionQuery.addEventListener('change', motionChanged);
  else motionQuery?.addListener?.(motionChanged);
  window.addEventListener('storage', event => {
    if (event.key !== storageKey && event.key !== null) return;
    const next = event.newValue === null ? { ...defaults } : decode(event.newValue);
    if (!next) return;
    preferences = next; storageAvailable = true; apply();
  });
})(window);
