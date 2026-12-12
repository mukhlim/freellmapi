import { useEffect, useState, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { AlertTriangle, Brain, ChevronDown, FileEdit, FileText, Image, FilePlus, FileSearch, FolderSearch, Globe, ListTodo, Loader2, ShieldQuestion, SquareTerminal, Wrench } from 'lucide-react';
import { Markdown } from './markdown';
import type { Message, Part, PermissionRequest, ToolPart } from './store';

export type Streaming = Record<string, { text: string; reasoning: string }>;

// The conversation of one session: user prompts, the agent's text, its reasoning (folded) and tool calls (accordions),
// plus what is still streaming in.
export function Conversation({ messages, streaming }: { messages: Message[]; streaming: Streaming }) {
  const seen = new Set(messages.map(m => m.id));
  return (
    <div className="flex flex-col gap-4">
      {messages.map(message => (
        <MessageView key={message.id} message={message} streaming={streaming[message.id]} />
      ))}
      {Object.entries(streaming)
        .filter(([id, s]) => !seen.has(id) && (s.text || s.reasoning))
        .map(([id, s]) => (
          <AssistantBubble key={id}>
            {s.reasoning && <Reasoning text={s.reasoning} live />}
            {s.text && <Markdown text={s.text} />}
          </AssistantBubble>
        ))}
    </div>
  );
}

type PromptFile = { name?: string; mime: string; data?: string };

// The files that went with a prompt: images as thumbnails (a click shows them full size), other files by name.
function PromptFiles({ files }: { files: PromptFile[] }) {
  const [shown, setShown] = useState<string | null>(null);
  useEffect(() => {
    if (!shown) return;
    const key = (event: KeyboardEvent) => event.key === 'Escape' && setShown(null);
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, [shown]);
  if (!files.length) return null;
  const images = files.filter(f => f.mime.startsWith('image/') && f.data);
  const others = files.filter(f => !images.includes(f));
  return (
    <>
      {images.length > 0 && (
        <span className="bubble-thumbs">
          {images.map((f, i) => {
            const src = `data:${f.mime};base64,${f.data}`;
            return (
              <button key={i} type="button" className="bubble-thumb" title={f.name} aria-label={`Lihat ${f.name ?? 'gambar'}`} onClick={() => setShown(src)}>
                <img src={src} alt={f.name ?? ''} />
              </button>
            );
          })}
        </span>
      )}
      {others.map((f, i) => (
        <span key={i} className="bubble-file">
          {f.mime.startsWith('image/') ? <Image size={12} /> : <FileText size={12} />}
          {f.name ?? f.mime}
        </span>
      ))}
      {shown &&
        createPortal(
          <div className="lightbox" role="dialog" aria-label="Gambar" onClick={() => setShown(null)}>
            <img src={shown} alt="" />
          </div>,
          document.body,
        )}
    </>
  );
}

function MessageView({ message, streaming }: { message: Message; streaming?: { text: string; reasoning: string } }) {
  switch (message.type) {
    case 'user':
      return (
        <div className="flex justify-end">
          <div className="chat-text bubble-user max-w-[85%] px-3.5 py-2.5 whitespace-pre-wrap">
            <span className="bubble-bg" aria-hidden />
            {(message as { text: string }).text}
            <PromptFiles files={(message as { files?: PromptFile[] }).files ?? []} />
          </div>
        </div>
      );
    case 'assistant': {
      const m = message as Extract<Message, { type: 'assistant' }>;
      const parts = m.content ?? [];
      const hasText = parts.some(p => p.type === 'text' && (p as { text: string }).text.trim());
      return (
        <AssistantBubble model={m.model?.id}>
          {parts.map((part, i) => (
            <PartView key={i} part={part} />
          ))}
          {!hasText && streaming?.reasoning && <Reasoning text={streaming.reasoning} live />}
          {!hasText && streaming?.text && <Markdown text={streaming.text} />}
          {m.retry && <Notice tone="warn">Retry #{m.retry.attempt}: {m.retry.error?.message}</Notice>}
          {m.error && <Notice tone="bad">{m.error.message}</Notice>}
        </AssistantBubble>
      );
    }
    case 'idle': {
      const m = message as Extract<Message, { type: 'idle' }>;
      if (m.outcome === 'succeeded') return null;
      return (
        <Notice tone={m.outcome === 'failed' ? 'bad' : 'warn'}>
          {m.outcome === 'interrupted' ? 'Dihentikan.' : `Gagal${m.error?.status ? ` (HTTP ${m.error.status})` : ''}: ${m.error?.message ?? 'tanpa pesan'}`}
        </Notice>
      );
    }
    case 'shell': {
      const m = message as Extract<Message, { type: 'shell' }>;
      return (
        <div className="font-mono text-[12px] text-fg-3">
          $ {m.command} <span className="ml-2">({m.status}{m.exit != null ? `, exit ${m.exit}` : ''})</span>
        </div>
      );
    }
    case 'synthetic': {
      const m = message as Extract<Message, { type: 'synthetic' }>;
      return <div className="text-[12px] text-fg-3 italic">{m.description ?? m.text.slice(0, 200)}</div>;
    }
    default:
      return null;
  }
}

function AssistantBubble({ children, model }: { children: ReactNode; model?: string }) {
  return (
    <div className="chat-answer flex max-w-full flex-col gap-2">
      {model && <div className="font-mono text-[10.5px] text-fg-3">{model}</div>}
      {children}
    </div>
  );
}

function PartView({ part }: { part: Part }) {
  if (part.type === 'text') {
    const text = (part as { text: string }).text;
    return text.trim() ? <Markdown text={text.trim()} /> : null;
  }
  if (part.type === 'reasoning') return <Reasoning text={(part as { text: string }).text} />;
  if (part.type === 'tool') return <ToolCard part={part as ToolPart} />;
  return null;
}

function Notice({ tone, children }: { tone: 'warn' | 'bad'; children: ReactNode }) {
  const cls = tone === 'bad' ? 'border-bad/50 bg-bad/10 text-[#ffb4ae]' : 'border-warn/50 bg-warn/10 text-[#ffe2a8]';
  return (
    <div className={`flex items-start gap-2 rounded-[8px] border px-3 py-2 text-[12.5px] select-text ${cls}`}>
      <AlertTriangle size={14} className="mt-0.5 shrink-0" />
      <span className="min-w-0 break-words">{children}</span>
    </div>
  );
}

// Accordion: title on the left, chevron on the right.
function Fold({ title, icon, children, defaultOpen = false, tone }: { title: ReactNode; icon: ReactNode; children: ReactNode; defaultOpen?: boolean; tone?: 'bad' }) {
  const [open, setOpen] = useState(defaultOpen);
  return (
    <div className={`overflow-hidden rounded-[8px] border ${tone === 'bad' ? 'border-bad/50' : 'border-line'} bg-[#0b0f16]`}>
      <button type="button" className="flex w-full items-center gap-2 px-3 py-1.5 text-left text-[12.5px] text-fg-2 hover:bg-hover" onClick={() => setOpen(o => !o)} aria-expanded={open}>
        <span className="shrink-0 text-fg-3">{icon}</span>
        <span className="min-w-0 flex-1 truncate">{title}</span>
        <ChevronDown size={14} className={`shrink-0 text-fg-3 transition-transform ${open ? 'rotate-180' : ''}`} />
      </button>
      {open && <div className="border-t border-line px-3 py-2">{children}</div>}
    </div>
  );
}

function Reasoning({ text, live = false }: { text: string; live?: boolean }) {
  if (!text.trim()) return null;
  const first = text.trim().split('\n')[0].slice(0, 120);
  return (
    <Fold icon={live ? <Loader2 size={13} className="animate-spin" /> : <Brain size={13} />} title={<span className="text-fg-3 italic">{live ? 'Berpikir… ' : 'Reasoning: '}{first}</span>}>
      <div className="chat-text text-[12.5px] whitespace-pre-wrap text-fg-3">{text.trim()}</div>
    </Fold>
  );
}

const toolIcons: Record<string, ReactNode> = {
  shell: <SquareTerminal size={13} />,
  bash: <SquareTerminal size={13} />,
  write: <FilePlus size={13} />,
  edit: <FileEdit size={13} />,
  patch: <FileEdit size={13} />,
  read: <FileSearch size={13} />,
  glob: <FolderSearch size={13} />,
  grep: <FolderSearch size={13} />,
  list: <FolderSearch size={13} />,
  webfetch: <Globe size={13} />,
  websearch: <Globe size={13} />,
  todowrite: <ListTodo size={13} />,
};

function toolSummary(part: ToolPart) {
  const input = part.state.input ?? {};
  const pick = (...keys: string[]) => keys.map(k => input[k]).find(v => typeof v === 'string' && v) as string | undefined;
  const value = pick('command', 'path', 'filePath', 'file', 'pattern', 'url', 'query', 'description');
  if (!value) return '';
  return value.replace(/^[A-Za-z]:\\.*?\\(?=[^\\]+$)/, '…\\').slice(0, 140);
}

function ToolCard({ part }: { part: ToolPart }) {
  const status = part.state.status;
  const running = status === 'running' || status === 'streaming';
  const output = (part.state.content ?? []).map(c => c.text ?? '').join('\n').trim();
  const input = part.state.input ?? {};
  const shownInput = Object.fromEntries(Object.entries(input).map(([k, v]) => [k, typeof v === 'string' && v.length > 4000 ? v.slice(0, 4000) + '…' : v]));
  return (
    <Fold
      tone={status === 'error' ? 'bad' : undefined}
      icon={running ? <Loader2 size={13} className="animate-spin" /> : toolIcons[part.name] ?? <Wrench size={13} />}
      title={
        <>
          <span className="font-semibold text-fg">{part.name}</span>
          <span className="ml-2 font-mono text-[11.5px] text-fg-3">{toolSummary(part)}</span>
          {status === 'error' && <span className="ml-2 text-[#ff9a94]">error</span>}
        </>
      }
    >
      <div className="flex flex-col gap-2">
        <pre className="max-h-48 overflow-auto font-mono text-[11.5px] whitespace-pre-wrap text-fg-3 select-text">{JSON.stringify(shownInput, null, 2)}</pre>
        {part.state.error && <div className="text-[12px] text-[#ff9a94] select-text">{part.state.error.message}</div>}
        {output && <pre className="max-h-72 overflow-auto rounded-[6px] bg-black p-2 font-mono text-[11.5px] whitespace-pre-wrap text-fg-2 select-text">{output.length > 20000 ? output.slice(0, 20000) + '\n…' : output}</pre>}
      </div>
    </Fold>
  );
}

export function Patch({ patch }: { patch: string }) {
  const lines = patch.split('\n').filter(l => !/^(Index:|====|diff --git|index )/.test(l));
  return (
    <div className="diff max-h-80 overflow-auto rounded-[6px] bg-black p-2">
      {lines.map((line, i) => (
        <div key={i} className={line.startsWith('+') && !line.startsWith('+++') ? 'add' : line.startsWith('-') && !line.startsWith('---') ? 'del' : line.startsWith('@@') ? 'hunk' : ''}>
          {line || ' '}
        </div>
      ))}
    </div>
  );
}

// An OpenCode permission ask (edit, shell, …) as a confirmation card: nothing runs before the user decides.
export function PermissionCard({ request, onReply }: { request: PermissionRequest; onReply(decision: 'once' | 'always' | 'reject'): void }) {
  const [busy, setBusy] = useState(false);
  const reply = (decision: 'once' | 'always' | 'reject') => {
    setBusy(true);
    onReply(decision);
  };
  const files = request.metadata?.files ?? [];
  const label = { edit: 'Ubah file', shell: 'Jalankan command', bash: 'Jalankan command', webfetch: 'Buka URL', read: 'Baca file' }[request.action] ?? request.action;
  return (
    <div className="flex flex-col gap-2 rounded-[10px] border-2 border-warn/60 bg-[#1d1708] p-3">
      <div className="flex items-center gap-2 text-[13px] font-bold text-[#ffd27a]">
        <ShieldQuestion size={16} /> Izin: {label}
      </div>
      {request.message && <div className="text-[12.5px] text-fg-2">{request.message}</div>}
      {request.resources.map(r => (
        <div key={r} className="rounded-[6px] bg-black px-2 py-1.5 font-mono text-[12px] break-all whitespace-pre-wrap text-fg select-text">
          {r}
        </div>
      ))}
      {files.map(f => (
        <div key={f.file} className="flex flex-col gap-1">
          <div className="font-mono text-[11.5px] text-fg-3">
            {f.file} · {f.status} <span className="text-good">+{f.additions}</span> <span className="text-bad">-{f.deletions}</span>
          </div>
          <Patch patch={f.patch} />
        </div>
      ))}
      <div className="flex flex-wrap justify-end gap-2">
        <button type="button" className="btn btn-sm btn-stop" disabled={busy} onClick={() => reply('reject')}>
          Reject
        </button>
        {request.save && request.save.length > 0 && (
          <button type="button" className="btn btn-sm" disabled={busy} onClick={() => reply('always')} title={`Izinkan seterusnya untuk: ${request.save.join(', ')}`}>
            Always allow
          </button>
        )}
        <button type="button" className="btn btn-sm btn-start" disabled={busy} onClick={() => reply('once')} data-autofocus>
          Allow once
        </button>
      </div>
    </div>
  );
}
