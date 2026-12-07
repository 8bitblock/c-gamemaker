'use strict';
const { contextBridge, ipcRenderer } = require('electron');
let latest = null, listener = null;
ipcRenderer.on('trainer:drawing-frame', (_event, value) => { latest = value; if (listener) listener(value); });
// Only received frame data and a narrow paint receipt cross this bridge. The
// drawing page cannot invoke Maker/Launcher operations or choose IPC channels.
contextBridge.exposeInMainWorld('trainerDrawing', Object.freeze({
  painted(token) {
    if (typeof token === 'string' && /^[0-9a-f-]{36}$/i.test(token)) ipcRenderer.send('trainer:drawing-painted', { token });
  },
  onFrame(callback) {
    if (typeof callback !== 'function') throw new TypeError('A drawing callback is required.');
    listener = callback;
    if (latest) callback(latest);
    return () => { if (listener === callback) listener = null; };
  }
}));
