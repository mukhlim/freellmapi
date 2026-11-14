import { useEffect, useLayoutEffect, useMemo, useRef, useState, type RefObject } from 'react';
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

/**
 * Whole rows only: the log scrolls a row at a time (three per wheel notch, as Windows scrolls text) and never shows a
 * row cut in half. A row is about 19px and the gap at the top about 4px, both rounded to whole screen pixels (at 125%
 * or 130% scaling 19px is not a whole number of them and the rows would drift). The gap is a border, not padding:
 * padding scrolls with the rows and would leave a sliver of the row above in it. The box is sized to the gap, a whole
 * number of rows and the horizontal scroll bar; what is left under it in the panel stays empty.
 */
function useWholeRows(box: RefObject<HTMLDivElement | null>, body: RefObject<HTMLDivElement | null>, lines: unknown) {
  const metrics = useRef({ row: 19, pad: 4 });
  const fit = () => {
    const outer = box.current;
    const el = body.current;
    if (!outer || !el) return;
    const dpr = devicePixelRatio || 1;
    const row = Math.round(19 * dpr) / dpr;
    const pad = Math.round(4 * dpr) / dpr;
    metrics.current = { row, pad };
    el.style.setProperty('--row', `${row}px`);
    el.style.borderTopWidth = `${pad}px`;
    const bar = Math.max(0, el.offsetHeight - el.clientHeight - pad); // the horizontal scroll bar
    const rows = Math.max(1, Math.floor((outer.clientHeight - pad - bar) / row));
    const height = `${pad + rows * row + bar}px`;
    if (el.style.height !== height) el.style.height = height;
  };
  useLayoutEffect(fit, [lines]);
  useEffect(() => {
    const outer = box.current;
    const el = body.current;
    if (!outer || !el) return;
    const observer = new ResizeObserver(fit);
    observer.observe(outer);
    const wheel = (event: WheelEvent) => {
      if (event.ctrlKey || event.shiftKey || !event.deltaY) return;
      event.preventDefault();
      const { row } = metrics.current;
      const step = event.deltaMode === 1 ? Math.round(event.deltaY) : Math.sign(event.deltaY) * 3;
      el.scrollTop = (Math.round(el.scrollTop / row) + step) * row;
    };
    el.addEventListener('wheel', wheel, { passive: false });
    return () => {
      observer.disconnect();
      el.removeEventListener('wheel', wheel);
    };
  }, []);
}

// Each native log tab has its own view and scroll position, backed by the same live log.
export function LogPanel({ kind }: { kind: LogKind }) {
  const all = useLauncher(store => store.lines);
  const lines = useMemo(() => all.filter(line => isModelLine(line.message) === (kind === 'models')), [all, kind]);
  const box = useRef<HTMLDivElement>(null);
  const body = useRef<HTMLDivElement>(null);
  const stick = useRef(true); // Follow new lines unless the user scrolled up to read.
  const [copied, setCopied] = useState(false);
  useWholeRows(box, body, lines);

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
      <div ref={box} className="min-h-0 flex-1 bg-black">
        <div
          ref={body}
          onScroll={event => {
            const el = event.currentTarget;
            stick.current = el.scrollHeight - el.scrollTop - el.clientHeight < 24;
          }}
          className="log-rows overflow-auto bg-black px-3 font-mono text-[12px] select-text"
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
    <div className="log-row flex gap-3 whitespace-pre">
      <span className="text-fg-3/70">{timeFormat.format(new Date(line.time))}</span>
      <span className={tone(line.message)}>{line.message}</span>
    </div>
  );
}
