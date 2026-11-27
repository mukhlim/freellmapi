import { createContext, useContext, useEffect, useId, useMemo, useRef, useState, type ComponentProps, type ReactNode } from 'react';
import { flushSync } from 'react-dom';
import { ChevronDown, type LucideIcon } from 'lucide-react';
import { get, post, type ServerState } from './api';

type ButtonVariant = 'default' | 'start' | 'stop' | 'danger' | 'primary';

export function Button({
  variant = 'default',
  size = 'md',
  icon: Icon,
  className = '',
  children,
  ...props
}: ComponentProps<'button'> & { variant?: ButtonVariant; size?: 'sm' | 'md' | 'lg'; icon?: LucideIcon }) {
  const variants: Record<ButtonVariant, string> = { default: '', start: 'btn-start', stop: 'btn-stop', danger: 'btn-danger', primary: 'btn-primary' };
  const sizes = { sm: 'btn-sm', md: '', lg: 'btn-lg' };
  return (
    <button type="button" className={`btn ${variants[variant]} ${sizes[size]} ${className}`} {...props}>
      {Icon && <Icon size={size === 'sm' ? 14 : 16} strokeWidth={2} />}
      {children}
    </button>
  );
}

// The server toggle's resting caption: what the server is doing now (the control panel and the tray menu).
export const STATE_CAPTION: Record<ServerState, string> = {
  stopped: 'Stopped',
  starting: 'Starting…',
  running: 'Running',
  external: 'External',
  crashed: 'Crashed',
  busy: 'Busy…',
};

// The shell's status colours (MainForm.StateColors).
export const stateColor: Record<ServerState, string> = {
  stopped: 'bg-idle',
  starting: 'bg-warn',
  running: 'bg-good',
  external: 'bg-info',
  crashed: 'bg-bad',
  busy: 'bg-warn',
};

export function Dot({ state, className = '' }: { state: ServerState | undefined; className?: string }) {
  const pulse = state === 'starting' || state === 'busy';
  return <span className={`inline-block size-2 shrink-0 rounded-full ${state ? stateColor[state] : 'bg-idle'} ${pulse ? 'animate-pulse' : ''} ${className}`} />;
}

// Small uppercase monospace caption.
export function Label({ children }: { children: ReactNode }) {
  return <div className="font-mono text-[10.5px] font-semibold tracking-[.08em] text-fg-3 uppercase">{children}</div>;
}

// ── Accordion ──
// Several sections may be open at once. When opening one makes its panel scroll, the sections
// opened longest ago fold until the panel fits again (never the one just opened).
// With `fit`, the same happens as the sections first open and whenever the window is resized,
// so a dialog never needs to scroll while one section can stay open.

type OpenEntry = { id: string; close(): void; pinned?: boolean; element: HTMLElement | null };
type Accordion = { opened(entry: OpenEntry, byUser: boolean): void; closed(id: string): void; refit(): void };
const AccordionContext = createContext<Accordion | null>(null);

export function AccordionScope({ children, fit = false }: { children: ReactNode; fit?: boolean }) {
  const queue = useRef<OpenEntry[]>([]); // Open sections, oldest first.
  // With `fit`: a section that grows after it opened (content loaded later) refits the panel.
  const observer = useRef<ResizeObserver | null>(null);
  const group = useMemo<Accordion>(() => {
    const fold = (keep: string, element: HTMLElement, reveal: boolean) => {
      let panel = element.parentElement;
      while (panel && !/(auto|scroll)/.test(getComputedStyle(panel).overflowY)) panel = panel.parentElement;
      if (!panel) return;
      const scroller = panel;
      const overflowing = () => scroller.scrollHeight > scroller.clientHeight + 1;
      // Each fold renders at once (flushSync), so the next measurement sees it.
      const foldable = () => queue.current.find(entry => entry.id !== keep && !entry.pinned);
      for (let oldest = foldable(); oldest && overflowing(); oldest = foldable()) {
        const entry = oldest;
        flushSync(() => entry.close());
        queue.current = queue.current.filter(item => item.id !== entry.id);
      }
      if (reveal) element.scrollIntoView({ block: 'nearest' });
    };
    // Keeps the section opened last; folds the others, oldest first, until the panel fits.
    const refit = () => {
      const newest = queue.current.at(-1);
      if (newest?.element) fold(newest.id, newest.element, false);
    };
    let frame = 0;
    // Made on first use, so it also comes back after a cleanup (StrictMode remounts).
    const watcher = () =>
      (observer.current ??= new ResizeObserver(() => {
        // Once per frame; folding resizes sections too, and that pass then finds the panel fits.
        cancelAnimationFrame(frame);
        frame = requestAnimationFrame(refit);
      }));
    return {
      opened(entry, byUser) {
        queue.current = [...queue.current.filter(item => item.id !== entry.id), entry];
        if (fit && entry.element) watcher().observe(entry.element);
        if ((byUser || fit) && entry.element) fold(entry.id, entry.element, byUser);
      },
      closed(id) {
        const entry = queue.current.find(item => item.id === id);
        if (entry?.element) observer.current?.unobserve(entry.element);
        queue.current = queue.current.filter(item => item.id !== id);
      },
      refit,
    };
  }, [fit]);
  useEffect(() => {
    if (!fit) return;
    const refit = () => group.refit();
    window.addEventListener('resize', refit);
    return () => {
      window.removeEventListener('resize', refit);
      observer.current?.disconnect();
      observer.current = null;
    };
  }, [fit, group]);
  return <AccordionContext.Provider value={group}>{children}</AccordionContext.Provider>;
}

// Which sections are open, kept by the host (UiState.cs, ui-state.json) across launches.
// main.tsx loads it before the first render, so sections open in their remembered state.
let sectionState: Record<string, boolean> = {};

export async function loadSectionState() {
  try {
    sectionState = await get<Record<string, boolean>>('/api/ui/sections');
  } catch {
    sectionState = {}; // Host unreachable: every section starts open.
  }
}

function remembered(title: string): boolean | undefined {
  return sectionState[title];
}

function remember(title: string, open: boolean) {
  if (sectionState[title] === open) return;
  sectionState = { ...sectionState, [title]: open };
  void post('/api/ui/sections', { title, open }).catch(() => {});
}

// A folding section: the whole header toggles it, the chevron sits on the right, and a folded
// section shows `summary` in its header. The body is hidden rather than unmounted, so it keeps its state.
// `pinned` sections fold only when clicked, never to make room for another.
export function Section({
  title,
  icon: Icon,
  summary,
  pinned = false,
  children,
}: {
  title: string;
  icon: LucideIcon;
  summary?: ReactNode;
  pinned?: boolean;
  children: ReactNode;
}) {
  const [open, setOpen] = useState(() => remembered(title) ?? true);
  const group = useContext(AccordionContext);
  const id = useId();
  const element = useRef<HTMLElement>(null);
  const byUser = useRef(false); // Only an opening the user made may fold other sections.

  useEffect(() => {
    if (!group) return;
    if (open) group.opened({ id, close: () => setOpen(false), pinned, element: element.current }, byUser.current);
    else group.closed(id);
    byUser.current = false;
  }, [open, group, id, pinned]);
  useEffect(() => () => group?.closed(id), [group, id]);
  useEffect(() => remember(title, open), [title, open]);

  const toggle = () => {
    byUser.current = true;
    setOpen(!open);
  };

  return (
    // A rule above every section but the first.
    <section ref={element} className="flex flex-col border-t border-line pt-2.5 first:border-t-0 first:pt-0">
      <button
        type="button"
        aria-expanded={open}
        onClick={toggle}
        className="group -mx-1.5 flex min-h-7 cursor-pointer items-center gap-1.5 rounded-[6px] px-1.5 text-left outline-none hover:bg-hover focus-visible:bg-hover"
      >
        <Icon size={13} strokeWidth={2} className="shrink-0 text-fg-3 group-hover:text-fg-2" />
        <Label>{title}</Label>
        {!open && summary && <span className="ml-1.5 flex min-w-0 flex-1 items-center gap-1.5 truncate text-[11.5px] text-fg-2">{summary}</span>}
        <ChevronDown size={15} strokeWidth={2} className={`ml-auto shrink-0 text-fg-3 transition-transform group-hover:text-fg ${open ? 'rotate-180' : ''}`} />
      </button>
      <div hidden={!open} className="flex flex-col gap-2 pt-1.5">
        {children}
      </div>
    </section>
  );
}

// `tip` explains the field in a tooltip on its label; `hint` stays in the layout, for what must
// be seen at once (a problem with the value).
export function Field({ label, tip, hint, children }: { label: string; tip?: string; hint?: ReactNode; children: (id: string) => ReactNode }) {
  const id = useId();
  return (
    <div className="flex min-w-0 flex-col gap-1.5">
      <label htmlFor={id} className="self-start text-[12.5px] text-fg-2" title={tip}>
        {label}
      </label>
      {children(id)}
      {hint && <div className="text-[11.5px] leading-relaxed text-fg-3">{hint}</div>}
    </div>
  );
}

export function Check({ label, tip, ...props }: ComponentProps<'input'> & { label: string; tip?: string }) {
  const id = useId();
  return (
    <div className="flex gap-2.5">
      <input id={id} type="checkbox" className="check mt-px" {...props} />
      <label htmlFor={id} className="cursor-pointer text-[12.5px] leading-snug" title={tip}>
        {label}
      </label>
    </div>
  );
}

export type Tone = 'info' | 'error' | 'question';

// A dialog over the panel it belongs to. Escape triggers `onCancel`.
export function Modal({ title, tone = 'info', children, actions, onCancel }: { title: string; tone?: Tone; children: ReactNode; actions: ReactNode; onCancel(): void }) {
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => {
    box.current?.querySelector<HTMLElement>('[data-autofocus], button')?.focus();
    const keydown = (event: KeyboardEvent) => event.key === 'Escape' && onCancel();
    window.addEventListener('keydown', keydown);
    return () => window.removeEventListener('keydown', keydown);
  }, [onCancel]);
  const accent = { info: 'border-t-accent', error: 'border-t-bad', question: 'border-t-warn' }[tone];
  return (
    <div className="absolute inset-0 z-10 flex items-center justify-center bg-black/60 p-3">
      <div ref={box} role="dialog" aria-label={title} className={`flex max-h-full w-full max-w-md flex-col gap-3 overflow-hidden rounded-[8px] border-2 border-t-4 border-edge ${accent} bg-surface p-4 shadow-2xl`}>
        <h2 className="text-[14px] font-bold">{title}</h2>
        <div className="min-h-0 overflow-auto text-[12.5px] leading-relaxed whitespace-pre-wrap text-fg-2">{children}</div>
        <div className="flex flex-wrap justify-end gap-2">{actions}</div>
      </div>
    </div>
  );
}
