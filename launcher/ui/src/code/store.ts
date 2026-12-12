// The Code pane's client: launcher endpoints under /api/code (CodeApi.cs), OpenCode's API through /api/code/oc, and the live
// socket that carries the launcher's status and OpenCode's session events.
import { useSyncExternalStore } from 'react';

export type CodeStatus = {
  agent: 'stopped' | 'starting' | 'running' | 'failed';
  agentError: string | null;
  agentVersion: string | null;
  agentExe: string | null;
  gatewayRunning: boolean;
  gatewayPort: number;
  gatewayError: string | null;
  fetching: boolean;
  revision: number;
  connected: number;
  modelsOn: number;
  modelsOff: number;
  defaultModel: string;
  fallbackModels: string[];
  projects: string[];
  opencodePath: string;
  busySessions: string[];
  permissionMode: 'ask' | 'auto' | 'bypass';
};

export type ProviderModel = {
  id: string;
  name: string;
  context: number | null;
  output: number | null;
  vision: boolean;
  free: boolean;
  router: boolean;
  health: 'good' | 'fair' | 'poor' | 'unknown';
  uptime: number | null;
  score: number | null;
  on: boolean;
};

export type Provider = {
  id: string;
  name: string;
  kind: 'freellmapi' | 'openrouter' | 'openai';
  baseUrl: string;
  keyHint: string | null;
  hasKey: boolean;
  needsKey: boolean;
  enabled: boolean;
  freeOnly: boolean;
  connected: boolean;
  fetching: boolean;
  error: string | null;
  fetchedAt: string | null;
  onCount: number;
  removable: boolean;
  keysUrl: string | null;
  note: string | null;
  models: ProviderModel[];
};

export type Providers = { providers: Provider[] };

// CodeModel (ModelFetcher.cs): what the composer's picker offers. key = "lt-<provider>/<model>".
export type PickerModel = {
  key: string;
  providerId: string;
  providerName: string;
  id: string;
  name: string;
  context: number | null;
  vision: boolean;
  free: boolean;
  router: boolean;
  health: string;
  score: number | null;
};

export type OpResult = { ok: boolean; error: string | null; message: string | null };

// ── OpenCode shapes (v2 API) ──

export type Session = {
  id: string;
  title?: string;
  model?: { id: string; providerID: string };
  outcome?: string;
  time: { created: number; updated: number; busy?: number; idle?: number };
  location?: { directory: string };
  tokens?: { input: number; output: number; reasoning: number };
  cost?: number;
  permissions?: { action: string; resource: string; effect: 'allow' | 'ask' | 'deny' }[];
};

export type ToolContent = { type: string; text?: string };
export type ToolPart = {
  type: 'tool';
  id: string;
  name: string;
  state: {
    status: 'streaming' | 'running' | 'completed' | 'error';
    input?: Record<string, unknown>;
    content?: ToolContent[];
    metadata?: Record<string, unknown>;
    error?: { message: string };
  };
};
export type TextPart = { type: 'text'; text: string };
export type ReasoningPart = { type: 'reasoning'; text: string };
export type Part = ToolPart | TextPart | ReasoningPart | { type: string; [key: string]: unknown };

export type Message =
  | { id: string; type: 'user'; text: string; files?: { name?: string; mime: string }[]; time: { created: number } }
  | {
      id: string;
      type: 'assistant';
      time: { created: number; completed?: number };
      model?: { id: string; providerID: string };
      content: Part[];
      finish?: string;
      error?: { message: string };
      retry?: { attempt: number; error: { message: string } };
      tokens?: { input: number; output: number };
    }
  | { id: string; type: 'idle'; outcome: 'succeeded' | 'failed' | 'interrupted'; error?: { message: string; status?: number }; time: { created: number } }
  | { id: string; type: 'shell'; command: string; status: string; exit?: number | null; time: { created: number } }
  | { id: string; type: 'synthetic'; text: string; description?: string; time: { created: number } }
  | { id: string; type: string; time: { created: number }; [key: string]: unknown };

export type PermissionRequest = {
  id: string;
  sessionID: string;
  action: string;
  resources: string[];
  save?: string[];
  message?: string;
  metadata?: { files?: { file: string; patch: string; status: string; additions: number; deletions: number }[] };
};

export type OcEvent = { id: string; type: string; created?: number; data: Record<string, unknown> };

// ── HTTP ──

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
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
    // Not JSON.
  }
  if (!response.ok) {
    const error = data as { error?: string | { message?: string }; message?: string } | null;
    const message = typeof error?.error === 'string' ? error.error : error?.error?.message ?? error?.message;
    throw new Error(message ?? `HTTP ${response.status}`);
  }
  return data as T;
}

export const code = {
  get: <T>(path: string) => call<T>('GET', '/api/code' + path),
  post: <T = OpResult>(path: string, body: unknown = {}) => call<T>('POST', '/api/code' + path, body),
  put: <T = OpResult>(path: string, body: unknown) => call<T>('PUT', '/api/code' + path, body),
  del: <T = OpResult>(path: string) => call<T>('DELETE', '/api/code' + path),
};

/** OpenCode's API through the launcher's proxy. */
export const oc = {
  get: <T>(path: string) => call<T>('GET', '/api/code/oc' + path),
  post: <T>(path: string, body?: unknown) => call<T>('POST', '/api/code/oc' + path, body),
  patch: <T>(path: string, body: unknown) => call<T>('PATCH', '/api/code/oc' + path, body),
  del: <T>(path: string) => call<T>('DELETE', '/api/code/oc' + path),
};

export const splitModel = (key: string) => {
  const slash = key.indexOf('/');
  return { providerID: key.slice(0, slash), id: key.slice(slash + 1) };
};

// ── Live socket ──

type Store = { status: CodeStatus | null; connected: boolean };
let store: Store = { status: null, connected: false };
const listeners = new Set<() => void>();
const eventListeners = new Set<(event: OcEvent) => void>();
let socket: WebSocket | null = null;
let retry = 0;
let retryTimer = 0;

function update(patch: Partial<Store>) {
  store = { ...store, ...patch };
  for (const listener of listeners) listener();
}

function connect() {
  if (socket || retryTimer) return;
  const ws = new WebSocket(`ws://${location.host}/api/code/live`);
  socket = ws;
  ws.onopen = () => {
    retry = 0;
    update({ connected: true });
  };
  ws.onmessage = message => {
    try {
      const { type, data } = JSON.parse(message.data as string) as { type: string; data: unknown };
      if (type === 'status') update({ status: data as CodeStatus });
      else if (type === 'oc') for (const listener of eventListeners) listener(data as OcEvent);
    } catch {
      // Ignore malformed messages.
    }
  };
  ws.onclose = () => {
    if (socket !== ws) return;
    socket = null;
    update({ connected: false });
    retryTimer = window.setTimeout(() => {
      retryTimer = 0;
      connect();
    }, Math.min(5000, 400 * 2 ** retry++));
  };
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  connect();
  return () => listeners.delete(listener);
}

export function useCode<T>(select: (store: Store) => T): T {
  return useSyncExternalStore(subscribe, () => select(store));
}

export function onOcEvent(listener: (event: OcEvent) => void) {
  eventListeners.add(listener);
  connect();
  return () => {
    eventListeners.delete(listener);
  };
}

// ── Formatting ──

export function tokens(n: number | null | undefined) {
  if (!n) return '';
  if (n >= 1_000_000) return `${+(n / 1_000_000).toFixed(n % 1_000_000 ? 1 : 0)}M`;
  if (n >= 1000) return `${Math.round(n / 1000)}K`;
  return String(n);
}

export function ago(ms: number) {
  const s = Math.max(0, (Date.now() - ms) / 1000);
  if (s < 60) return 'baru saja';
  if (s < 3600) return `${Math.floor(s / 60)} mnt lalu`;
  if (s < 86400) return `${Math.floor(s / 3600)} jam lalu`;
  return `${Math.floor(s / 86400)} hari lalu`;
}

export const baseName = (path: string) => path.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || path;
