'use strict';
const { contextBridge, ipcRenderer } = require('electron');
contextBridge.exposeInMainWorld('maker', {
  invoke: (method, parameters) => ipcRenderer.invoke('maker:invoke', { method, parameters }),
  chooseExecutable: () => ipcRenderer.invoke('maker:chooseExecutable'),
  chooseFile: options => ipcRenderer.invoke('maker:chooseFile', options),
  chooseFolder: () => ipcRenderer.invoke('maker:chooseFolder'),
  saveFile: options => ipcRenderer.invoke('maker:saveFile', options),
  initialProject: () => ipcRenderer.invoke('maker:initialProject'),
  projectIcon: projectId => ipcRenderer.invoke('maker:projectIcon', projectId),
  copyText: text => ipcRenderer.invoke('maker:copyText', text),
  ready: () => ipcRenderer.invoke('maker:ready'),
  confirmClose: allowed => ipcRenderer.invoke('maker:confirmClose', allowed),
  setHotkeys: value => ipcRenderer.invoke('maker:setHotkeys', value),
  showFolder: folder => ipcRenderer.invoke('maker:showFolder', folder),
  openClassic: projectId => ipcRenderer.invoke('maker:openClassic', projectId),
  onEvent: callback => {
    const handler = (_, event) => callback(event);
    ipcRenderer.on('maker:event', handler);
    return () => ipcRenderer.removeListener('maker:event', handler);
  }
});
