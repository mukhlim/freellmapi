import { useLayoutEffect, useMemo, useRef, useState } from 'react';
import { Check as CheckIcon, Copy, ScrollText, Trash2, X } from 'lucide-react';
import { post, useLauncher, type LogLine } from './api';

const timeFormat = new Intl.DateTimeFormat('id-ID', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });

// Current server diagnostics plus the request/route summaries used by NineRouterOS.
const isModelLine = (message: string) => /^\[(req|route|FallbackLoop|Proxy|Anthropic|anthropic)\]/.test(message);
type LogKind = 'process' | 'models';

function tone(message: string) {
  if (/\b(error|gagal|failed|fatal|exception)\b/i.test(message)) return 'text-bad';
  if (/\b(warn|warning|peringatan)\b/i.test(message)) return 'text-warn';
  if (/^\[(launcher|service|setup)\]/.test(message)) return 'text-accent-2';
  if (message.startsWith('$ ')) return 'text-fg';
  return 'text-silver';
}

// Each native log tab has its own view and scroll position, backed by the same live log.
export function LogPanel({ kind }: { kind: LogKind }) {
  const all = useLauncher(store => store.lines);
  const lines = useMemo(() => all.filter(line => isModelLine(line.message) === (kind === 'models')), [all, kind]);
  const body = useRef<HTMLDivElement>(null);
  const stick = useRef(true); // Follow new lines unless the user scrolled up to read.
  const [copied, setCopied] = useState(false);

  useLayoutEffect(() => {
    const el = body.current;
    if (el && stick.current) el.scrollTop = el.scrollHeight;
  }, [lines]);

  const copy = async () => {
    await navigator.clipboard.writeText(lines.map(line => `${timeFormat.format(new Date(line.time))}  ${line.message}`).join('\n'));
    setCopied(true);
    setTimeout(() => setCopied(false), 1200);
  };

  return (
    <div className="flex h-full flex-col bg-code">
      <div className="flex h-7 shrink-0 items-center gap-2 border-b border-line bg-sunken pl-3 pr-1.5">
        <ScrollText size={13} className="shrink-0 text-fg-3" />
        <span className="text-[12px] font-semibold">{kind === 'models' ? 'Model log' : 'Process log'}</span>
        <span className="font-mono text-[10.5px] text-fg-3">{lines.length} lines</span>
        <div className="ml-auto flex shrink-0 items-center gap-1">
          <button type="button" className="log-action" title="Clear log" onClick={() => void post('/api/log/clear')}>
            <Trash2 size={13} />
            Clear
          </button>
          <button type="button" className="log-action" title="Copy all log lines" onClick={() => void copy()}>
            {copied ? <CheckIcon size={13} /> : <Copy size={13} />}
            {copied ? 'Copied' : 'Copy all'}
          </button>
          <button type="button" className="log-action log-action-close" title="Close log" aria-label="Close log" onClick={() => void post('/api/log/visible', { visible: false })}>
            <X size={14} />
          </button>
        </div>
      </div>
      <div className="min-h-0 flex-1">
        <div
          ref={body}
          onScroll={event => {
            const el = event.currentTarget;
            stick.current = el.scrollHeight - el.scrollTop - el.clientHeight < 24;
          }}
          className="h-full overflow-auto bg-black px-3 py-2 font-mono text-[12px] leading-[1.55] select-text"
        >
          {lines.length === 0 ? (
            <div className="text-fg-3">{kind === 'models' ? 'Belum ada log model atau routing.' : 'Belum ada log.'}</div>
          ) : (
            lines.map(line => <Line key={line.seq} line={line} />)
          )}
        </div>
      </div>
    </div>
  );
}

function Line({ line }: { line: LogLine }) {
  return (
    <div className="flex gap-3 whitespace-pre">
      <span className="text-fg-3/70">{timeFormat.format(new Date(line.time))}</span>
      <span className={tone(line.message)}>{line.message}</span>
    </div>
  );
}
