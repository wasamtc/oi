import http from 'node:http';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

let server = null;
let bridgeFilePath = null;
let refreshTimer = null;
let disposables = [];

function getBridgeFilePath() {
  const localAppData = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
  return path.join(localAppData, 'oi', 'bridge.json');
}

function writeBridgeInfo(filePath, info) {
  const dir = path.dirname(filePath);
  fs.mkdirSync(dir, { recursive: true });
  const tmpPath = `${filePath}.${process.pid}.tmp`;
  fs.writeFileSync(tmpPath, JSON.stringify(info, null, 2), { encoding: 'utf8', mode: 0o600 });
  fs.renameSync(tmpPath, filePath);
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let size = 0;
    req.on('data', (chunk) => {
      size += chunk.length;
      if (size > 65536) {
        reject(new Error('payload_too_large'));
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });
    req.on('end', () => {
      try {
        const text = Buffer.concat(chunks).toString('utf8').trim();
        resolve(text ? JSON.parse(text) : {});
      } catch (err) {
        reject(err);
      }
    });
    req.on('error', reject);
  });
}

function sendJson(res, statusCode, payload) {
  const body = JSON.stringify(payload);
  res.writeHead(statusCode, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(body)
  });
  res.end(body);
}

function extractPathFromWorktreeId(worktreeId) {
  if (!worktreeId || typeof worktreeId !== 'string') return '';
  const idx = worktreeId.indexOf('::');
  return idx >= 0 ? worktreeId.slice(idx + 2) : '';
}

function normalizePath(p) {
  if (!p || typeof p !== 'string') return '';
  return p.replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
}

function findMatchingWorkspace(workspaces, query) {
  if (!Array.isArray(workspaces) || workspaces.length === 0) return null;

  const worktreeId = typeof query.worktreeId === 'string' ? query.worktreeId : '';
  const envName = typeof query.envName === 'string' ? query.envName : '';
  const envId = typeof query.envId === 'string' ? query.envId : '';
  const workspaceName = typeof query.workspaceName === 'string' ? query.workspaceName : '';
  const targetPath = normalizePath(extractPathFromWorktreeId(worktreeId));
  const expectedHostId = envName === 'local'
    ? 'local'
    : (envId ? `runtime:${envId}` : '');

  if (worktreeId) {
    const exact = workspaces.find((w) => w.id === worktreeId);
    if (exact) return exact;
  }

  if (expectedHostId) {
    const hostRows = workspaces.filter((w) => w.hostId === expectedHostId);
    if (worktreeId) {
      const bySuffix = hostRows.find((w) => w.id && w.id.endsWith(worktreeId));
      if (bySuffix) return bySuffix;
    }
    if (targetPath) {
      const byPath = hostRows.find((w) => normalizePath(w.path) === targetPath);
      if (byPath) return byPath;
    }
    if (workspaceName) {
      const lower = workspaceName.toLowerCase();
      const byName = hostRows.find((w) => (w.name || '').toLowerCase() === lower);
      if (byName) return byName;
    }
  }

  const wantLocal = envName === 'local';
  const filtered = envName
    ? workspaces.filter((w) => (wantLocal ? w.hostId === 'local' : w.hostId !== 'local'))
    : workspaces;

  if (worktreeId) {
    const bySuffix = filtered.find((w) => w.id && w.id.endsWith(worktreeId));
    if (bySuffix) return bySuffix;
  }
  if (targetPath) {
    const byPath = filtered.find((w) => normalizePath(w.path) === targetPath);
    if (byPath) return byPath;
  }
  if (workspaceName) {
    const lower = workspaceName.toLowerCase();
    const byName = filtered.find((w) => (w.name || '').toLowerCase() === lower);
    if (byName) return byName;
  }

  return null;
}

export default async function activate(orca) {
  const token = crypto.randomBytes(32).toString('hex');
  let cachedWorkspaces = [];
  let lastWorkspaceRefresh = 0;
  const observedById = new Map();
  let currentWorkspaceId = '';
  const workspaceWaiters = [];
  const recentEvents = [];

  try {
    await orca.host.call('statusBar.update', { id: 'oi-bridge', visible: false });
  } catch { }

  function matchesTarget(wsId, query) {
    if (!wsId) return false;
    const wt = typeof query.worktreeId === 'string' ? query.worktreeId : '';
    const wn = typeof query.workspaceName === 'string' ? query.workspaceName : '';
    if (wt && (wsId === wt || wsId.endsWith(wt))) return true;
    const tp = normalizePath(extractPathFromWorktreeId(wt));
    if (tp && normalizePath(extractPathFromWorktreeId(wsId)) === tp) return true;
    if (wn && wsId.toLowerCase().includes('/' + wn.toLowerCase())) return true;
    return false;
  }

  function recordContext(ctx) {
    if (!ctx || !ctx.workspaceId) return;
    currentWorkspaceId = ctx.workspaceId;
    observedById.set(ctx.workspaceId, {
      id: ctx.workspaceId,
      name: ctx.displayName || '',
      branch: ctx.branch || '',
      terminals: Array.isArray(ctx.terminals) ? ctx.terminals : [],
      seenAt: Date.now()
    });
    recentEvents.push({ ts: Date.now(), id: ctx.workspaceId, name: ctx.displayName || '' });
    if (recentEvents.length > 30) recentEvents.shift();

    for (let i = workspaceWaiters.length - 1; i >= 0; i--) {
      const w = workspaceWaiters[i];
      if (matchesTarget(ctx.workspaceId, w.query)) {
        workspaceWaiters.splice(i, 1);
        w.resolve({ matched: true, workspaceId: ctx.workspaceId });
      }
    }
  }

  // Read initial focused workspace
  try {
    const initCtx = await orca.host.call('workspace.readContext');
    if (initCtx) recordContext(initCtx);
  } catch { }

  async function refreshWorkspaces(force = false) {
    const now = Date.now();
    if (!force && cachedWorkspaces.length > 0 && now - lastWorkspaceRefresh < 15000) {
      return cachedWorkspaces;
    }
    try {
      const res = await orca.host.call('workspace.list', { includeStatus: false });
      if (res && Array.isArray(res.workspaces)) {
        cachedWorkspaces = res.workspaces;
        lastWorkspaceRefresh = Date.now();
      }
    } catch (err) {
      orca.log(`workspace.list failed: ${err && err.message ? err.message : String(err)}`);
    }
    return cachedWorkspaces;
  }

  refreshWorkspaces(true);

  disposables.push(
    orca.events.on('workspace.changed', (payload) => {
      if (payload && payload.context) {
        recordContext(payload.context);
      }
      if (Date.now() - lastWorkspaceRefresh > 10000) {
        refreshWorkspaces(true);
      }
    })
  );

  refreshTimer = setInterval(() => {
    refreshWorkspaces(true);
  }, 30000);
  if (refreshTimer.unref) refreshTimer.unref();

  server = http.createServer(async (req, res) => {
    const reqToken = req.headers['x-oi-token'];
    if (reqToken !== token) {
      sendJson(res, 401, { ok: false, error: 'unauthorized' });
      return;
    }

    const urlObj = new URL(req.url || '/', 'http://127.0.0.1');

    if (req.method === 'GET' && urlObj.pathname === '/health') {
      sendJson(res, 200, {
        ok: true,
        pid: process.pid,
        workspaces: cachedWorkspaces.length,
        observed: observedById.size
      });
      return;
    }

    if (req.method === 'GET' && urlObj.pathname === '/workspaces') {
      const list = await refreshWorkspaces(true);
      sendJson(res, 200, {
        ok: true,
        currentWorkspaceId,
        workspaces: list,
        observed: Array.from(observedById.values()),
        recentEvents
      });
      return;
    }

    if (req.method === 'POST' && urlObj.pathname === '/wait-workspace') {
      const t0 = Date.now();
      try {
        const body = await readJsonBody(req);
        const timeoutMs = Math.max(100, Math.min(2500, Number(body.timeoutMs) || 1200));
        if (matchesTarget(currentWorkspaceId, body)) {
          sendJson(res, 200, { ok: true, matched: true, already: true, workspaceId: currentWorkspaceId, ms: 0 });
          return;
        }
        const result = await new Promise((resolve) => {
          const entry = { query: body, resolve: null };
          const timer = setTimeout(() => {
            const idx = workspaceWaiters.indexOf(entry);
            if (idx >= 0) workspaceWaiters.splice(idx, 1);
            resolve({ matched: false, workspaceId: currentWorkspaceId });
          }, timeoutMs);
          entry.resolve = (val) => {
            clearTimeout(timer);
            resolve(val);
          };
          workspaceWaiters.push(entry);
        });
        sendJson(res, 200, {
          ok: true,
          matched: result.matched,
          already: false,
          workspaceId: result.workspaceId,
          ms: Date.now() - t0
        });
      } catch (err) {
        sendJson(res, 500, { ok: false, error: err && err.message ? err.message : String(err), ms: Date.now() - t0 });
      }
      return;
    }

    if (req.method === 'POST' && urlObj.pathname === '/focus') {
      const t0 = Date.now();
      try {
        const body = await readJsonBody(req);
        const terminalHandle = typeof body.terminalHandle === 'string' ? body.terminalHandle : '';
        const worktreeId = typeof body.worktreeId === 'string' ? body.worktreeId : '';
        const envId = typeof body.envId === 'string' ? body.envId : '';
        const title = typeof body.title === 'string' ? body.title : '';
        const workspaceName = typeof body.workspaceName === 'string' ? body.workspaceName : '';

        // 1. Direct terminal.focus by handle (desktop-direct, ~5-15ms)
        if (terminalHandle) {
          try {
            const fRes = await orca.host.call('terminal.focus', { terminalId: terminalHandle });
            if (fRes && fRes.focused) {
              sendJson(res, 200, { ok: true, method: 'terminal.focus:direct', ms: Date.now() - t0 });
              return;
            }
          } catch { }
        }

        // 2. Match in cached workspace.list (refresh once on miss)
        let workspaces = await refreshWorkspaces(false);
        let ws = findMatchingWorkspace(workspaces, body);
        if (!ws) {
          workspaces = await refreshWorkspaces(true);
          ws = findMatchingWorkspace(workspaces, body);
        }

        // 3. Also check observed workspace.changed contexts (by id or suffix or name)
        let observed = null;
        if (!ws && observedById.size > 0) {
          if (worktreeId && observedById.has(worktreeId)) {
            observed = observedById.get(worktreeId);
          } else {
            for (const entry of observedById.values()) {
              if (worktreeId && entry.id.endsWith(worktreeId)) {
                observed = entry;
                break;
              }
              if (workspaceName && entry.name.toLowerCase() === workspaceName.toLowerCase()) {
                observed = entry;
                break;
              }
            }
          }
        }

        const targetWorkspaceId = ws ? ws.id : (observed ? observed.id : '');

        if (targetWorkspaceId) {
          if (body.kind === 'terminal') {
            try {
              const tList = await orca.host.call('terminal.list', { workspaceId: targetWorkspaceId });
              const terminals = (tList && Array.isArray(tList.terminals) && tList.terminals.length > 0)
                ? tList.terminals
                : (observed ? observed.terminals : []);
              if (terminals.length > 0) {
                let match = null;
                if (terminalHandle) match = terminals.find((t) => t.id === terminalHandle);
                if (!match && title) {
                  const lowerTitle = title.toLowerCase();
                  match = terminals.find((t) => (t.title || '').toLowerCase() === lowerTitle)
                    || terminals.find((t) => (t.title || '').toLowerCase().includes(lowerTitle));
                }
                if (!match && terminals.length === 1) match = terminals[0];
                if (match) {
                  const fRes = await orca.host.call('terminal.focus', { terminalId: match.id });
                  if (fRes && fRes.focused) {
                    sendJson(res, 200, {
                      ok: true,
                      method: 'terminal.focus',
                      workspaceId: targetWorkspaceId,
                      terminalId: match.id,
                      ms: Date.now() - t0
                    });
                    return;
                  }
                }
              }
            } catch { }
          }

          await orca.host.call('workspace.open', { workspaceId: targetWorkspaceId });
          sendJson(res, 200, {
            ok: true,
            method: 'workspace.open',
            workspaceId: targetWorkspaceId,
            ms: Date.now() - t0
          });
          return;
        }

        // 4. Last-chance direct workspace.open attempt with worktreeId / runtime-qualified id
        const candidates = [];
        if (worktreeId) candidates.push(worktreeId);
        if (envId && worktreeId) candidates.push(`runtime:${envId}::${worktreeId}`);
        for (const cand of candidates) {
          try {
            await orca.host.call('workspace.open', { workspaceId: cand });
            sendJson(res, 200, {
              ok: true,
              method: 'workspace.open:direct',
              workspaceId: cand,
              ms: Date.now() - t0
            });
            return;
          } catch { }
        }

        sendJson(res, 404, { ok: false, error: 'workspace_not_found', ms: Date.now() - t0 });
      } catch (err) {
        sendJson(res, 500, {
          ok: false,
          error: err && err.message ? err.message : String(err),
          ms: Date.now() - t0
        });
      }
      return;
    }

    sendJson(res, 404, { ok: false, error: 'not_found' });
  });

  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => resolve());
  });

  const addr = server.address();
  const port = typeof addr === 'object' && addr ? addr.port : 0;
  bridgeFilePath = getBridgeFilePath();
  writeBridgeInfo(bridgeFilePath, {
    port,
    token,
    pid: process.pid,
    startedAt: Date.now()
  });

  disposables.push(
    orca.panels.handle('oi.ping', () => ({
      ok: true,
      port,
      pid: process.pid,
      workspaces: cachedWorkspaces.length,
      observed: observedById.size
    }))
  );

  orca.log(`oi-bridge listening on 127.0.0.1:${port}`);
}

export async function deactivate() {
  if (refreshTimer) {
    clearInterval(refreshTimer);
    refreshTimer = null;
  }
  for (const d of disposables) {
    try {
      if (d && typeof d.dispose === 'function') d.dispose();
    } catch { }
  }
  disposables = [];

  if (server) {
    try {
      await new Promise((resolve) => server.close(() => resolve()));
    } catch { }
    server = null;
  }

  if (bridgeFilePath) {
    try {
      if (fs.existsSync(bridgeFilePath)) {
        const raw = JSON.parse(fs.readFileSync(bridgeFilePath, 'utf8'));
        if (raw && raw.pid === process.pid) {
          fs.unlinkSync(bridgeFilePath);
        }
      }
    } catch { }
    bridgeFilePath = null;
  }
}
