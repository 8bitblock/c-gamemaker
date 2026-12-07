'use strict';
const { contextBridge, ipcRenderer } = require('electron');
contextBridge.exposeInMainWorld('trainer', {
  library: () => ipcRenderer.invoke('launcher:library'),
  open: id => ipcRenderer.invoke('launcher:open', { id }),
  attach: selection => ipcRenderer.invoke('launcher:attach', selection),
  launch: id => ipcRenderer.invoke('launcher:launch', { id }),
  hustleSession: id => ipcRenderer.invoke('launcher:hustleSession', { id }),
  startHustleSession: value => ipcRenderer.invoke('launcher:startHustleSession', value),
  locateGame: id => ipcRenderer.invoke('launcher:locateGame', { id }),
  activate: control => ipcRenderer.invoke('launcher:activate', control),
  disable: control => ipcRenderer.invoke('launcher:disable', control),
  detach: () => ipcRenderer.invoke('launcher:detach'),
  stopScript: () => ipcRenderer.invoke('launcher:stopScript'),
  status: () => ipcRenderer.invoke('launcher:status'),
  drawingMode: value => ipcRenderer.invoke('launcher:drawingMode', value),
  reconnect: () => ipcRenderer.invoke('launcher:reconnect'),
  maker: id => ipcRenderer.invoke('launcher:maker', id ? { id } : {}),
  setKeybind: value => ipcRenderer.invoke('launcher:keybind', value),
  setOverlayShortcut: value => ipcRenderer.invoke('launcher:overlayShortcut', value),
  getOverlayPreferences: () => ipcRenderer.invoke('launcher:overlayPreferences'),
  setOverlayPreferences: value => ipcRenderer.invoke('launcher:setOverlayPreferences', value),
  overlayMotionDone: value => ipcRenderer.invoke('launcher:overlayMotionDone', value),
  keybindEditing: editing => ipcRenderer.invoke('launcher:keybindEditing', { editing }),
  overlay: (id, visible, gameMenu = false, internalMenu = false) => ipcRenderer.invoke('launcher:overlay', { id, visible, gameMenu, internalMenu }),
  showMain: () => ipcRenderer.invoke('launcher:showMain'),
  image: (pack, key) => ipcRenderer.invoke('launcher:image', { pack, key }),
  minimize: () => ipcRenderer.send('window:minimize'),
  maximize: () => ipcRenderer.send('window:maximize'),
  close: () => ipcRenderer.send('window:close'),
  onEvent: callback => {
    const handler = (_, event) => callback(event);
    ipcRenderer.on('launcher:event', handler);
    return () => ipcRenderer.removeListener('launcher:event', handler);
  }
});
