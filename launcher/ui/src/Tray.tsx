import { useEffect, useRef, useState, type ComponentProps } from 'react';
import { AppWindow, Globe, Play, Power, RotateCw, Square, type LucideIcon } from 'lucide-react';
import { post, useLauncher } from './api';
import { Dot, STATE_CAPTION } from './ui';

// Design size in CSS pixels.
const design = { width: 272, height: 340 };

// The page's scale follows the display scale and Windows' text size, which the shell cannot see,
// so the page sizes the popup: its design size in whole device pixels, read by TrayPopup.cs from
// data-size before each opening. The root then fits that size exactly, so its border stays the
// outermost pixel although the WebView rounds its viewport up.
function useFit() {
  const [scale, setScale] = useState(devicePixelRatio);
  useEffect(() => {
    const query = matchMedia(`(resolution: ${scale}dppx)`);
    const changed = () => setScale(devicePixelRatio);
    query.addEventListener('change', changed);
    return () => query.removeEventListener('change', changed);
  }, [scale]);
  const width = Math.round(design.width * scale);
  const height = Math.round(design.height * scale);
  useEffect(() => {
    document.documentElement.dataset.size = `${width}x${height}`;
  }, [width, height]);
  return { width: `${width / scale}px`, height: `${height / scale}px` };
}

// The notification-area menu. The launcher keeps this page loaded in a small hidden popup
// (TrayPopup.cs), shows it where the icon was clicked and hides it when it loses focus.
export function Tray() {
  const fit = useFit();
  const state = useLauncher(store => store.state);
  const [confirmExit, setConfirmExit] = useState(false);
  const menu = useRef<HTMLDivElement>(null);

  // The page outlives many openings: forget a half-made exit confirmation when hidden.
  useEffect(() => {
    const visibility = () => {
      if (document.visibilityState === 'hidden') {
        setConfirmExit(false);
        delete menu.current?.dataset.keys;
      }
    };
    document.addEventListener('visibilitychange', visibility);
    return () => document.removeEventListener('visibilitychange', visibility);
  }, []);

  const dismiss = () => void post('/api/window/dismiss');
  // Closes the menu, then acts; a failure brings the main window up, where the panel explains.
  const act = (path: string) => {
    dismiss();
    void post(path)
      .then(result => {
        if (!result.ok) void post('/api/window/show');
      })
      .catch(() => void post('/api/window/show'));
  };

  // Menu keys: arrows move between the enabled items, Escape closes the menu. Like a native
  // menu opened with the mouse, no item is highlighted until an arrow is pressed (data-keys).
  useEffect(() => {
    const keydown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') return dismiss();
      if (!menu.current) return;
      const keyboard = 'keys' in menu.current.dataset;
      if ((event.key === 'Enter' || event.key === ' ') && !keyboard) return event.preventDefault();
      if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
      event.preventDefault();
      const items = [...menu.current.querySelectorAll<HTMLButtonElement>('[role=menuitem]:enabled')];
      const current = keyboard ? items.indexOf(document.activeElement as HTMLButtonElement) : -1;
      menu.current.dataset.keys = '';
      const next = current < 0 ? (event.key === 'ArrowDown' ? 0 : items.length - 1) : (current + (event.key === 'ArrowDown' ? 1 : items.length - 1)) % items.length;
      items[next]?.focus();
    };
    window.addEventListener('keydown', keydown);
    return () => window.removeEventListener('keydown', keydown);
  });

  const running = state?.running ?? false;
  const busy = state?.state === 'busy';
  // An installed service keeps the server running after the launcher exits.
  const service = state?.serviceInstalled ?? false;
  return (
    <div style={fit} className="flex flex-col overflow-hidden rounded-[8px] border-2 border-edge bg-canvas p-1.5">
      <div className="rounded-[6px] border border-line bg-code px-3 pt-2.5 pb-3">
        <div className="flex items-center gap-2">
          <span className="flex-1 text-[13px] font-bold tracking-tight">FreeLLMAPI</span>
          <span className="font-mono text-[10.5px] text-fg-3">launcher {state?.version}</span>
        </div>
        <dl className="mt-2 grid grid-cols-[52px_1fr] gap-y-1 text-[12px]">
          <dt className="text-fg-3">Server</dt>
          <dd className="flex items-center gap-1.5 truncate">
            <Dot state={state?.state} />
            {state?.title ?? '…'}
          </dd>
          <dt className="text-fg-3">Version</dt>
          <dd className="truncate font-mono text-[11.5px]">
            {state?.upstreamVersion ?? '—'}
            {(state?.updateBehind ?? 0) > 0 && (
              <span className="text-warn"> → {state?.latestVersion ?? `+${state?.updateBehind}`}</span>
            )}
          </dd>
          <dt className="text-fg-3">Address</dt>
          <dd className="truncate font-mono text-[11.5px]">{state ? `${state.host}:${state.port}` : '—'}</dd>
          <dt className="text-fg-3">Node</dt>
          <dd className="truncate font-mono text-[11.5px]">{state?.nodeVersion ? `v${state.nodeVersion}` : '—'}</dd>
        </dl>
      </div>
      <div ref={menu} role="menu" className="mt-auto flex flex-col">
        <Item icon={AppWindow} strong onClick={() => act('/api/window/show')}>
          Show FreeLLMAPI
        </Item>
        <Item icon={Globe} onClick={() => act('/api/open/browser')}>
          Open in browser
        </Item>
        <hr className="mx-2.5 my-1 border-line" />
        {/* A toggle, as in the control panel: it reads the server's state, and on hover (or when picked with the arrows)
            says what a click does. Both captions are stacked in one cell. */}
        <button
          type="button"
          role="menuitem"
          aria-label={running ? 'Stop server' : 'Start server'}
          disabled={!state?.canToggle}
          className={`tray-toggle ${running ? 'is-on' : 'is-off'} group flex h-8 cursor-pointer items-center gap-2.5 rounded-[6px] px-2.5 text-left text-[13px] outline-none enabled:hover:bg-accent/25 in-data-keys:focus:bg-accent/25 disabled:cursor-default disabled:text-disabled`}
          onClick={() => act('/api/server/toggle')}
        >
          <span className="grid size-4 place-items-center">
            <span className="tt-state col-start-1 row-start-1 grid place-items-center">
              <Dot state={state?.state} />
            </span>
            <span className="tt-action col-start-1 row-start-1">
              {running ? <Square size={16} strokeWidth={1.9} /> : <Play size={16} strokeWidth={1.9} />}
            </span>
          </span>
          <span className="grid flex-1">
            <span className="tt-state col-start-1 row-start-1">{STATE_CAPTION[state?.state ?? 'stopped']}</span>
            <span className="tt-action col-start-1 row-start-1">{running ? 'Stop server' : 'Start server'}</span>
          </span>
        </button>
        <Item icon={RotateCw} disabled={!state?.canRestart} onClick={() => act('/api/server/restart')}>
          Restart server
        </Item>
        <hr className="mx-2.5 my-1 border-line" />
        {confirmExit ? (
          <div className="flex h-8 items-center gap-1.5 px-2.5 text-[12px]">
            <span className="flex-1 truncate text-warn">Server ikut stop.</span>
            <button type="button" role="menuitem" className="btn btn-sm btn-danger" onClick={() => act('/api/window/exit')}>
              Exit
            </button>
            <button type="button" role="menuitem" className="btn btn-sm" onClick={() => setConfirmExit(false)}>
              Cancel
            </button>
          </div>
        ) : (
          <Item
            icon={Power}
            disabled={busy}
            hint={busy ? (state?.busyTitle ?? undefined) : service && running ? 'server tetap running' : undefined}
            onClick={() => (running && !service ? setConfirmExit(true) : act('/api/window/exit'))}
          >
            Exit
          </Item>
        )}
      </div>
    </div>
  );
}

function Item({ icon: Icon, hint, strong, children, ...props }: ComponentProps<'button'> & { icon: LucideIcon; hint?: string; strong?: boolean }) {
  return (
    <button
      type="button"
      role="menuitem"
      className={`group flex h-8 cursor-pointer items-center gap-2.5 rounded-[6px] px-2.5 text-left text-[13px] outline-none enabled:hover:bg-accent/25 in-data-keys:focus:bg-accent/25 disabled:cursor-default disabled:text-disabled ${strong ? 'font-bold' : ''}`}
      {...props}
    >
      <Icon size={16} strokeWidth={1.9} className="text-fg-2 group-disabled:text-disabled" />
      <span className="flex-1">{children}</span>
      {hint && <span className="truncate font-mono text-[11px] text-fg-3">{hint}</span>}
    </button>
  );
}
