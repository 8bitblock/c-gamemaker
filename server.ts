import fs from 'node:fs';
import path from 'node:path';
import express, { type Request, type Response } from 'express';
import { createSeededWorkspaceState, type StudioChannel } from './src/TrainerStudio.Launcher/host/studio-state.ts';

const APP_TITLE = 'Trainer Studio';
const APP_DESCRIPTION =
  'Game library and C# trainer authoring workspace featuring Trainer Launcher, Trainer Maker with Monaco Editor, ElectUI themes, and the 190-module interactive catalog.';

const ROOT_DIR = process.cwd();
const LAUNCHER_ROOT = path.join(ROOT_DIR, 'src/TrainerStudio.Launcher');
const HOST_BRIDGE_ROOT = path.join(LAUNCHER_ROOT, 'host');
const MONACO_ROOT = path.join(ROOT_DIR, 'node_modules/monaco-editor');
const GUIDE_HTML_PATH = path.join(ROOT_DIR, 'docs/trainer-module-guide.html');

function escapeHtmlAttr(value: string): string {
  return value.replace(/&/g, '&amp;').replace(/"/g, '&quot;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

function transformLauncherHtml(rawHtml: string): string {
  let html = rawHtml;
  // Upgrade strict Electron CSP so browser fetch/SSE, base href, ElectUI dynamic inline styles, and docked overlay iframe work safely
  html = html.replace(
    /<meta http-equiv="Content-Security-Policy"[^>]*>/i,
    `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; connect-src 'self'; frame-src 'self'; base-uri 'self'; form-action 'none'">`
  );
  html = html.replace(/<title>[\s\S]*?<\/title>/i, `<title>${APP_TITLE}</title>`);
  const headInjection = [
    `<base href="/renderer/">`,
    `<meta name="description" content="${escapeHtmlAttr(APP_DESCRIPTION)}">`,
    `<meta property="og:title" content="${escapeHtmlAttr(APP_TITLE)}">`,
    `<meta property="og:description" content="${escapeHtmlAttr(APP_DESCRIPTION)}">`,
    `<link rel="stylesheet" href="/host-bridge/host.css">`,
    `<script src="/host-bridge/launcher-bridge.js"></script>`
  ].join('\n  ');
  html = html.replace(/(<meta name="viewport"[^>]*>)/i, `$1\n  ${headInjection}`);
  return html;
}

function transformMakerHtml(rawHtml: string): string {
  let html = rawHtml;
  html = html.replace(
    /<meta http-equiv="Content-Security-Policy"[^>]*>/i,
    `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; worker-src 'self' blob:; connect-src 'self'; base-uri 'self'; form-action 'none'">`
  );
  html = html.replace(/<title>[\s\S]*?<\/title>/i, `<title>${APP_TITLE} — Trainer Maker</title>`);
  const headInjection = [
    `<base href="/maker/">`,
    `<meta name="description" content="${escapeHtmlAttr(APP_DESCRIPTION)}">`,
    `<meta property="og:title" content="${escapeHtmlAttr(APP_TITLE)}">`,
    `<meta property="og:description" content="${escapeHtmlAttr(APP_DESCRIPTION)}">`,
    `<meta name="viewport" content="width=device-width, initial-scale=1">`,
    `<link rel="stylesheet" href="/host-bridge/host.css">`,
    `<script src="/host-bridge/maker-bridge.js"></script>`
  ].join('\n  ');
  html = html.replace(/(<meta charset="utf-8">)/i, `$1\n  ${headInjection}`);
  return html;
}

function transformGuideHtml(rawHtml: string): string {
  const navBar = `<div style="background:#161616;border-bottom:1px solid rgba(255,255,255,0.1);padding:8px 20px;display:flex;align-items:center;gap:14px;font-family:system-ui,-apple-system,sans-serif;font-size:12px;color:#ededed;"><strong style="letter-spacing:0.02em;">Trainer Studio</strong><a href="/" style="color:#d4d4d4;text-decoration:none;padding:3px 8px;border-radius:5px;border:1px solid rgba(255,255,255,0.14);">← Trainer Launcher</a><a href="/maker/" style="color:#d4d4d4;text-decoration:none;padding:3px 8px;border-radius:5px;border:1px solid rgba(255,255,255,0.14);">Trainer Maker</a><span style="color:#9ca3af;margin-left:auto;">Interactive 190-Module Reference</span></div>`;
  return rawHtml.replace(/<body([^>]*)>/i, `<body$1>${navBar}`);
}

export function createStudioApp(options?: { persistPath?: string | null }) {
  const defaultPersistPath = options && 'persistPath' in options
    ? options.persistPath
    : path.join(ROOT_DIR, '.trainer-studio-data', 'workspace-state.json');
  const workspace = createSeededWorkspaceState({ persistPath: defaultPersistPath });
  const app = express();

  app.use(express.json({ limit: '4mb' }));

  const launcherHtmlRaw = fs.readFileSync(path.join(LAUNCHER_ROOT, 'renderer/index.html'), 'utf8');
  const makerHtmlRaw = fs.readFileSync(path.join(LAUNCHER_ROOT, 'maker/index.html'), 'utf8');
  const guideHtmlRaw = fs.readFileSync(GUIDE_HTML_PATH, 'utf8');

  const launcherHtml = transformLauncherHtml(launcherHtmlRaw);
  const makerHtml = transformMakerHtml(makerHtmlRaw);
  const guideHtml = transformGuideHtml(guideHtmlRaw);

  // Server-Sent Events stream for real-time Launcher & Maker notifications
  app.get('/api/events', (req: Request, res: Response) => {
    const channelParam = String(req.query.channel || 'launcher');
    const channel: StudioChannel = channelParam === 'maker' ? 'maker' : 'launcher';

    res.setHeader('Content-Type', 'text/event-stream');
    res.setHeader('Cache-Control', 'no-cache, no-transform');
    res.setHeader('Connection', 'keep-alive');
    res.flushHeaders?.();

    res.write(': connected\n\n');

    const unsubscribe = workspace.subscribe(event => {
      if (event.channel === channel) {
        res.write(`data: ${JSON.stringify(event)}\n\n`);
      }
    });

    const heartbeat = setInterval(() => {
      res.write(': ping\n\n');
    }, 20000);

    req.on('close', () => {
      clearInterval(heartbeat);
      unsubscribe();
    });
  });

  // Launcher RPC endpoints
  app.post('/api/launcher/:method', (req: Request, res: Response) => {
    try {
      const method = String(req.params.method || '');
      const payload = req.body && typeof req.body === 'object' ? (req.body as Record<string, unknown>) : {};
      const response = workspace.invokeLauncher(method, payload);
      res.json(response);
    } catch (error) {
      res.status(400).json({
        error: error instanceof Error ? error.message : String(error)
      });
    }
  });

  // Maker RPC endpoints
  app.post('/api/maker/invoke', async (req: Request, res: Response) => {
    try {
      const method = String(req.body?.method || '');
      const parameters =
        req.body?.parameters && typeof req.body.parameters === 'object'
          ? (req.body.parameters as Record<string, unknown>)
          : {};
      const response = await workspace.invokeMakerAsync(method, parameters);
      res.json(response);
    } catch (error) {
      res.status(400).json({
        error: error instanceof Error ? error.message : String(error)
      });
    }
  });

  app.get('/api/maker/icon/:projectId', (req: Request, res: Response) => {
    const icon = workspace.getProjectIcon(String(req.params.projectId || ''));
    res.json({ icon });
  });

  app.get('/api/maker/presets', (_req: Request, res: Response) => {
    res.json({ executables: workspace.getPresetExecutables() });
  });

  app.get('/api/artifacts/:id', (req: Request, res: Response) => {
    const artifact = workspace.getArtifact(String(req.params.id || ''));
    if (!artifact) {
      res.status(404).json({ error: 'Artifact not found or expired.' });
      return;
    }
    res.setHeader('Content-Type', artifact.contentType);
    res.setHeader('Content-Disposition', `attachment; filename="${artifact.fileName}"`);
    res.send(artifact.content);
  });

  // HTML page entry points
  app.get(['/', '/renderer', '/renderer/', '/renderer/index.html'], (_req: Request, res: Response) => {
    res.setHeader('Content-Type', 'text/html; charset=utf-8');
    res.send(launcherHtml);
  });

  app.get(['/maker', '/maker/', '/maker/index.html'], (req: Request, res: Response) => {
    if (req.path === '/maker') {
      const qs = req.originalUrl.includes('?') ? req.originalUrl.slice(req.originalUrl.indexOf('?')) : '';
      res.redirect(302, `/maker/${qs}`);
      return;
    }
    res.setHeader('Content-Type', 'text/html; charset=utf-8');
    res.send(makerHtml);
  });

  app.get(['/guide', '/docs/trainer-module-guide.html'], (_req: Request, res: Response) => {
    res.setHeader('Content-Type', 'text/html; charset=utf-8');
    res.send(guideHtml);
  });

  // Static asset directories
  app.use('/host-bridge', express.static(HOST_BRIDGE_ROOT));
  app.use('/renderer', express.static(path.join(LAUNCHER_ROOT, 'renderer')));
  app.use('/maker', express.static(path.join(LAUNCHER_ROOT, 'maker')));
  app.use('/shared', express.static(path.join(LAUNCHER_ROOT, 'shared')));
  app.use('/drawing', express.static(path.join(LAUNCHER_ROOT, 'drawing')));
  app.use('/node_modules/monaco-editor', express.static(MONACO_ROOT));

  return { app, workspace };
}

const isMain = import.meta.url === `file://${process.argv[1]}` || process.argv[1]?.endsWith('server.ts');

if (isMain) {
  const port = Number(process.env.PORT) || 3000;
  const { app } = createStudioApp();
  app.listen(port, '0.0.0.0', () => {
    console.log(`Trainer Studio running at http://0.0.0.0:${port}`);
  });
}
