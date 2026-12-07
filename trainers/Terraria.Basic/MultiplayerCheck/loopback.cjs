'use strict';
const assert = require('node:assert/strict');
const { execFileSync, spawn } = require('node:child_process');
const { randomUUID } = require('node:crypto');
const fs = require('node:fs');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const { setTimeout: delay } = require('node:timers/promises');

async function until(check, message, timeout = 45000) {
  const end = Date.now() + timeout;
  do {
    const value = await check();
    if (value) return value;
    await delay(100);
  } while (Date.now() < end);
  throw Error(message);
}

async function freeLocalPort() {
  const socket = net.createServer();
  await new Promise((resolve, reject) => socket.once('error', reject).listen(0, '127.0.0.1', resolve));
  const port = socket.address().port;
  await new Promise(resolve => socket.close(resolve));
  return String(port);
}

function compileObserver(folder, executable) {
  const windows = process.env.WINDIR;
  const gac = path.join(windows, 'Microsoft.NET', 'assembly', 'GAC_32');
  const refs = [];
  for (const name of fs.readdirSync(gac).filter(n => n.startsWith('Microsoft.Xna.Framework'))) {
    for (const version of fs.readdirSync(path.join(gac, name))) {
      const assembly = path.join(gac, name, version, name + '.dll');
      if (fs.existsSync(assembly)) refs.push('/r:' + assembly);
    }
  }
  execFileSync(path.join(windows, 'Microsoft.NET', 'Framework', 'v4.0.30319', 'csc.exe'), [
    '/nologo', '/target:library', '/out:' + path.join(folder, 'ReviewFixture.dll'),
    '/r:' + executable, '/r:System.Web.Extensions.dll', ...refs, path.join(__dirname, 'Fixture.cs')
  ], { windowsHide: true, stdio: 'inherit' });
}

async function withWorld(game, world, player, singlePlayer, run) {
  if (process.platform !== 'win32') throw Error('The Terraria fixture requires Windows and XNA 4.');
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'TrainerStudio-Terraria-MP-'));
  const processes = {};
  const log = { client: '', server: '' };
  const at = (role, file) => path.join(root, role, file);
  const junctions = [];
  let port, password;
  const stop = () => {
    for (const child of Object.values(processes))
      if (child.exitCode === null && !child.signalCode && child.pid) child.kill();
  };

  function start(role) {
    const server = role === 'server';
    const executable = at(role, server ? 'TerrariaServer.exe' : 'Terraria.exe');
    const folder = path.dirname(executable);
    fs.mkdirSync(folder);
    for (const file of ['TerrariaServer.exe', 'Microsoft.Xna.Framework.Content.Pipeline.dll', 'Microsoft.Xna.Framework.Video.dll',
      'ReLogic.Native.dll', 'steam_api.dll', 'CUESDK_2015.dll', 'LogitechLedEnginesWrapper.dll', 'nfd.dll']) {
      fs.copyFileSync(path.join(game, file), path.join(folder, file));
    }
    if (!server) {
      fs.copyFileSync(path.join(game, 'Terraria.exe'), executable);
      fs.copyFileSync(path.join(game, 'steam_appid.txt'), path.join(folder, 'steam_appid.txt'));
    }
    const content = path.join(folder, 'Content');
    fs.symlinkSync(path.join(game, 'Content'), content, 'junction');
    junctions.push(content);
    compileObserver(folder, executable);
    const save = path.join(root, role + '-saves');
    fs.mkdirSync(save);
    let args = ['-savedirectory', save];
    if (!singlePlayer) args.push('-port', port, '-pass', password);
    if (server) {
      const copy = path.join(save, 'test.wld');
      fs.copyFileSync(world, copy);
      args.push('-world', copy, '-worldpath', save, '-banlist', path.join(save, 'banlist.txt'),
        '-ip', '127.0.0.1', '-maxplayers', '1', '-noupnp');
    } else {
      fs.mkdirSync(path.join(save, 'Players'));
      fs.copyFileSync(player, path.join(save, 'Players', 'test.plr'));
      fs.writeFileSync(path.join(save, 'config.json'), JSON.stringify({
        Language: 'en-US', Fullscreen: false, DisplayWidth: 800, DisplayHeight: 600,
        VolumeMusic: 0, VolumeSound: 0, VolumeAmbient: 0, CloudSavingDefault: false
      }));
      if (singlePlayer) {
        fs.mkdirSync(path.join(save, 'Worlds'));
        fs.copyFileSync(world, path.join(save, 'Worlds', 'test.wld'));
      } else args.push('-join', '127.0.0.1');
    }
    // The process-scoped observer leaves the executable and startup config exactly as the trainer expects.
    const child = spawn(executable, args, { cwd: folder, windowsHide: true, stdio: 'pipe', env: {
      ...process.env, APPDOMAIN_MANAGER_ASM: 'ReviewFixture, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null',
      APPDOMAIN_MANAGER_TYPE: 'Fixture'
    } });
    processes[role] = child;
    child.on('error', err => { log[role] += String(err); });
    const append = chunk => { log[role] = (log[role] + chunk).slice(-8192); };
    child.stdout.on('data', append);
    child.stderr.on('data', append);
    child.stdin.on('error', () => {});
  }

  function checkProcess(role) {
    if (processes[role].exitCode !== null || processes[role].signalCode || !processes[role].pid)
      throw Error(role + ' process exited: ' + log[role]);
    const err = at(role, 'observer-error.txt');
    if (fs.existsSync(err)) throw Error(fs.readFileSync(err, 'utf8'));
  }

  async function probe(role, ...parts) {
    const req = at(role, 'request.txt'), reply = at(role, 'reply.json');
    fs.rmSync(reply, { force: true });
    fs.writeFileSync(req + '.tmp', parts.join('|'));
    fs.renameSync(req + '.tmp', req);
    await until(() => { checkProcess(role); return fs.existsSync(reply); }, role + ' probe timed out');
    const result = JSON.parse(fs.readFileSync(reply, 'utf8').replace(/^\uFEFF/, ''));
    if (result.error) throw Error(result.error);
    return result;
  }

  process.once('SIGINT', stop);
  process.once('SIGTERM', stop);
  try {
    if (!singlePlayer) {
      port = await freeLocalPort();
      password = randomUUID();
      start('server');
      await until(() => { checkProcess('server'); return log.server.includes('Server started'); },
        'Dedicated server did not start. ' + world, 120000);
    }
    start('client');
    const select = singlePlayer ? 'single-player' : 'join';
    await until(async () => (await probe('client', select)).selected, 'Client did not reach character selection', 120000);
    await until(async () => (await probe('client', 'sample')).ready, 'Client did not enter the world', 120000);
    if (!singlePlayer) {
      const remote = await probe('server', 'sample');
      assert.equal(remote.mode, 2);
      assert.equal(remote.connected, 10, 'Dedicated server did not complete the client handshake');
      assert.equal(remote.name, 'TrainerCheck');
    }
    await probe('client', 'prepare');
    return await run({ root, target: at('client', 'Terraria.exe'), pid: processes.client.pid, probe, singlePlayer });
  } finally {
    process.removeListener('SIGINT', stop);
    process.removeListener('SIGTERM', stop);
    for (const child of Object.values(processes)) {
      if (child.exitCode === null && !child.signalCode && child.pid) {
        const exited = new Promise(resolve => child.once('exit', resolve));
        child.kill();
        await exited;
      }
    }
    // Unlink only the two game-content junctions before removing the disposable directory.
    const resolved = fs.realpathSync(root);
    assert.equal(path.dirname(resolved).toLowerCase(), fs.realpathSync(os.tmpdir()).toLowerCase());
    assert.ok(path.basename(resolved).startsWith('TrainerStudio-Terraria-MP-'));
    for (const content of junctions) fs.unlinkSync(content);
    fs.rmSync(resolved, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
  }
}

module.exports = { until, withWorld };
