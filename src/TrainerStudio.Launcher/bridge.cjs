'use strict';
const { spawn } = require('node:child_process');
const { createInterface } = require('node:readline');
const { EventEmitter } = require('node:events');

// No game process is owned by this bridge. EOF tears down its trainer session.
class WorkerBridge extends EventEmitter {
  constructor(executable, { args = [], requestTimeout = 45000, shutdownTimeout = 20000, killTimeout = 5000 } = {}) {
    super();
    this.nextId = 0;
    this.pending = new Map();
    this.closed = false;
    this.exited = false;
    this.requestTimeout = requestTimeout;
    this.shutdownTimeout = shutdownTimeout;
    this.killTimeout = killTimeout;
    this.closePromise = null;
    this.child = spawn(executable, args, { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    this.exitPromise = new Promise(resolve => {
      const ended = () => { this.exited = true; resolve(); this.fail(new Error('Trainer connection ended. Reconnect to start a new session.')); };
      this.child.once('exit', ended);
      this.child.once('close', ended);
    });
    this.lines = createInterface({ input: this.child.stdout });
    this.lines.on('line', line => this.receive(line));
    this.child.stderr.on('data', value => this.emit('diagnostic', String(value).slice(0, 4096)));
    this.child.on('error', error => this.fail(error));
    this.child.stdin.on('error', error => this.fail(error));
  }
  receive(line) {
    if (this.closed) return;
    let message;
    try { message = JSON.parse(line); } catch { return; }
    if (typeof message.event === 'string') { this.emit('event', { name: message.event, data: message.data }); return; }
    const pending = this.pending.get(message.id);
    if (!pending) return;
    this.pending.delete(message.id); clearTimeout(pending.timer);
    if (message.error) pending.reject(new Error(message.error)); else pending.resolve(message.result);
  }
  request(method, parameters = {}, timeout = this.requestTimeout) {
    if (this.closed) return Promise.reject(new Error('Trainer connection is closed. Reconnect to start a new session.'));
    const id = ++this.nextId;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        // A timed-out mutation has an unknown outcome: close the session instead of retrying writes.
        this.fail(new Error('Trainer operation timed out. Reconnect before trying again.'));
      }, timeout);
      this.pending.set(id, { resolve, reject, timer });
      // Windows hosts may read redirected stdin using an OEM code page. ASCII
      // JSON escapes preserve names, C# source and paths through any code page.
      const wire = JSON.stringify({ id, method, parameters }).replace(/[^\x00-\x7f]/g,
        character => '\\u' + character.charCodeAt(0).toString(16).padStart(4, '0'));
      try { this.child.stdin.write(wire + '\n'); }
      catch (error) { this.fail(error); }
    });
  }
  fail(error) {
    if (this.closed) return;
    this.closed = true;
    for (const item of this.pending.values()) { clearTimeout(item.timer); item.reject(error); }
    this.pending.clear(); this.emit('disconnected', error.message);
    void this.close().catch(error => this.emit('diagnostic', error.message));
  }
  close() {
    if (this.closePromise) return this.closePromise;
    this.closePromise = this.stop();
    this.fail(new Error('Trainer connection is closed. Reconnect to start a new session.'));
    return this.closePromise;
  }
  async waitForExit(timeout) {
    if (this.exited) return true;
    let timer;
    try {
      return await Promise.race([this.exitPromise.then(() => true), new Promise(resolve => { timer = setTimeout(() => resolve(false), timeout); })]);
    } finally { clearTimeout(timer); }
  }
  async stop() {
    // EOF lets the host dispose its workers and release the target lease first.
    this.child.stdin.end();
    if (!await this.waitForExit(this.shutdownTimeout)) {
      this.child.kill();
      if (!await this.waitForExit(this.killTimeout)) throw new Error('The previous trainer runtime could not be stopped. Close the launcher before reconnecting.');
    }
    this.lines.close();
  }
}
module.exports = { WorkerBridge };
