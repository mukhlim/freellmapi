import { useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { ChevronDown, Search } from 'lucide-react';

// ── Toggle: one button whose caption is the state; on hover/focus it says what a click does. ──

export function Toggle({ on, onChange, disabled, title, size = 'sm' }: { on: boolean; onChange(on: boolean): void; disabled?: boolean; title?: string; size?: 'sm' | 'md' }) {
  return (
    <button
      type="button"
      className={`btn ${size === 'sm' ? 'btn-sm' : ''} toggle ${on ? 'toggle-on' : 'toggle-off'}`}
      aria-pressed={on}
      disabled={disabled}
      title={title}
      onClick={() => onChange(!on)}
    >
      <span className="toggle-captions">
        <span className="toggle-state">{on ? 'On' : 'Off'}</span>
        <span className="toggle-action">{on ? 'Turn off' : 'Turn on'}</span>
      </span>
    </button>
  );
}

// ── Combo: custom dropdown. Tail toward the field, zebra rows, whole-row height with row snapping, native-like keyboard,
// and a search box instead of the field when there are more than 10 items. ──

// lead: a fixed-width cell before the label (e.g. a status dot); give every item one, empty or not, so the labels line up.
export type ComboItem = { value: string; label: string; hint?: ReactNode; group?: string; badges?: ReactNode; search?: string; lead?: ReactNode };

const ROW = 30;

export function Combo({
  value,
  items,
  onChange,
  placeholder = 'Pilih…',
  rows = 10,
  className = '',
  listWidth,
  disabled,
  title,
  align = 'left',
  renderValue,
  footer,
}: {
  value: string | null;
  items: ComboItem[];
  onChange(value: string): void;
  placeholder?: string;
  rows?: number;
  className?: string;
  listWidth?: number;
  disabled?: boolean;
  title?: string;
  align?: 'left' | 'right';
  renderValue?: (item: ComboItem | undefined) => ReactNode;
  /** Shown under the list, e.g. an action button; it gets the function that closes the list. */
  footer?: (close: () => void) => ReactNode;
}) {
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const [active, setActive] = useState(0);
  const [up, setUp] = useState(false);
  // Where the list sits across: as asked (align), or flipped / narrowed so it never runs past the window's edges.
  const [place, setPlace] = useState<{ right: boolean; width?: number }>({ right: align === 'right' });
  const wrap = useRef<HTMLDivElement>(null);
  const list = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLInputElement>(null);
  const searchable = items.length > 10;
  const selected = items.find(item => item.value === value);

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    if (!q) return items;
    return items.filter(item => `${item.label} ${item.value} ${item.group ?? ''} ${item.search ?? ''}`.toLowerCase().includes(q));
  }, [items, query]);

  // Rows as shown: a group header before the first item of each group.
  const shown = useMemo(() => {
    const out: ({ kind: 'group'; label: string } | { kind: 'item'; item: ComboItem; index: number })[] = [];
    let group: string | undefined;
    filtered.forEach((item, index) => {
      if (item.group && item.group !== group) out.push({ kind: 'group', label: item.group });
      group = item.group;
      out.push({ kind: 'item', item, index });
    });
    return out;
  }, [filtered]);

  const height = Math.max(1, Math.min(rows, shown.length)) * ROW;

  const show = () => {
    if (disabled) return;
    const box = wrap.current?.getBoundingClientRect();
    if (box) {
      setUp(window.innerHeight - box.bottom < Math.min(rows, items.length + 2) * ROW + 24 && box.top > window.innerHeight - box.bottom);
      const margin = 8;
      const want = Math.max(box.width, listWidth ?? 0);
      const fitsLeft = box.left + want <= window.innerWidth - margin; // grows rightwards from the field's left edge
      const fitsRight = box.right - want >= margin; // grows leftwards from the field's right edge
      let right = align === 'right' ? fitsRight || !fitsLeft : !fitsLeft && fitsRight;
      let width = listWidth;
      if (!fitsLeft && !fitsRight) {
        right = box.right > window.innerWidth / 2;
        width = Math.max(box.width, (right ? box.right : window.innerWidth - box.left) - margin);
      }
      setPlace({ right, width });
    }
    setQuery('');
    setActive(Math.max(0, items.findIndex(item => item.value === value)));
    setOpen(true);
  };

  const close = () => {
    setOpen(false);
    setQuery('');
  };

  const pick = (item: ComboItem | undefined) => {
    if (!item) return;
    onChange(item.value);
    close();
  };

  useEffect(() => {
    if (!open) return;
    const down = (event: MouseEvent) => {
      if (!wrap.current?.contains(event.target as Node)) close();
    };
    window.addEventListener('mousedown', down);
    return () => window.removeEventListener('mousedown', down);
  }, [open]);

  useEffect(() => {
    if (open && searchable) input.current?.focus();
  }, [open, searchable]);

  // Keep the active row in view, by whole rows.
  useLayoutEffect(() => {
    if (!open || !list.current) return;
    const at = shown.findIndex(row => row.kind === 'item' && row.index === active);
    if (at < 0) return;
    const el = list.current;
    const top = at * ROW;
    if (top < el.scrollTop) el.scrollTop = top;
    else if (top + ROW > el.scrollTop + el.clientHeight) el.scrollTop = top + ROW - el.clientHeight;
  }, [active, open, shown]);

  useEffect(() => setActive(0), [query]);

  const keydown = (event: React.KeyboardEvent) => {
    if (!open) {
      if (['ArrowDown', 'ArrowUp', 'Enter', ' '].includes(event.key)) {
        event.preventDefault();
        show();
      }
      return;
    }
    const last = filtered.length - 1;
    const page = Math.max(1, rows - 1);
    switch (event.key) {
      case 'ArrowDown': setActive(a => Math.min(last, a + 1)); break;
      case 'ArrowUp': setActive(a => Math.max(0, a - 1)); break;
      case 'PageDown': setActive(a => Math.min(last, a + page)); break;
      case 'PageUp': setActive(a => Math.max(0, a - page)); break;
      case 'Home': if (searchable && event.target === input.current) return; setActive(0); break;
      case 'End': if (searchable && event.target === input.current) return; setActive(last); break;
      case 'Enter': pick(filtered[active]); break;
      case 'Escape': close(); break;
      case 'Tab': close(); return;
      default:
        if (!searchable && event.key.length === 1 && /\S/.test(event.key)) {
          const key = event.key.toLowerCase();
          const start = active + 1;
          const order = [...filtered.slice(start), ...filtered.slice(0, start)];
          const hit = order.find(item => item.label.toLowerCase().startsWith(key));
          if (hit) setActive(filtered.indexOf(hit));
          break;
        }
        return;
    }
    event.preventDefault();
    event.stopPropagation();
  };

  return (
    <div ref={wrap} className={`combo relative ${className}`} onKeyDown={keydown}>
      {open && searchable ? (
        // A click on the field closes the list again, as on the button; the search box already has the focus for typing.
        <div
          className="input-group combo-field cursor-pointer"
          onMouseDown={event => {
            event.preventDefault();
            close();
          }}
        >
          <Search size={13} className="ml-2 shrink-0 self-center text-fg-3" />
          <input ref={input} className="input-bare" value={query} placeholder="Cari…" onChange={event => setQuery(event.target.value)} />
          <ChevronDown size={14} className="mr-2 shrink-0 self-center rotate-180 text-fg-3" />
        </div>
      ) : (
        <button type="button" className="combo-field combo-button" disabled={disabled} title={title} onClick={() => (open ? close() : show())}>
          <span className="min-w-0 flex-1 truncate text-left">{renderValue ? renderValue(selected) : selected?.label ?? <span className="text-fg-3">{placeholder}</span>}</span>
          <ChevronDown size={14} className={`shrink-0 text-fg-3 transition-transform ${open ? 'rotate-180' : ''}`} />
        </button>
      )}
      {open && (
        <div className={`combo-pop ${up ? 'combo-up' : 'combo-down'} ${place.right ? 'right-0' : 'left-0'}`} style={{ width: place.width, minWidth: '100%' }}>
          <div ref={list} className="combo-list" style={{ height }} role="listbox">
            {shown.length === 0 && <div className="combo-row text-fg-3">Tidak ada yang cocok.</div>}
            {shown.map((row, i) =>
              row.kind === 'group' ? (
                <div key={'g' + i} className="combo-row combo-group">{row.label}</div>
              ) : (
                <div
                  key={row.item.value}
                  role="option"
                  aria-selected={row.item.value === value}
                  className={`combo-row ${row.index % 2 ? 'combo-odd' : ''} ${row.index === active ? 'combo-active' : ''} ${row.item.value === value ? 'combo-selected' : ''}`}
                  onMouseMove={() => setActive(row.index)}
                  onMouseDown={event => event.preventDefault()}
                  onClick={() => pick(row.item)}
                >
                  {'lead' in row.item && <span className="combo-lead">{row.item.lead}</span>}
                  <span className="min-w-0 flex-1 truncate">{row.item.label}</span>
                  {row.item.badges}
                  {row.item.hint && <span className="shrink-0 text-[11px] text-fg-3">{row.item.hint}</span>}
                </div>
              ),
            )}
          </div>
          {footer && <div className="combo-footer">{footer(close)}</div>}
        </div>
      )}
    </div>
  );
}

// ── Badge ──

export function Badge({ children, tone = 'plain', title }: { children: ReactNode; tone?: 'plain' | 'good' | 'warn' | 'bad' | 'accent' | 'mono'; title?: string }) {
  return (
    <span className={`badge badge-${tone}`} title={title}>
      {children}
    </span>
  );
}

export function HealthDot({ health, uptime }: { health: string; uptime?: number | null }) {
  const color = { good: 'bg-good', fair: 'bg-warn', poor: 'bg-bad' }[health] ?? 'bg-idle';
  const label = { good: 'Sehat', fair: 'Kurang stabil', poor: 'Sering gagal' }[health] ?? 'Kesehatan belum diketahui';
  return <span className={`inline-block size-2 shrink-0 rounded-full ${color}`} title={uptime != null ? `${label} · uptime ${uptime}%` : label} />;
}
