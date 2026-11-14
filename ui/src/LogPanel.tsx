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

/** The source column: the first [tag] of the line; the rest is the message. */
const SOURCE = /^(\[[^\]\n]{1,40}\])\s*/;
function splitSource(message: string): [string, string] {
  const m = SOURCE.exec(message);
  return m ? [m[1]!, message.slice(m[0].length)] : ['', message];
}

/** Where a row starts in the scrolled content, in fractional pixels (offsetTop rounds; at 125% rows sit between pixels). */
const rowTop = (el: HTMLElement, row: Element) => row.getBoundingClientRect().top - el.getBoundingClientRect().top - el.clientTop + el.scrollTop;

/** The first row that starts at or below `y` (binary search: the rows are in order), or -1. */
function rowAt(el: HTMLElement, y: number) {
  const rows = el.children;
  let lo = 0;
  let hi = rows.length - 1;
  let found = -1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (rowTop(el, rows[mid]!) >= y - 0.5) {
      found = mid;
      hi = mid - 1;
    } else lo = mid + 1;
  }
  return found;
}

/**
 * Whole rows only: the log scrolls a row at a time (three per wheel notch, as Windows scrolls text; a wrapped row counts
 * as one) and never shows a row cut in half at the top. Every text line is about 19px and the gap at the top about 4px,
 * both rounded to whole screen pixels (at 125% or 130% scaling 19px is not a whole number of them and the rows would
 * drift); the box is the gap and a whole number of lines, and what is left under it in the panel stays empty. The gap is
 * a border, not padding: padding scrolls with the rows and would leave a sliver of the row above in it. Under the last
 * row there is just enough room that the end of the log also starts on a row, so the top row is whole there too.
 */
function useWholeRows(box: RefObject<HTMLDivElement | null>, body: RefObject<HTMLDivElement | null>, lines: unknown) {
  const fit = () => {
    const outer = box.current;
    const el = body.current;
    if (!outer || !el) return;
    const dpr = devicePixelRatio || 1;
    const row = Math.round(19 * dpr) / dpr;
    const pad = Math.round(4 * dpr) / dpr;
    el.style.setProperty('--row', `${row}px`);
    el.style.borderTopWidth = `${pad}px`;
    const count = Math.max(1, Math.floor((outer.clientHeight - pad) / row));
    const height = `${pad + count * row}px`;
    if (el.style.height !== height) el.style.height = height;
    const kept = el.scrollTop;
    const wasAtEnd = kept + el.clientHeight >= el.scrollHeight - 24;
    el.style.paddingBottom = '0px';
    const end = el.scrollHeight - el.clientHeight;
    const first = end > 0 ? rowAt(el, end) : -1;
    if (first > 0) el.style.paddingBottom = `${Math.max(0, rowTop(el, el.children[first]!) - end)}px`;
    el.scrollTop = wasAtEnd ? el.scrollHeight : kept; // rows that rewrap on a resize must not lose the end of the log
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
      const step = event.deltaMode === 1 ? Math.round(event.deltaY) : Math.sign(event.deltaY) * 3;
      const now = Math.max(0, rowAt(el, el.scrollTop));
      const next = el.children[Math.min(el.children.length - 1, Math.max(0, now + step))];
      if (next) el.scrollTop = rowTop(el, next);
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
          className="log-rows overflow-x-hidden overflow-y-auto bg-black px-3 font-mono text-[12px] select-text"
        >
          {lines.length === 0 ? (
            <div className="col-span-full text-fg-3">{kind === 'models' ? 'Belum ada log model atau routing.' : 'Belum ada log.'}</div>
          ) : (
            lines.map(line => <Line key={line.seq} line={line} />)
          )}
        </div>
      </div>
    </div>
  );
}

// Time, source and message columns, lined up across the rows (subgrid in styles.css); a long message wraps in its column.
function Line({ line }: { line: LogLine }) {
  const [source, message] = splitSource(line.message);
  const tint = tone(line.message);
  return (
    <div className="log-row">
      <span className="whitespace-nowrap text-fg-3/70">{timeFormat.format(new Date(line.time))}</span>
      <span className={`log-src ${tint}`} data-launcher-title={source || undefined}>
        {source}
      </span>
      <span className={`log-msg ${tint}`}>{message}</span>
    </div>
  );
}
