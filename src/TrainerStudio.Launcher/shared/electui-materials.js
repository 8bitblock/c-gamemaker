(function (root) {
  'use strict';
  // Keep the featured order, IDs and opaque window fallbacks from ElectUI's preset catalog.
  const materials = [
    { id: 'aqua_flow', label: 'Aqua Flow', family: 'Water & Glass',
      description: 'Click the teal glass to send a ripple through the water.',
      background: '#103d46', nativeGlass: true, light: false },
    { id: 'frosted_quartz', label: 'Frosted Quartz', family: 'Water & Glass',
      description: 'Fine quartz grain softens a pale lavender surface.',
      background: '#e9e3ed', nativeGlass: true, light: true },
    { id: 'liquid_chrome', label: 'Liquid Chrome', family: 'Metal & Resin',
      description: 'Silver reflection bands sweep across polished steel.',
      background: '#aab4bf', nativeGlass: false, light: true },
    { id: 'molten_amber', label: 'Molten Amber', family: 'Metal & Resin',
      description: 'Golden highlights move through warm honey glass.',
      background: '#352012', nativeGlass: false, light: false },
    { id: 'gel_drop', label: 'Gel Drop', family: 'Metal & Resin',
      description: 'Rounded berry-colored controls glow from within.',
      background: '#41253f', nativeGlass: false, light: false },
    { id: 'bioluminescence', label: 'Bioluminescence', family: 'Optics',
      description: 'Turquoise light floats in the depths of blue-black glass.',
      background: '#031e20', nativeGlass: true, light: false },
    { id: 'soap_film', label: 'Soap Film', family: 'Optics',
      description: 'Thin ribbons of rainbow light curl across a plum surface.',
      background: '#30283f', nativeGlass: true, light: false },
    { id: 'lumen', label: 'Lumen', family: 'Light & Line',
      description: 'A warm pointer light reveals nearby edges in the dark.',
      background: '#0e0f12', nativeGlass: false, light: false },
    { id: 'tracer', label: 'Tracer', family: 'Light & Line',
      description: 'A fading pointer trail and a light that traces control edges.',
      background: '#101318', nativeGlass: false, light: false },
    { id: 'blueprint', label: 'Blueprint', family: 'Light & Line',
      description: 'Pointer guides and measurements over a blue drafting grid.',
      background: '#143a6b', nativeGlass: false, light: false },
    { id: 'halftone', label: 'Halftone', family: 'Light & Line',
      description: 'Printed paper, ink shadows and dots that swell under the pointer.',
      background: '#f1ebdd', nativeGlass: false, light: true },
    { id: 'contour', label: 'Contour', family: 'Light & Line',
      description: 'A pale contour map whose lines bend around the pointer.',
      background: '#e7ece1', nativeGlass: false, light: true }
  ];
  const catalog = Object.freeze(materials.map(Object.freeze));
  if (typeof module === 'object' && module.exports) module.exports = catalog;
  else root.ElectUIMaterials = catalog;
})(typeof window === 'object' ? window : globalThis);
