import { useLayoutEffect, useRef, useState } from 'react';
import { Check as CheckIcon, Copy, ScrollText, Trash2, X } from 'lucide-react';
import { post, useLauncher, type LogLine } from './api';
import { Button } from './ui';

const timeFormat = new Intl.DateTimeFormat('id-ID', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });

function tone(message: string) {
  if (/\b(error|gagal|failed|fatal|exception)\b/i.test(message)) return 'text-bad';
  if (/\b(warn|warning|peringatan)\b/i.test(message)) return 'text-warn';
  if (/^\[(launcher|service|setup)\]/.test(message)) return 'text-accent-2';
  if (message.startsWith('$ ')) return 'text-fg';
  return 'text-silver';
}

// The log pane under the dashboard: the server's output and the launcher's own notes, live.
export function LogPanel() {
  const lines = useLauncher(store => store.lines);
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
      <div className="flex items-center gap-2 border-b border-line bg-sunken px-3 py-2">
        <ScrollText size={14} className="text-fg-3" />
        <span className="text-[12.5px] font-semibold">Server log</span>
        <span className="font-mono text-[11px] text-fg-3">{lines.length} lines</span>
        <div className="ml-auto flex gap-2">
          <Button size="sm" icon={Trash2} onClick={() => void post('/api/log/clear')}>
            Clear
          </Button>
          <Button size="sm" icon={copied ? CheckIcon : Copy} onClick={() => void copy()}>
            {copied ? 'Copied' : 'Copy all'}
          </Button>
          <Button size="sm" icon={X} aria-label="Close log" onClick={() => void post('/api/log/visible', { visible: false })}>
            Close
          </Button>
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
          {lines.length === 0 ? <div className="text-fg-3">Belum ada log.</div> : lines.map(line => <Line key={line.seq} line={line} />)}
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
