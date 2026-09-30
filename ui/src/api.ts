// Client for WebHost.cs. The WebView2 shell sets the session cookie, so plain same-origin
// fetch/EventSource calls are authenticated; the host rejects anything without it.
import { useSyncExternalStore } from 'react';

export type ServerState = 'stopped' | 'starting' | 'running' | 'external' | 'crashed' | 'busy';

// Contracts.cs: StateDto.
export type LauncherState = {
  version: string;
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
};

// needsBuild: the page offers "Install & build"; restartSuggested / serviceApply: after saving settings.
export type OpResult = { ok: boolean; error: string | null; needsBuild: boolean; restartSuggested: boolean; message: string | null; serviceApply: boolean };
export type Settings = { repoPath: string; nodePath: string; port: number; allowLan: boolean; autoStartServer: boolean; runAtLogin: boolean };
export type NodeInfo = { found: boolean; path: string | null; version: string | null; supported: boolean };
export type UpdateCheck = { ok: boolean; error: string | null; behind: number; commits: string[] };
export type PathResult = { path: string | null };
export type LogEntry = { time: string; message: string };
// seq is assigned here, in arrival order, so rows keep a stable key while old ones scroll off.
export type LogLine = LogEntry & { seq: number };
export type Operation = { name: string; state: 'started' | 'succeeded' | 'failed'; message: string | null };

async function request<T>(method: 'GET' | 'POST' | 'PUT', path: string, body?: unknown): Promise<T> {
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

// ── Live events: one EventSource per page, shared by every hook. ──

type Store = { state: LauncherState | null; operation: Operation | null; connected: boolean; lines: LogLine[] };

const maxLines = 3000;
let store: Store = { state: null, operation: null, connected: false, lines: [] };
const listeners = new Set<() => void>();
let source: EventSource | null = null;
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

function connect() {
  if (source) return;
  source = new EventSource('/api/events');
  // On every (re)connect the host replays its log backlog, so start from empty.
  source.onopen = () => {
    pending = [];
    update({ connected: true, lines: [] });
  };
  source.onerror = () => update({ connected: false }); // EventSource reconnects on its own.
  source.addEventListener('state', event => update({ state: JSON.parse(event.data) }));
  source.addEventListener('operation', event => update({ operation: JSON.parse(event.data) }));
  source.addEventListener('log', event => {
    pending.push({ ...(JSON.parse(event.data) as LogEntry), seq: seq++ });
    frame ||= requestAnimationFrame(flushLines);
  });
  source.addEventListener('log-clear', () => {
    pending = [];
    update({ lines: [] });
  });
}

function subscribe(listener: () => void) {
  connect();
  listeners.add(listener);
  return () => void listeners.delete(listener);
}

export function useLauncher<T>(select: (store: Store) => T): T {
  return useSyncExternalStore(subscribe, () => select(store));
}
