import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { flushSync } from 'react-dom';
import { FileDiff, FileText, FolderOpen, FolderPlus, Image, Menu, Paperclip, Search, X, RotateCw, MessageSquarePlus, Play, RefreshCw, Send, Settings2, Square, Trash2 } from 'lucide-react';
import { Conversation, Patch, PermissionCard, type Streaming } from './Chat';
import { SettingsDialog } from './Settings';
import { caretLine } from './caret';
import { ago, baseName, code, oc, onOcEvent, splitModel, tokens, useCode, type Message, type OcEvent, type PermissionRequest, type PickerModel, type Session } from './store';
import { DEFAULT_PERMISSION_MODE, modeOf, PERMISSION_MODES, permissionRules, type PermissionMode } from './permissions';
import { Badge, Combo, HealthDot } from './widgets';


const PICK_FOLDER = '\u0000pick';

type Attachment = { name: string; mime: string; size: number; uri: string };
const MAX_ATTACHMENT = 10 * 1024 * 1024;
const fileSize = (bytes: number) => (bytes < 1024 ? `${bytes} B` : bytes < 1024 * 1024 ? `${Math.round(bytes / 1024)} KB` : `${(bytes / 1024 / 1024).toFixed(1)} MB`);

const SIDEBAR_MIN = 160;
const SIDEBAR_MAX = 480;
const SIDEBAR_DEFAULT = 230;

export function Code() {
  const status = useCode(s => s.status);
  const live = useCode(s => s.connected);
  const [settings, setSettings] = useState<{ open: boolean; provider?: string }>({ open: false });
  const [project, setProject] = useState<string | null>(null);
  const [sessions, setSessions] = useState<Session[]>([]);
  const [sessionId, setSessionId] = useState<string | null>(null);
  const [messages, setMessages] = useState<Message[]>([]);
  const [streaming, setStreaming] = useState<Streaming>({});
  const [permissions, setPermissions] = useState<PermissionRequest[]>([]);
  const [models, setModels] = useState<PickerModel[]>([]);
  const [sessionModels, setSessionModels] = useState<Record<string, string>>({});
  const [model, setModel] = useState<string | null>(null);
  const [draft, setDraft] = useState('');
  // The session sidebar, shown or hidden from the hamburger; remembered per viewer (a convenience, so storage may fail).
  const [sidebar, setSidebar] = useState(() => {
    try {
      return localStorage.getItem('code.sidebar') !== 'hidden';
    } catch {
      return true;
    }
  });
  // Its width, set by dragging the splitter on its right edge (double-click: back to the default).
  const [sidebarWidth, setSidebarWidth] = useState(() => {
    try {
      const saved = Number(localStorage.getItem('code.sidebarWidth'));
      return saved >= SIDEBAR_MIN && saved <= SIDEBAR_MAX ? saved : SIDEBAR_DEFAULT;
    } catch {
      return SIDEBAR_DEFAULT;
    }
  });
  const saveSidebarWidth = (width: number) => {
    try {
      localStorage.setItem('code.sidebarWidth', String(width));
    } catch {
      /* not remembered */
    }
  };
  const dragSidebar = (down: React.PointerEvent<HTMLDivElement>) => {
    if (down.button !== 0) return;
    down.preventDefault();
    const handle = down.currentTarget;
    handle.setPointerCapture(down.pointerId);
    const startX = down.clientX;
    const startWidth = sidebarWidth;
    let width = startWidth;
    document.body.classList.add('resizing-x');
    const move = (e: PointerEvent) => {
      width = Math.round(Math.min(SIDEBAR_MAX, Math.max(SIDEBAR_MIN, startWidth + e.clientX - startX)));
      setSidebarWidth(width);
    };
    const up = () => {
      handle.removeEventListener('pointermove', move);
      handle.removeEventListener('pointerup', up);
      handle.removeEventListener('pointercancel', up);
      document.body.classList.remove('resizing-x');
      saveSidebarWidth(width);
    };
    handle.addEventListener('pointermove', move);
    handle.addEventListener('pointerup', up);
    handle.addEventListener('pointercancel', up);
  };
  const toggleSidebar = () =>
    setSidebar(open => {
      try {
        localStorage.setItem('code.sidebar', open ? 'hidden' : 'shown');
      } catch {
        /* not remembered */
      }
      return !open;
    });
  // Files going with the next prompt, read in as data URLs (OpenCode stores them inline with the message).
  const [attachments, setAttachments] = useState<Attachment[]>([]);
  const picker = useRef<HTMLInputElement>(null);
  const [error, setError] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const [showChanges, setShowChanges] = useState(false);
  const [sessionQuery, setSessionQuery] = useState('');
  const [changes, setChanges] = useState<{ file: string; patch: string; additions: number; deletions: number; status: string }[]>([]);
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null);
  const scroller = useRef<HTMLDivElement>(null);
  const stick = useRef(true);
  const sessionRef = useRef<string | null>(null);
  sessionRef.current = sessionId;

  const running = status?.agent === 'running';
  const busy = !!sessionId && !!status?.busySessions.includes(sessionId);

  // The composer starts one line high and grows with its text (wrapped lines included) up to 12 lines, then scrolls.
  const composer = useRef<HTMLTextAreaElement>(null);
  useLayoutEffect(() => {
    const el = composer.current;
    if (!el) return;
    const max = 12 * 20;
    el.style.height = 'auto';
    el.style.height = `${Math.min(el.scrollHeight, max)}px`;
    el.style.overflowY = el.scrollHeight > max ? 'auto' : 'hidden';
  }, [draft]);

  // Sent prompts, most recent first, kept by the launcher (code.json) so they survive a restart.
  // Arrow up on the composer's first visual line recalls an older one, arrow down on its last line a newer one;
  // past the newest, the text that was being typed comes back. Editing a recalled prompt makes it the typed text.
  const [history, setHistory] = useState<string[]>([]);
  const historyAt = useRef(-1);
  const typed = useRef('');
  useEffect(() => {
    void code.get<string[]>('/prompt-history').then(setHistory).catch(() => {});
  }, []);
  const recall = (e: React.KeyboardEvent<HTMLTextAreaElement>) => {
    const up = e.key === 'ArrowUp';
    if ((!up && e.key !== 'ArrowDown') || e.shiftKey || e.altKey || e.ctrlKey || e.metaKey || e.nativeEvent.isComposing) return;
    const el = e.currentTarget;
    if (el.selectionStart !== el.selectionEnd) return;
    const line = caretLine(el);
    if (up ? !line.first : !line.last) return;
    let at = historyAt.current;
    if (up ? at + 1 >= history.length : at < 0) return; // nothing further: the caret just moves to the start / end
    if (up && at < 0) typed.current = draft;
    at += up ? 1 : -1;
    historyAt.current = at;
    e.preventDefault();
    flushSync(() => setDraft(at < 0 ? typed.current : history[at]));
    // Up leaves the caret at the start and down at the end, so holding the key keeps walking the history.
    const pos = up ? 0 : el.value.length;
    el.setSelectionRange(pos, pos);
    el.scrollTop = up ? 0 : el.scrollHeight;
  };

  // ── Project ──
  useEffect(() => setSessionQuery(''), [project]);
  useEffect(() => {
    if (!project && status?.projects.length) setProject(status.projects[0]);
  }, [status?.projects, project]);

  const chooseProject = async (value: string) => {
    if (value === PICK_FOLDER) {
      const picked = await code.post<{ path: string | null }>('/project/pick');
      if (picked.path) setProject(picked.path);
      return;
    }
    await code.post('/project/use', { path: value });
    setProject(value);
  };

  // ── Models ──
  useEffect(() => {
    void code.get<PickerModel[]>('/models').then(setModels).catch(() => {});
  }, [status?.revision]);
  // Fetching from the providers happens only here (and in Settings): there is no timer.
  const [refreshing, setRefreshing] = useState(false);
  const refreshModels = async () => {
    setRefreshing(true);
    setError(null);
    try {
      await code.post('/providers/fetch-all');
      setModels(await code.get<PickerModel[]>('/models'));
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setRefreshing(false);
    }
  };
  useEffect(() => {
    void code.get<Record<string, string>>('/session-models').then(setSessionModels).catch(() => {});
  }, []);

  // ── Sessions ──
  const loadSessions = useCallback(async () => {
    if (!project || !running) return;
    try {
      const result = await oc.get<{ data: Session[] }>(`/api/session?limit=80&directory=${encodeURIComponent(project)}`);
      const same = (a: string | undefined) => (a ?? '').replace(/[\\/]+$/, '').toLowerCase() === project.replace(/[\\/]+$/, '').toLowerCase();
      setSessions(result.data.filter(s => !s.location || same(s.location.directory)).sort((a, b) => b.time.updated - a.time.updated));
    } catch (e) {
      setError((e as Error).message);
    }
  }, [project, running]);

  useEffect(() => {
    setSessions([]);
    setSessionId(null);
    void loadSessions();
  }, [loadSessions]);

  // ── Messages of the open session ──
  const loadMessages = useCallback(async (id: string) => {
    try {
      const result = await oc.get<{ data: Message[] }>(`/api/session/${id}/message?limit=200&order=desc`); // the newest 200 (OpenCode's maximum page)
      if (sessionRef.current !== id) return;
      const list = [...result.data].sort((a, b) => a.time.created - b.time.created || a.id.localeCompare(b.id));
      setMessages(list);
      // Text that has arrived in full no longer needs its streamed copy.
      setStreaming(current => {
        const next = { ...current };
        for (const m of list) if (m.type === 'assistant' && (m as { time: { completed?: number } }).time.completed) delete next[m.id];
        return next;
      });
    } catch (e) {
      setError((e as Error).message);
    }
  }, []);

  const loadPermissions = useCallback(async (id: string) => {
    try {
      const result = await oc.get<{ data: PermissionRequest[] }>(`/api/session/${id}/permission`);
      if (sessionRef.current === id) setPermissions(result.data);
    } catch {
      setPermissions([]);
    }
  }, []);

  const loadChanges = useCallback(async (id: string) => {
    try {
      // Every turn of the session, not only the newest (the endpoint's default): from the first user message to the last.
      const turn = (order: 'asc' | 'desc') => oc.get<{ data: { id: string }[] }>(`/api/session/${id}/message?type=user&limit=1&order=${order}`).then(r => r.data[0]?.id);
      const [from, to] = await Promise.all([turn('asc'), turn('desc')]);
      const range = from && to ? `?from=${from}&to=${to}` : '';
      const result = await oc.get<{ data: typeof changes }>(`/api/session/${id}/diff${range}`);
      if (sessionRef.current === id) setChanges(result.data);
    } catch {
      setChanges([]);
    }
  }, []);

  useEffect(() => {
    setMessages([]);
    setStreaming({});
    setPermissions([]);
    setChanges([]);
    stick.current = true;
    if (!sessionId || !running) return;
    void loadMessages(sessionId);
    void loadPermissions(sessionId);
    void loadChanges(sessionId);
  }, [sessionId, running, loadMessages, loadPermissions, loadChanges]);

  // The session's model, else the last one used, else the default.
  useEffect(() => {
    const session = sessions.find(s => s.id === sessionId);
    const fromSession = session?.model ? `${session.model.providerID}/${session.model.id}` : null;
    const wanted = (sessionId && sessionModels[sessionId]) || fromSession || model || status?.defaultModel || null;
    if (wanted && wanted !== model) setModel(wanted);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sessionId, sessions, sessionModels, status?.defaultModel]);

  // The permission mode shown: the open session's own, else the one a new session starts with.
  const [permissionMode, setPermissionMode] = useState<PermissionMode>(DEFAULT_PERMISSION_MODE);
  useEffect(() => {
    const session = sessions.find(s => s.id === sessionId);
    setPermissionMode((session && modeOf(session.permissions)) || status?.permissionMode || DEFAULT_PERMISSION_MODE);
  }, [sessionId, sessions, status?.permissionMode]);

  // ── Live events ──
  const refetch = useRef<{ messages: number; sessions: number }>({ messages: 0, sessions: 0 });
  useEffect(
    () =>
      onOcEvent((event: OcEvent) => {
        const data = event.data ?? {};
        const sid = data.sessionID as string | undefined;
        const current = sessionRef.current;
        if (event.type === 'session.text.delta' || event.type === 'session.reasoning.delta') {
          if (sid !== current) return;
          const id = data.assistantMessageID as string;
          const field = event.type === 'session.text.delta' ? 'text' : 'reasoning';
          setStreaming(s => {
            const prev = s[id] ?? { text: '', reasoning: '' };
            return { ...s, [id]: { ...prev, [field]: prev[field] + (data.delta as string) } };
          });
          return;
        }
        if (event.type === 'permission.asked' && sid === current) {
          setPermissions(p => [...p.filter(x => x.id !== (data.id as string)), data as unknown as PermissionRequest]);
          return;
        }
        if (event.type === 'permission.replied') {
          setPermissions(p => p.filter(x => x.id !== (data.requestID as string)));
          return;
        }
        if (/^session\.(created|renamed|deleted|execution\.)/.test(event.type) || event.type === 'location.shutdown') {
          window.clearTimeout(refetch.current.sessions);
          refetch.current.sessions = window.setTimeout(() => void loadSessions(), 300);
        }
        if (sid && sid === current && /^session\.(step\.ended|tool\.|inbox\.delivered|execution\.)/.test(event.type)) {
          window.clearTimeout(refetch.current.messages);
          refetch.current.messages = window.setTimeout(() => {
            void loadMessages(sid);
            if (event.type.startsWith('session.execution.')) void loadChanges(sid);
          }, 200);
        }
      }),
    [loadMessages, loadSessions, loadChanges],
  );

  // Follow the bottom while the user is there.
  useEffect(() => {
    const el = scroller.current;
    if (el && stick.current) el.scrollTop = el.scrollHeight;
  }, [messages, streaming, permissions]);

  // ── Actions ──
  const chooseModel = async (key: string) => {
    setModel(key);
    if (!sessionId) {
      await code.put('/settings', { defaultModel: key }).catch(() => {});
      return;
    }
    setSessionModels(m => ({ ...m, [sessionId]: key }));
    await code.put('/session-model', { sessionId, model: key }).catch(() => {});
    try {
      await oc.post(`/api/session/${sessionId}/model`, { model: splitModel(key) });
    } catch (e) {
      setError('Model tidak bisa diganti: ' + (e as Error).message);
    }
  };

  // A new mode is also the one new sessions start with; the open session switches at once.
  const choosePermission = async (mode: PermissionMode) => {
    setPermissionMode(mode);
    void code.put('/settings', { permissionMode: mode }).catch(() => {});
    if (!sessionId) return;
    const rules = permissionRules(mode);
    try {
      await oc.patch(`/api/session/${sessionId}`, { permissions: rules });
      setSessions(list => list.map(s => (s.id === sessionId ? { ...s, permissions: rules } : s)));
      // Bypass never asks, so what is already waiting goes ahead too.
      if (mode === 'bypass') for (const p of permissions) void reply(p, 'once');
    } catch (e) {
      setError('Mode izin tidak bisa diganti: ' + (e as Error).message);
    }
  };

  const attach = async (files: FileList | File[] | null) => {
    const list = [...(files ?? [])];
    if (!list.length) return;
    const tooBig = list.filter(f => f.size > MAX_ATTACHMENT);
    if (tooBig.length) setError(`Terlalu besar (maks ${MAX_ATTACHMENT / 1024 / 1024} MB per file): ${tooBig.map(f => f.name).join(', ')}`);
    const read = await Promise.all(
      list
        .filter(f => f.size <= MAX_ATTACHMENT)
        .map(
          f =>
            new Promise<Attachment>((resolve, reject) => {
              const reader = new FileReader();
              reader.onload = () => resolve({ name: f.name || 'clipboard', mime: f.type, size: f.size, uri: reader.result as string });
              reader.onerror = () => reject(reader.error);
              reader.readAsDataURL(f);
            }),
        ),
    );
    setAttachments(a => [...a, ...read.filter(r => !a.some(x => x.name === r.name && x.size === r.size))]);
    composer.current?.focus();
  };

  const send = async () => {
    const text = draft.trim();
    if ((!text && !attachments.length) || !project || !running || sending) return;
    setSending(true);
    setError(null);
    try {
      let id = sessionId;
      if (!id) {
        const created = await oc.post<{ data: Session }>('/api/session', {
          location: { directory: project },
          ...(model ? { model: splitModel(model) } : {}),
          permissions: permissionRules(permissionMode),
        });
        id = created.data.id;
        sessionRef.current = id;
        setSessionId(id);
        if (model) {
          setSessionModels(m => ({ ...m, [id!]: model }));
          void code.put('/session-model', { sessionId: id, model });
        }
        void loadSessions();
      }
      const files = attachments.map(a => ({ uri: a.uri, name: a.name }));
      if (text) {
        setHistory(h => [text, ...h.filter(p => p !== text)]);
        void code.post<string[]>('/prompt-history', { text }).then(setHistory).catch(() => {});
      }
      historyAt.current = -1;
      typed.current = '';
      setDraft('');
      setAttachments([]);
      stick.current = true;
      await oc.post(`/api/session/${id}/prompt`, { text, ...(files.length ? { files } : {}) });
      void loadMessages(id);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setSending(false);
    }
  };

  const stop = async () => {
    if (!sessionId) return;
    try {
      await oc.post(`/api/session/${sessionId}/interrupt`);
    } catch (e) {
      setError((e as Error).message);
    }
  };

  const reply = async (request: PermissionRequest, decision: 'once' | 'always' | 'reject') => {
    try {
      await oc.post(`/api/session/${request.sessionID}/permission/${request.id}/reply`, { decision });
      setPermissions(p => p.filter(x => x.id !== request.id));
    } catch (e) {
      setError((e as Error).message);
    }
  };

  const removeSession = async (id: string) => {
    setConfirmDelete(null);
    try {
      await oc.del(`/api/session/${id}`);
      if (sessionId === id) setSessionId(null);
      void loadSessions();
    } catch (e) {
      setError((e as Error).message);
    }
  };

  // ── Pickers ──
  const projectItems = useMemo(
    () => (status?.projects ?? []).map(p => ({ value: p, label: baseName(p), hint: p })),
    [status?.projects],
  );

  const modelItems = useMemo(
    () =>
      models.map(m => ({
        value: m.key,
        label: m.name,
        group: m.providerName,
        search: m.id,
        // Health leads the row, left of the name; a model without it keeps the empty cell.
        lead: m.health !== 'unknown' ? <HealthDot health={m.health} /> : null,
        badges: (
          // Fixed columns (context, free, kind): an empty cell keeps its width, so every row lines up.
          <span className="model-cols">
            <span>{m.context ? <Badge tone="mono">{tokens(m.context)}</Badge> : null}</span>
            <span>{m.free && <Badge tone="good">Free</Badge>}</span>
            <span>{m.router ? <Badge tone="accent">Router</Badge> : m.vision ? <Badge>Vision</Badge> : null}</span>
          </span>
        ),
      })),
    [models],
  );

  const session = sessions.find(s => s.id === sessionId);
  const sessionNeedle = sessionQuery.trim().toLowerCase();
  const shownSessions = sessionNeedle
    ? sessions.filter(s => `${s.title ?? ''} ${s.model?.id ?? ''}`.toLowerCase().includes(sessionNeedle))
    : sessions;
  const headerZoom = useNativeHeaderZoom();

  return (
    <div className="@container relative flex h-full flex-col bg-code text-fg">
      {/* Top bar: styled like the browser header over the dashboard (frameless buttons, then the project as the "address"). */}
      <header className="navbar" style={{ zoom: headerZoom }}>
        <button
          type="button"
          className="nav-icon nav-square"
          title={sidebar ? 'Sembunyikan daftar session' : 'Tampilkan daftar session'}
          aria-label="Daftar session"
          aria-pressed={sidebar}
          onClick={toggleSidebar}
        >
          <Menu size={18} strokeWidth={1.7} />
        </button>
        <button type="button" className="nav-icon" title="Pilih folder untuk project baru" onClick={() => void chooseProject(PICK_FOLDER)}>
          <FolderPlus size={18} strokeWidth={1.7} />
          <span>New Project</span>
        </button>
        <button type="button" className="nav-icon" title="Mulai session baru di folder ini" disabled={!project || !running} onClick={() => setSessionId(null)}>
          <MessageSquarePlus size={18} strokeWidth={1.7} />
          <span>Session baru</span>
        </button>
        <AgentButton />
        <Combo
          className="combo-pill mx-1.5 min-w-0 flex-1"
          value={project}
          items={projectItems}
          onChange={value => void chooseProject(value)}
          placeholder="Pilih folder project…"
          renderValue={item =>
            item && project ? (
              <span>
                {project.slice(0, project.length - item.label.length)}
                <span className="text-white">{item.label}</span>
              </span>
            ) : undefined
          }
          footer={close => (
            <button
              type="button"
              className="btn btn-sm combo-footer-btn"
              title="Pilih folder untuk project baru"
              onClick={() => {
                close();
                void chooseProject(PICK_FOLDER);
              }}
            >
              <FolderPlus size={14} />
              New Project…
            </button>
          )}
        />
        <button type="button" className="nav-icon" title="Buka folder project di Explorer" disabled={!project} onClick={() => project && void code.post('/open-folder', { path: project })}>
          <FolderOpen size={18} strokeWidth={1.7} />
          <span>Open Folder</span>
        </button>
        <button type="button" className="nav-icon" onClick={() => setSettings({ open: true })} title="Providers, model, OpenCode">
          <Settings2 size={18} strokeWidth={1.7} />
          <span>Settings</span>
        </button>
      </header>

      <div className="flex min-h-0 flex-1">
        {/* Sessions */}
        <aside className={`code-sidebar relative ${sidebar ? 'flex' : 'hidden'} shrink-0 flex-col border-r border-line`} style={{ width: sidebarWidth }}>
          <div
            className="splitter-x"
            role="separator"
            aria-orientation="vertical"
            aria-label="Lebar daftar session"
            aria-valuenow={sidebarWidth}
            aria-valuemin={SIDEBAR_MIN}
            aria-valuemax={SIDEBAR_MAX}
            tabIndex={0}
            title="Geser untuk mengubah lebar (klik dua kali: lebar awal)"
            onPointerDown={dragSidebar}
            onDoubleClick={() => {
              setSidebarWidth(SIDEBAR_DEFAULT);
              saveSidebarWidth(SIDEBAR_DEFAULT);
            }}
            onKeyDown={e => {
              const step = e.key === 'ArrowLeft' ? -16 : e.key === 'ArrowRight' ? 16 : 0;
              if (!step) return;
              e.preventDefault();
              const width = Math.min(SIDEBAR_MAX, Math.max(SIDEBAR_MIN, sidebarWidth + step));
              setSidebarWidth(width);
              saveSidebarWidth(width);
            }}
          />
          {/* Same height as the session header beside it, so the two lines up. */}
          <div className="flex h-9 shrink-0 items-center border-b border-line px-2">
            <label className="flex h-[26px] w-full min-w-0 items-center gap-1.5 rounded-[6px] border border-edge bg-black px-2 text-fg-3 focus-within:border-edge-hover">
              <Search size={13} className="shrink-0" />
              <input
                className="min-w-0 flex-1 bg-transparent text-[12px] text-fg outline-none placeholder:text-fg-3"
                placeholder="Cari session…"
                aria-label="Cari session"
                value={sessionQuery}
                disabled={!project}
                onChange={e => setSessionQuery(e.target.value)}
                onKeyDown={e => {
                  if (e.key === 'Escape' && sessionQuery) {
                    e.preventDefault();
                    e.stopPropagation();
                    setSessionQuery('');
                  }
                }}
              />
              {sessionQuery && (
                <button type="button" className="grid size-4 shrink-0 place-items-center rounded hover:text-fg" title="Hapus pencarian" onClick={() => setSessionQuery('')}>
                  <X size={12} />
                </button>
              )}
            </label>
          </div>
          <div className="min-h-0 flex-1 overflow-y-auto p-2">
            {shownSessions.length === 0 && (
              <div className="px-2 py-4 text-[12px] text-fg-3">
                {!project ? 'Pilih folder project dulu.' : sessions.length === 0 ? 'Belum ada session di folder ini.' : 'Tidak ada session yang cocok.'}
              </div>
            )}
            {shownSessions.map(s => (
              <div
                key={s.id}
                role="button"
                tabIndex={0}
                aria-label={`Session ${s.title || 'baru'}`}
                aria-current={s.id === sessionId || undefined}
                className={`side-item group ${s.id === sessionId ? 'selected' : ''}`}
                onClick={() => setSessionId(s.id)}
                onKeyDown={e => {
                  if (e.target === e.currentTarget && (e.key === 'Enter' || e.key === ' ')) {
                    e.preventDefault();
                    setSessionId(s.id);
                  }
                }}
              >
                {status?.busySessions.includes(s.id) ? <span className="size-2 shrink-0 animate-pulse rounded-full bg-warn" /> : <span className="size-2 shrink-0 rounded-full bg-transparent" />}
                <div className="min-w-0 flex-1">
                  <div className="truncate text-[12.5px] font-semibold">{s.title || 'Session baru'}</div>
                  <div className="truncate text-[10.5px] text-fg-3">{ago(s.time.updated)}{s.model ? ` · ${s.model.id}` : ''}</div>
                </div>
                {confirmDelete === s.id ? (
                  <button type="button" className="btn btn-sm btn-danger h-6! px-2!" onClick={e => { e.stopPropagation(); void removeSession(s.id); }}>
                    Hapus
                  </button>
                ) : (
                  <button type="button" className="hidden size-6 shrink-0 place-items-center rounded text-fg-3 group-focus-within:grid group-hover:grid hover:text-[#ff9a94]" title="Hapus session"
                    onClick={e => { e.stopPropagation(); setConfirmDelete(s.id); }}>
                    <Trash2 size={13} />
                  </button>
                )}
              </div>
            ))}
          </div>
        </aside>

        {/* Conversation */}
        <main className="flex min-w-0 flex-1 flex-col">
          {/* Always shown, a new session included, so it stays level with the sidebar's search header. */}
          <div className="flex h-9 shrink-0 items-center gap-2 border-b border-line px-4 text-[12px] text-fg-3">
            <span className="truncate font-semibold text-fg-2">{session ? session.title || 'Session' : 'Session baru'}</span>
            {session?.tokens?.input ? <span>· {tokens(session.tokens.input)} in · {tokens(session.tokens.output)} out</span> : null}
            <button type="button" className={`log-action ml-auto w-auto! ${showChanges && session ? 'text-fg!' : ''}`} disabled={!session} onClick={() => setShowChanges(s => !s)} title="File yang diubah session ini">
              <FileDiff size={13} /> Changes {session && changes.length ? `(${changes.length})` : ''}
            </button>
            <button type="button" className="log-action w-auto!" disabled={!session} onClick={() => { if (session) { void loadMessages(session.id); void loadChanges(session.id); } }} title="Muat ulang">
              <RefreshCw size={13} />
            </button>
          </div>
          <div className="flex min-h-0 flex-1">
            <div ref={scroller} className="min-w-0 flex-1 overflow-y-auto px-5 py-4" onScroll={e => { const el = e.currentTarget; stick.current = el.scrollHeight - el.scrollTop - el.clientHeight < 40; }}>
              <div className="mx-auto flex max-w-[900px] flex-col gap-4">
                <Banners onSettings={provider => setSettings({ open: true, provider })} />
                {!sessionId && running && project && (
                  <div className="mt-10 text-center text-fg-3">
                    <div className="text-[18px] font-bold text-fg-2">{baseName(project)}</div>
                    <div className="mt-1 text-[12.5px]">Tulis instruksi di bawah untuk mulai session baru.{' '}
                      {permissionMode === 'ask' ? 'Edit file dan command selalu minta izin dulu.' : permissionMode === 'auto' ? 'Mode Auto: hanya command yang sangat berbahaya yang minta izin.' : 'Mode Bypass: agent tidak pernah minta izin.'}
                    </div>
                  </div>
                )}
                <Conversation messages={messages} streaming={streaming} />
                {permissions.map(p => (
                  <PermissionCard key={p.id} request={p} onReply={decision => void reply(p, decision)} />
                ))}
                {busy && permissions.length === 0 && <div className="flex items-center gap-2 text-[12px] text-fg-3"><span className="size-2 animate-pulse rounded-full bg-warn" /> Agent bekerja…</div>}
                {error && (
                  <div className="rounded-[8px] border border-bad/50 bg-bad/10 px-3 py-2 text-[12.5px] text-[#ffb4ae] select-text" onClick={() => setError(null)} title="Klik untuk tutup">
                    {error}
                  </div>
                )}
              </div>
            </div>
            {showChanges && session && (
              <aside className="flex w-[42%] max-w-[420px] min-w-[240px] shrink-0 flex-col gap-2 overflow-y-auto border-l border-line p-3">
                <div className="text-[12.5px] font-bold text-fg-2">Changes</div>
                {changes.length === 0 && (
                  <div className="text-[12px] leading-relaxed text-fg-3">
                    Belum ada file yang diubah. OpenCode melacak perubahan lewat git: file yang di-gitignore tidak muncul di sini.
                  </div>
                )}
                {changes.map(c => (
                  <div key={c.file} className="flex flex-col gap-1">
                    <div className="font-mono text-[11.5px] text-fg-2">{c.file} <span className="text-good">+{c.additions}</span> <span className="text-bad">-{c.deletions}</span></div>
                    <Patch patch={c.patch} />
                  </div>
                ))}
              </aside>
            )}
          </div>

          {/* Composer */}
          <div className="shrink-0 p-3">
            <div
              className="composer-box mx-auto flex max-w-[700px] flex-col gap-2 rounded-[16px] border-2 border-edge bg-black p-2 opacity-55 transition-opacity duration-150 hover:opacity-75 focus-within:opacity-100"
              onDragOver={e => {
                if (e.dataTransfer.types.includes('Files')) e.preventDefault();
              }}
              onDrop={e => {
                if (!e.dataTransfer.files.length) return;
                e.preventDefault();
                void attach(e.dataTransfer.files);
              }}
            >
              {attachments.length > 0 && (
                <div className="flex flex-wrap gap-1.5 px-1 pt-0.5">
                  {attachments.map((a, i) => (
                    <span key={a.name + i} className="attach-chip" title={`${a.name} · ${fileSize(a.size)}`}>
                      {a.mime.startsWith('image/') ? <Image size={13} /> : <FileText size={13} />}
                      <span className="max-w-[220px] truncate">{a.name}</span>
                      <span className="text-fg-3">{fileSize(a.size)}</span>
                      <button type="button" className="attach-remove" aria-label={`Lepas ${a.name}`} onClick={() => setAttachments(list => list.filter((_, j) => j !== i))}>
                        <X size={12} />
                      </button>
                    </span>
                  ))}
                </div>
              )}
              <input
                ref={picker}
                type="file"
                multiple
                hidden
                onChange={e => {
                  void attach(e.target.files);
                  e.target.value = '';
                }}
              />
              <textarea
                ref={composer}
                className="composer w-full bg-transparent px-1 text-[13.5px] leading-[20px] text-fg outline-none placeholder:text-fg-3"
                rows={1}
                placeholder={!project ? 'Pilih folder project dulu…' : running ? 'Minta agent mengerjakan sesuatu… (Enter kirim, Shift+Enter baris baru)' : 'OpenCode belum running…'}
                value={draft}
                disabled={!project || !running}
                onChange={e => {
                  historyAt.current = -1;
                  setDraft(e.target.value);
                }}
                onPaste={e => {
                  // Pasted files (a screenshot, files copied in Explorer) become attachments; pasted text stays text.
                  if (!e.clipboardData.files.length) return;
                  e.preventDefault();
                  void attach(e.clipboardData.files);
                }}
                onKeyDown={e => {
                  if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
                    e.preventDefault();
                    void send();
                    return;
                  }
                  recall(e);
                }}
              />
              <div className="input-group group-open">
                <button
                  type="button"
                  className="input-addon addon-first"
                  disabled={!project || !running}
                  onClick={() => picker.current?.click()}
                  title="Lampirkan file (atau paste / drag ke sini)"
                  aria-label="Lampirkan file"
                >
                  <Paperclip size={15} strokeWidth={2} />
                </button>
                <Combo
                  className="combo-bare min-w-0 flex-1"
                  value={model}
                  items={modelItems}
                  rows={12}
                  onChange={value => void chooseModel(value)}
                  placeholder={models.length ? 'Pilih model…' : 'Belum ada model: klik refresh, atau Settings → Providers'}
                  renderValue={item => (item ? <span className="truncate font-semibold text-fg">{item.label}</span> : undefined)}
                />
                <Combo
                  className="combo-bare combo-split w-[104px] shrink-0"
                  value={permissionMode}
                  items={PERMISSION_MODES.map(m => ({ value: m.value, label: m.label, hint: m.hint }))}
                  onChange={value => void choosePermission(value as PermissionMode)}
                  listWidth={300}
                  align="right"
                  title={`Izin: ${PERMISSION_MODES.find(m => m.value === permissionMode)?.hint}`}
                  renderValue={item => <span className="font-semibold text-fg">{item?.label}</span>}
                />
                <button
                  type="button"
                  className="input-addon"
                  disabled={refreshing}
                  onClick={() => void refreshModels()}
                  title="Ambil ulang daftar model dari semua provider"
                  aria-label="Refresh model"
                >
                  <RefreshCw size={14} strokeWidth={2} className={refreshing ? 'animate-spin' : ''} />
                </button>
                {busy && (
                  <button type="button" className="input-addon addon-stop" onClick={() => void stop()} title="Hentikan agent" aria-label="Stop">
                    <Square size={13} fill="currentColor" />
                  </button>
                )}
                <button
                  type="button"
                  className="input-addon"
                  disabled={(!draft.trim() && !attachments.length) || !project || !running || sending}
                  onClick={() => void send()}
                  title={busy ? 'Kirim sebagai arahan baru selagi agent bekerja (Enter)' : 'Kirim (Enter)'}
                  aria-label={busy ? 'Kirim (steer)' : 'Kirim'}
                >
                  <Send size={15} strokeWidth={2} />
                </button>
              </div>
            </div>
          </div>
        </main>
      </div>

      {!live && <div className="absolute right-3 bottom-3 rounded-[6px] bg-bad/80 px-2 py-1 text-[11px]">Koneksi ke launcher terputus…</div>}
      {settings.open && <SettingsDialog initialProvider={settings.provider} onClose={() => setSettings({ open: false })} />}
    </div>
  );
}

// OpenCode's state as an icon button, like the browser header's reload: a dot shows the state, a click restarts it
// (or starts it while it is not running). The details are in the tooltip.
// The top bar is drawn at the native headers' height in screen pixels (the dashboard's browser bar and the control
// panel's header), so both panes' headers line up in either mode. Windows text size and the pane's zoom scale CSS pixels
// but not the native headers, so the bar's 46px design is zoomed by native px / (46 * devicePixelRatio).
const NAVBAR_PX = 46;

function useNativeHeaderZoom() {
  const [native, setNative] = useState<number | null>(null);
  const [ratio, setRatio] = useState(() => window.devicePixelRatio || 1);
  useEffect(() => {
    let alive = true;
    let last = window.devicePixelRatio || 1;
    const load = () =>
      void code
        .get<{ headerPx: number }>('/shell')
        .then(r => {
          if (alive && r.headerPx > 0) setNative(r.headerPx);
        })
        .catch(() => {});
    load();
    // Zoom and a move to a screen with another scale both change devicePixelRatio and fire resize.
    const resized = () => {
      const now = window.devicePixelRatio || 1;
      if (Math.abs(now - last) < 0.001) return;
      last = now;
      setRatio(now);
      load();
    };
    window.addEventListener('resize', resized);
    return () => {
      alive = false;
      window.removeEventListener('resize', resized);
    };
  }, []);
  return native ? native / (NAVBAR_PX * ratio) : 1;
}

function AgentButton() {
  const status = useCode(s => s.status);
  const [busy, setBusy] = useState(false);
  const agent = status?.agent ?? 'stopped';
  const color = { running: 'bg-good', starting: 'bg-warn', failed: 'bg-bad', stopped: 'bg-idle' }[agent];
  const running = agent === 'running';
  const act = async () => {
    setBusy(true);
    try {
      await code.post(`/agent/${running ? 'restart' : 'start'}`);
    } finally {
      setBusy(false);
    }
  };
  const state = `OpenCode${status?.agentVersion ? ` v${status.agentVersion}` : ''} · ${agent}`;
  const title = `${state}${status?.agentError ? ` · ${status.agentError}` : ''}. Klik untuk ${running ? 'restart' : 'start'}.`;
  const spinning = busy || agent === 'starting';
  return (
    <button type="button" className="nav-icon" disabled={spinning} onClick={() => void act()} title={title} aria-label={state}>
      <span className="relative grid place-items-center">
        {running || spinning ? <RotateCw size={18} strokeWidth={1.7} className={spinning ? 'animate-spin' : ''} /> : <Play size={18} strokeWidth={1.7} />}
        <span className={`nav-dot ${color} ${agent === 'starting' ? 'animate-pulse' : ''}`} />
      </span>
      <span>{agent === 'starting' ? 'Starting…' : running ? 'Restart' : 'Start'}</span>
    </button>
  );
}

function Banners({ onSettings }: { onSettings(provider?: string): void }) {
  const status = useCode(s => s.status);
  if (!status) return null;
  return (
    <>
      {status.agent === 'failed' && status.agentError && (
        <div className="rounded-[8px] border border-bad/50 bg-bad/10 px-3 py-2 text-[12.5px] text-[#ffb4ae] select-text">{status.agentError}</div>
      )}
      {status.modelsOn === 0 && (
        <div className="flex items-center gap-3 rounded-[8px] border border-warn/50 bg-warn/10 px-3 py-2 text-[12.5px] text-[#ffe2a8]">
          <span className="flex-1">Belum ada model yang aktif. Sambungkan provider dan nyalakan modelnya.</span>
          <button type="button" className="btn btn-sm" onClick={() => onSettings()}>
            Settings → Providers
          </button>
        </div>
      )}
    </>
  );
}
