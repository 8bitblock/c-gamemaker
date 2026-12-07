'use strict';

(() => {
  const labels = {
    stopped: ['HUSTLE is closed', 'Launch HUSTLE and attach'],
    unmanaged: ['HUSTLE needs a trainer session', 'Restart HUSTLE and attach'],
    starting: ['Trainer session starting', 'Connect when ready'],
    ready: ['HUSTLE session ready', 'Attach to HUSTLE'],
    multiple: ['Multiple HUSTLE processes', 'Check HUSTLE processes']
  };
  function identity(session) {
    if (!Number.isSafeInteger(session?.processId) || session.processId <= 0 ||
        typeof session.startTimeUtcTicks !== 'string' || !/^[1-9]\d{0,18}$/.test(session.startTimeUtcTicks))
      throw new Error('Refresh the HUSTLE session to identify the running game.');
    return { processId: session.processId, startTimeUtcTicks: session.startTimeUtcTicks };
  }

  window.createHustleSession = ({ inspect, start, attach, changed }) => {
    let owner = null, version = 0, session = null, error = '', pending = null, operation = null, dialog = null, stage = '';
    function select(next) {
      if (owner === next) return;
      version++; owner = next; session = pending = operation = null; stage = error = '';
      if (dialog?.open) dialog.close();
      changed();
      if (owner) void refresh();
    }
    function refresh() {
      if (!owner || operation) return Promise.resolve();
      if (pending) return pending;
      const id = owner, revision = version;
      const request = Promise.resolve().then(() => inspect(id)).then(value => {
        if (revision === version && !operation) { session = value; error = value ? '' : 'HUSTLE session information is unavailable.'; changed(); }
      }, problem => {
        if (revision === version && !operation) { session = null; error = problem.message || String(problem); changed(); }
      }).finally(() => { if (pending === request) pending = null; });
      return pending = request;
    }
    function confirmRestart(pid) {
      const prompt = document.createElement('dialog');
      prompt.id = 'hustle-restart-dialog'; prompt.setAttribute('aria-labelledby', 'hustle-restart-title');
      const title = document.createElement('h2'); title.id = 'hustle-restart-title'; title.textContent = 'Restart HUSTLE with trainer support?';
      const message = document.createElement('p');
      message.textContent = `HUSTLE (PID ${pid}) will be asked to close normally. Save your progress or finish your match first. The trainer will reopen HUSTLE and attach when it is ready.`;
      const buttons = document.createElement('div'); buttons.className = 'dialog-actions row end';
      const keep = document.createElement('button'); keep.type = 'button'; keep.className = 'button subtle'; keep.textContent = 'Keep game open';
      const restart = document.createElement('button'); restart.type = 'button'; restart.className = 'button primary'; restart.textContent = 'Restart and attach';
      buttons.append(keep, restart); prompt.append(title, message, buttons); document.body.append(prompt); dialog = prompt;
      return new Promise(resolve => {
        keep.onclick = () => prompt.close(); restart.onclick = () => prompt.close('restart');
        prompt.addEventListener('close', () => { if (dialog === prompt) dialog = null; prompt.remove(); resolve(prompt.returnValue === 'restart'); }, { once: true });
        prompt.showModal(); keep.focus();
      });
    }
    async function connect() {
      if (!owner || operation) return;
      const id = owner, revision = ++version, marker = {};
      const current = () => version === revision && owner === id && operation === marker;
      pending = null; operation = marker; stage = 'Checking HUSTLE…'; changed();
      try {
        let found = await inspect(id);
        if (!current()) return;
        if (!found || !Object.hasOwn(labels, found.state)) throw new Error('HUSTLE session information is unavailable.');
        session = found; error = ''; changed();
        if (found.state === 'multiple') throw new Error(found.message || 'Leave one HUSTLE process running, then check again.');
        if (found.state !== 'ready') {
          let options = {};
          if (found.state === 'unmanaged') {
            const game = identity(found);
            stage = ''; changed();
            if (!await confirmRestart(game.processId) || !current()) return;
            options = { ...game, closeExisting: true };
          }
          stage = found.state === 'unmanaged' ? 'Restarting HUSTLE…' : 'Waiting for HUSTLE…'; changed();
          found = await start(id, options);
          if (!current()) return;
          session = found;
          if (found?.state !== 'ready') throw new Error(found?.message || 'The HUSTLE session is not ready.');
        }
        stage = 'Attaching to HUSTLE…'; changed();
        await attach(id, identity(found));
        if (current()) return true;
      } finally {
        if (current()) { operation = null; stage = ''; changed(); void refresh(); }
      }
    }
    return {
      select, refresh, connect,
      get id() { return owner; },
      get button() { return stage || labels[session?.state]?.[1] || 'Check HUSTLE session'; },
      get status() { return stage || labels[session?.state]?.[0] || (error ? 'HUSTLE session unavailable' : 'Checking HUSTLE session…'); },
      get message() { return error || session?.message || ''; },
      readyFor(pid, ticks) { return session?.state === 'ready' && Number.isSafeInteger(pid) && session.processId === pid &&
        (ticks == null || String(ticks) === session.startTimeUtcTicks); }
    };
  };
})();
