// Client for WebHost.cs. The WebView2 shell sets the session cookie, so plain same-origin
// fetch/EventSource calls are authenticated; the host rejects anything without it.
import { useSyncExternalStore } from 'react';

export type ServerState = 'stopped' | 'starting' | 'running' | 'external' | 'crashed' | 'busy';

// Contracts.cs: StateDto.
export type LauncherState = {
  version: string;
  // The FreeLLMAPI release the checkout is at, from its git tags ("v0.16.27", "v0.16.27+1"); null without tags.
  upstreamVersion: string | null;
  // From the hourly background fetch or the last Check update (MainForm.Updates.cs): how many
  // commits upstream's branch is ahead, the release it is at while ahead, and when it was fetched.
  latestVersion: string | null;
  updateBehind: number;
  updateCheckedAt: string | null;
  state: ServerState;
  title: string;
  detail: string;
  running: boolean;
  canToggle: boolean;
  canRestart: boolean;
  canMaintain: boolean;
  canReload: boolean;
  port: number;
  host: string;
  allowLan: boolean;
  apiUrl: string;
  anthropicUrl: string;
  dashboardUrl: string;
  lanUrl: string | null;
  // The Server tab's status display: round trip to /v1 at the last health check (null when it
  // did not answer), and Windows' internet status (null when it cannot tell).
  apiMs: number | null;
  internet: boolean | null;
  nodeVersion: string | null;
  nodePath: string | null;
  nodeSupported: boolean;
  repoPath: string;
  repoOk: boolean;
  logVisible: boolean;
  busyTitle: string | null;
  crashCode: number | null;
  // The Windows service (MainForm.Service.cs): installed, installable from this launcher, and
  // why the installed one needs updating, if it does.
  serviceInstalled: boolean;
  serviceAvailable: boolean;
  serviceOutdated: string | null;
  // The Code pane's OpenCode agent, and why it failed.
  agent: 'stopped' | 'starting' | 'running' | 'failed';
  agentError: string | null;
};

// needsBuild: the page offers "Install & build"; restartSuggested / serviceApply: after saving settings.
export type OpResult = { ok: boolean; error: string | null; needsBuild: boolean; restartSuggested: boolean; message: string | null; serviceApply: boolean };
export type Settings = { repoPath: string; nodePath: string; port: number; allowLan: boolean; autoStartServer: boolean; runAtLogin: boolean };
export type NodeInfo = { found: boolean; path: string | null; version: string | null; supported: boolean };
// current: the release the checkout is at; latest: the one upstream's branch is at.
export type UpdateCheck = { ok: boolean; error: string | null; behind: number; commits: string[]; current: string | null; latest: string | null };
export type PathResult = { path: string | null };
export type LogEntry = { time: string; message: string };
// seq is assigned here, in arrival order, so rows keep a stable key while old ones scroll off.
export type LogLine = LogEntry & { seq: number };
export type Operation = { name: string; state: 'started' | 'succeeded' | 'failed'; message: string | null };

async function request<T>(method: 'GET' | 'POST' | 'PUT' | 'DELETE' | 'PATCH', path: string, body?: unknown): Promise<T> {
  const response = await fetch(path, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  let data: unknown = null;
  try {
    data = text ? JSON.parse(text) : null;
  } catch {
    // Not JSON: reported by status below.
  }
  if (!response.ok) throw new Error((data as { error?: string } | null)?.error ?? `HTTP ${response.status}`);
  return data as T;
}

export const get = <T>(path: string) => request<T>('GET', path);
export const post = <T = OpResult>(path: string, body: unknown = {}) => request<T>('POST', path, body);
export const put = <T = OpResult>(path: string, body: unknown) => request<T>('PUT', path, body);
export const del = <T = OpResult>(path: string) => request<T>('DELETE', path);
export const patch = <T = OpResult>(path: string, body: unknown) => request<T>('PATCH', path, body);

// WebSockets do not occupy the browser's six HTTP connections shared by all panel pages.

type Store = { state: LauncherState | null; operation: Operation | null; connected: boolean; lines: LogLine[] };

const maxLines = 3000;
let store: Store = { state: null, operation: null, connected: false, lines: [] };
const listeners = new Set<() => void>();
let socket: WebSocket | null = null;
let retry = 0;
let retryTimer = 0;
let seq = 0;
let pending: LogLine[] = [];
let frame = 0;

function update(patch: Partial<Store>) {
  store = { ...store, ...patch };
  for (const listener of listeners) listener();
}

// Log lines arrive in bursts (npm ci): append them once per frame, not once per line.
function flushLines() {
  frame = 0;
  const lines = [...store.lines, ...pending];
  pending = [];
  update({ lines: lines.length > maxLines ? lines.slice(-maxLines) : lines });
}

type LiveMessage = { type: string; data: unknown };

function handle({ type, data }: LiveMessage) {
  switch (type) {
    case 'state': update({ state: data as LauncherState }); break;
    case 'operation': update({ operation: data as Operation }); break;
    case 'log':
      pending.push({ ...(data as LogEntry), seq: seq++ });
      frame ||= requestAnimationFrame(flushLines);
      break;
    case 'log-clear':
      pending = [];
      update({ lines: [] });
      break;
  }
}

function connect() {
  if (socket || retryTimer) return;
  const ws = new WebSocket(`ws://${location.host}/api/live`);
  socket = ws;
  ws.onopen = () => {
    retry = 0;
    pending = [];
    update({ connected: true, lines: [] });
  };
  ws.onmessage = event => {
    try { handle(JSON.parse(event.data as string) as LiveMessage); }
    catch { /* Ignore malformed messages. */ }
  };
  ws.onclose = () => {
    if (socket !== ws) return;
    socket = null;
    update({ connected: false });
    retryTimer = window.setTimeout(() => {
      retryTimer = 0;
      if (listeners.size > 0) connect();
    }, Math.min(5000, 400 * 2 ** retry++));
  };
}

function disconnect() {
  window.clearTimeout(retryTimer);
  retryTimer = 0;
  const ws = socket;
  socket = null;
  ws?.close();
  update({ connected: false });
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  connect();
  return () => {
    listeners.delete(listener);
    // Allow React remounts without closing the socket. Hidden tabs retain operation results.
    setTimeout(() => { if (listeners.size === 0) disconnect(); }, 1000);
  };
}

export function useLauncher<T>(select: (store: Store) => T): T {
  return useSyncExternalStore(subscribe, () => select(store));
}
