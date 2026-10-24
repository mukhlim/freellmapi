import { afterAll, beforeAll, expect, test } from 'bun:test';
import { JSDOM } from 'jsdom'; // Already provided by the monorepo's devDependencies.
import { act } from 'react';
import { createRoot, type Root } from 'react-dom/client';
import { Controls } from '../src/Controls';
import { post } from '../src/api';

const dom = new JSDOM('<div id="root"></div>', { url: 'http://127.0.0.1:50123/controls/launcher', pretendToBeVisual: true });
const initialState = {
  version: 'test', state: 'running', title: 'Running', running: true,
  serviceInstalled: true, serviceAvailable: true, serviceOutdated: 'New service available.', busyTitle: null,
};
let liveState: object = initialState;
let replay: object | null = null;
let reply: (response: Response) => void;
let serviceRequests = 0;
let root: Root;

class LiveSocket {
  static all: LiveSocket[] = [];
  onopen?: () => void;
  onmessage?: (event: { data: string }) => void;
  onclose?: () => void;
  constructor(readonly url: string) {
    LiveSocket.all.push(this);
    queueMicrotask(() => {
      this.onopen?.();
      this.emit('state', liveState);
      if (replay) this.emit('operation', replay);
    });
  }
  emit(type: string, data: unknown) { this.onmessage?.({ data: JSON.stringify({ type, data }) }); }
  close() { this.onclose?.(); }
}

const latestSocket = () => LiveSocket.all.at(-1)!;
const button = (label: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === label)!;
const page = () => document.body.textContent ?? '';
const accepted = () => Response.json({ ok: true, error: null, needsBuild: false, message: null });

beforeAll(async () => {
  for (const [name, value] of Object.entries({
    window: dom.window, document: dom.window.document, location: dom.window.location,
    navigator: dom.window.navigator, HTMLElement: dom.window.HTMLElement,
    getComputedStyle: dom.window.getComputedStyle.bind(dom.window),
    WebSocket: LiveSocket, IS_REACT_ACT_ENVIRONMENT: true,
    EventSource: class { constructor() { throw new Error('Live events must not occupy an HTTP connection.'); } },
    fetch: (url: string) => {
      if (url === '/api/service/install') {
        serviceRequests++;
        return new Promise<Response>(resolve => { reply = resolve; });
      }
      return Promise.resolve(accepted());
    },
  })) Object.defineProperty(globalThis, name, { configurable: true, writable: true, value });
  root = createRoot(document.getElementById('root')!);
  await act(async () => { root.render(<Controls tab="launcher" />); });
});

afterAll(async () => {
  await act(async () => { root.unmount(); });
  await new Promise(resolve => setTimeout(resolve, 1100));
  dom.window.close();
});

test('keeps action requests available while the panel listens over WebSocket', async () => {
  expect(latestSocket().url).toBe('ws://127.0.0.1:50123/api/live');
  expect(button('Update').disabled).toBe(false);
  const result = await post('/api/log/visible', { visible: false });
  expect(result.ok).toBe(true);
});

test('shows sending, running, and failed results, retaining the failure after closing its dialog', async () => {
  await act(async () => { button('Update').click(); });
  expect(serviceRequests).toBe(1);
  expect(page()).toContain('Mengirim permintaan perubahan service');
  expect(button('Update').disabled).toBe(true);

  await act(async () => {
    reply(accepted());
    latestSocket().emit('operation', { name: 'Update service', state: 'started', message: null });
    liveState = { ...initialState, state: 'busy', busyTitle: 'Update service' };
    latestSocket().emit('state', liveState);
  });
  expect(page()).toContain('Update service sedang berjalan');

  await act(async () => {
    latestSocket().emit('operation', { name: 'Update service', state: 'failed', message: 'Admin rights (UAC) ditolak.' });
    liveState = initialState;
    latestSocket().emit('state', liveState);
  });
  expect(document.querySelector('[role="dialog"]')?.textContent).toContain('Admin rights (UAC) ditolak.');
  await act(async () => { button('OK').click(); });
  expect(document.querySelector('[role="alert"]')?.textContent).toContain('Admin rights (UAC) ditolak.');
  expect(button('Update').disabled).toBe(false);
});

test('shows a completed service result replayed after a live reconnect', async () => {
  await act(async () => { button('Update').click(); });
  expect(document.querySelector('[role="alert"]')).toBeNull();
  await act(async () => {
    reply(accepted());
    latestSocket().emit('operation', { name: 'Update service', state: 'started', message: null });
    latestSocket().close();
  });
  liveState = { ...initialState, serviceOutdated: null };
  replay = { name: 'Update service', state: 'succeeded', message: 'Service berhasil diperbarui.' };
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 500)); });
  expect(LiveSocket.all.length).toBe(2);
  expect(document.querySelector('[role="dialog"]')?.textContent).toContain('Service berhasil diperbarui.');
  await act(async () => { button('OK').click(); });
  expect(document.querySelector('[role="status"]')?.textContent).toContain('Service berhasil diperbarui.');
  expect(button('Update').disabled).toBe(false);
});
