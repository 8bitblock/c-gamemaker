(function (root) {
  'use strict';
  const commonJS = typeof module === 'object' && module.exports;
  const materials = commonJS ? require('../shared/electui-materials.js') : root.ElectUIMaterials;
  const styles = Object.freeze([
    { id: 'glass', label: 'Glass', description: 'Soft translucent glass with rounded controls.', background: '#263244', nativeGlass: true },
    { id: 'solid', label: 'Solid', description: 'An opaque slate panel with spacious controls.', background: '#263244', nativeGlass: false },
    { id: 'midnight', label: 'Aurora', description: 'Iridescent glass with violet light and a luminous rim.', background: '#17152b', nativeGlass: true },
    { id: 'forest', label: 'Frost', description: 'Pale frosted crystal with floating, softly etched controls.', background: '#dbe8ef', nativeGlass: true },
    { id: 'terminal', label: 'Hologram', description: 'A translucent cyan HUD with fine scanlines and corner brackets.', background: '#071d27', nativeGlass: true },
    { id: 'compact', label: 'Dock', description: 'Smoked glass islands with compact controls and inline shortcuts.', background: '#1a2029', nativeGlass: true },
    { id: 'pearl', family: 'Classic materials', label: 'Pearl glass', description: 'Pearly translucent surfaces, soft depth and rounded controls.', background: '#e8f0f7', nativeGlass: true },
    { id: 'porcelain', family: 'Classic materials', label: 'Porcelain', description: 'Warm ceramic surfaces, inset fields and gently raised buttons.', background: '#f0ede6', nativeGlass: false },
    { id: 'dark', family: 'Essentials', label: 'Launcher dark', description: 'Charcoal surfaces with quiet silver accents.', background: '#1c1c1c', nativeGlass: false },
    { id: 'light', family: 'Essentials', label: 'Light', description: 'Neutral white cards and charcoal ink.', background: '#f4f4f4', nativeGlass: false },
    { id: 'instrument', family: 'Essentials', label: 'Instrument', description: 'Compact charcoal panels, flat wells and precise edges.', background: '#1f2124', nativeGlass: false },
    ...materials
  ].map(style => Object.freeze(style)));
  if (commonJS) module.exports = styles;
  else root.LauncherOverlayStyles = styles;
})(typeof window === 'object' ? window : globalThis);
