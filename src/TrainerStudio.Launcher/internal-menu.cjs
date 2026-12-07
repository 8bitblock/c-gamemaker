'use strict';

// Electron's capture is in DIPs and can have a different backing scale on each
// monitor. Resizing creates a 1x representation with known pixel dimensions.
async function captureMenu(view) {
  let image;
  try { image = await view.webContents.capturePage(undefined, { stayHidden: true, stayAwake: true }); }
  catch (error) {
    // Chromium can report this between creating/resizing a hidden window and
    // its first composited frame. Retry on the next heartbeat.
    if (error.message === 'UnknownVizError') return null;
    throw error;
  }
  if (image.isEmpty()) return null;
  const size = image.getSize();
  const scale = Math.min(1, 640 / Math.max(size.width, size.height));
  const width = Math.max(1, Math.round(size.width * scale)), height = Math.max(1, Math.round(size.height * scale));
  const bitmap = image.resize({ width, height, quality: 'good' }).toBitmap({ scaleFactor: 1 });
  if (bitmap.length !== 4 * width * height) throw new Error('The menu capture returned an invalid pixel size.');
  return { width, height, bitmap };
}

class InternalMenu {
  constructor(connection, id, sessionId) {
    this.connection = connection;
    this.identity = { id, sessionId };
    this.closed = false;
    this.paused = false;
    this.generation = 0;
    this.writes = Promise.resolve();
    this.lastFrame = null;
  }
  async start() {
    const result = await this.connection.request('launcher.internalMenuStart', this.identity);
    if (!result?.success || !result.token) throw new Error(result?.message || 'The internal menu could not connect to the game.');
    this.lease = { ...this.identity, token: result.token };
    // Hide/detach may have happened while the target was loading the renderer.
    if (this.closed) await this.release();
  }
  async frame(view, foreground) {
    const generation = this.generation;
    if (this.closed || this.paused) return null;
    let frame;
    if (foreground) frame = await captureMenu(view);
    if (this.closed || generation !== this.generation) return null;
    if (!frame) this.lastFrame = null;
    const data = { visible: Boolean(frame) };
    if (frame && (!this.lastFrame || this.lastFrame.width !== frame.width || this.lastFrame.height !== frame.height || !frame.bitmap.equals(this.lastFrame.bitmap))) {
      data.width = frame.width; data.height = frame.height; data.pixels = frame.bitmap.toString('base64');
    }
    const reply = await this.writeFrame(data, generation);
    if (frame && !this.closed && generation === this.generation) this.lastFrame = frame;
    return foreground && !frame ? { status: 0, visible: false, capturePending: true } : reply;
  }
  writeFrame(data, generation) {
    // Keep Hide behind any already-dispatched upload. Older captures that finish
    // later cannot publish after hiding, resuming, or changing attachments.
    const write = this.writes.then(() => {
      if (!this.closed && (generation === undefined || generation === this.generation))
        return this.connection.request('launcher.internalMenuFrame', { ...this.lease, ...data });
    });
    this.writes = write.catch(() => {});
    return write;
  }
  pause() {
    if (this.paused) return this.writes;
    this.paused = true; this.generation++; this.lastFrame = null;
    return this.writeFrame({ visible: false });
  }
  resume() { this.paused = false; }
  stop() {
    this.closed = true;
    this.lastFrame = null;
    return this.release();
  }
  async release() {
    const lease = this.lease;
    this.lease = null;
    if (lease && !this.connection.closed) await this.connection.request('launcher.internalMenuStop', lease);
  }
}
module.exports = { InternalMenu };
