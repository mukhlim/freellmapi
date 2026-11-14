import { useEffect, useRef } from 'react';
import { useLauncher, type LauncherState } from './api';

// The ring's own clock, in seconds: it only advances while frames are drawn, and by at most 0.1 s a frame. When the
// window stalls or is hidden the motion stops and carries on from the same place, instead of jumping ahead the way a
// CSS animation does; kept in sessionStorage so a reload of the tab does not send it back to zero either.
const CLOCK_KEY = 'hud-clock';
let hudClock: number | null = null; // read from sessionStorage on first use (tests import this file without a DOM)
const saveClock = () => {
  try {
    if (hudClock !== null) sessionStorage.setItem(CLOCK_KEY, String(hudClock));
  } catch {
    /* no storage: start from zero next time */
  }
};
const saveWhenHidden = () => document.hidden && saveClock();

/** Turns the three moving parts from one clock: degrees per second for the accent arcs, the dashed ring and the core. */
function useHudMotion() {
  const slow = useRef<SVGGElement>(null);
  const back = useRef<SVGCircleElement>(null);
  const core = useRef<SVGGElement>(null);
  useEffect(() => {
    if (hudClock === null) {
      try {
        hudClock = Number(sessionStorage.getItem(CLOCK_KEY)) || 0;
      } catch {
        hudClock = 0;
      }
    }
    const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)');
    addEventListener('pagehide', saveClock);
    document.addEventListener('visibilitychange', saveWhenHidden);
    let last: number | null = null;
    let frame = requestAnimationFrame(function tick(now) {
      frame = requestAnimationFrame(tick);
      let t = hudClock ?? 0;
      if (last !== null && !reduceMotion.matches) t += Math.min(Math.max((now - last) / 1000, 0), 0.1);
      hudClock = t;
      last = now;
      const turn = (el: SVGElement | null, degPerSec: number) =>
        el?.setAttribute('transform', `rotate(${((t * degPerSec) % 360).toFixed(3)} ${C} ${C})`);
      turn(slow.current, 6); // once a minute
      turn(back.current, -9); // the other way, once in 40 s
      turn(core.current, 15); // once in 24 s
    });
    return () => {
      cancelAnimationFrame(frame);
      removeEventListener('pagehide', saveClock);
      document.removeEventListener('visibilitychange', saveWhenHidden);
      saveClock();
    };
  }, []);
  return { slow, back, core };
}

// A Jarvis-style status ring for the Server tab: four arcs (server, API, network, LAN), each in
// the colour of its status, a glowing dot per arc on the inner ring, and a slowly turning core.
// Everything comes from the launcher's state (health check every 2 s).

type Status = 'on' | 'wait' | 'bad' | 'off' | 'disabled';
type Segment = { label: string; status: Status; tip: string };

const C = 120; // Centre of the 240×240 view box.

const stroke: Record<Status, string> = {
  on: 'var(--color-good)',
  wait: 'var(--color-warn)',
  bad: 'var(--color-bad)',
  off: 'var(--color-idle)',
  disabled: 'var(--color-edge)',
};
const fill: Record<Status, string> = {
  on: 'rgb(67 160 71 / 0.22)',
  wait: 'rgb(249 168 37 / 0.18)',
  bad: 'rgb(229 57 53 / 0.2)',
  off: 'rgb(158 158 158 / 0.1)',
  disabled: 'rgb(74 86 112 / 0.12)',
};

function segments(state: LauncherState | null): Segment[] {
  const s = state?.state;
  const up = s === 'running' || s === 'external';
  const server: Status = up ? 'on' : s === 'starting' || s === 'busy' ? 'wait' : s === 'crashed' ? 'bad' : 'off';
  const api: Status = !up ? 'off' : state?.apiMs != null ? 'on' : 'bad';
  const net: Status = state?.internet === true ? 'on' : state?.internet === false ? 'bad' : 'wait';
  const lan: Status = !state?.allowLan ? 'disabled' : !up ? 'off' : state.lanUrl ? 'on' : 'bad';
  return [
    { label: 'SERVER', status: server, tip: `Server: ${state?.title ?? '…'}` },
    {
      label: 'API',
      status: api,
      tip: api === 'on' ? `API /v1 menjawab dalam ${state?.apiMs} ms.` : up ? 'API /v1 tidak menjawab.' : 'Server tidak running.',
    },
    {
      label: 'NETWORK',
      status: net,
      tip: net === 'on' ? 'Internet tersambung (provider bisa dihubungi).' : net === 'bad' ? 'Tidak ada internet: provider tidak bisa dihubungi.' : 'Status internet tidak diketahui.',
    },
    {
      label: 'LAN',
      status: lan,
      tip: lan === 'disabled' ? 'LAN access off: hanya dari PC ini.' : lan === 'on' ? `LAN: ${state?.lanUrl}` : 'LAN access on, tapi tidak ada alamat LAN.',
    },
  ];
}

const rad = (deg: number) => ((deg - 90) * Math.PI) / 180; // 0° at the top, clockwise.
const at = (r: number, deg: number) => [C + r * Math.cos(rad(deg)), C + r * Math.sin(rad(deg))] as const;

/** A band between two radii from `a` to `b` degrees. */
function band(r1: number, r2: number, a: number, b: number) {
  const [x1, y1] = at(r2, a);
  const [x2, y2] = at(r2, b);
  const [x3, y3] = at(r1, b);
  const [x4, y4] = at(r1, a);
  const large = b - a > 180 ? 1 : 0;
  return `M${x1} ${y1} A${r2} ${r2} 0 ${large} 1 ${x2} ${y2} L${x3} ${y3} A${r1} ${r1} 0 ${large} 0 ${x4} ${y4} Z`;
}

/** An arc for text to follow; on the lower half it runs the other way, so the text stays upright. */
function textArc(r: number, a: number, b: number) {
  const mid = (a + b) / 2;
  const flip = mid > 90 && mid < 270;
  const [sx, sy] = at(r, flip ? b : a);
  const [ex, ey] = at(r, flip ? a : b);
  return `M${sx} ${sy} A${r} ${r} 0 0 ${flip ? 0 : 1} ${ex} ${ey}`;
}

function arc(r: number, a: number, b: number) {
  const [sx, sy] = at(r, a);
  const [ex, ey] = at(r, b);
  return `M${sx} ${sy} A${r} ${r} 0 ${b - a > 180 ? 1 : 0} 1 ${ex} ${ey}`;
}

export function Hud() {
  const state = useLauncher(store => store.state);
  const list = segments(state);
  const counted = list.filter(item => item.status !== 'disabled');
  const online = counted.filter(item => item.status === 'on').length;
  const verdict = online === counted.length ? 'ONLINE' : online === 0 ? 'OFFLINE' : 'DEGRADED';
  const verdictColor = verdict === 'ONLINE' ? 'text-accent-2' : verdict === 'OFFLINE' ? 'text-bad' : 'text-warn';
  const motion = useHudMotion();

  return (
    // Shrinks (down to min-h) when the panel is short, after the sections below have folded.
    <div className="hud flex min-h-[170px] shrink flex-col items-center gap-1.5 pb-1">
      <svg viewBox="0 0 240 240" className="min-h-0 w-full max-w-[240px] flex-1 basis-[240px]" role="img" aria-label={`Status ${online}/${counted.length} ${verdict}`}>
        <defs>
          <radialGradient id="hud-core" cx="40%" cy="35%" r="70%">
            <stop offset="0%" stopColor="#f2d7b0" />
            <stop offset="55%" stopColor="#b9772f" />
            <stop offset="100%" stopColor="#5b3a17" />
          </radialGradient>
          <radialGradient id="hud-glow" r="50%">
            <stop offset="0%" stopColor="#9ecbff" stopOpacity="0.25" />
            <stop offset="100%" stopColor="#9ecbff" stopOpacity="0" />
          </radialGradient>
          <filter id="hud-blur" x="-100%" y="-100%" width="300%" height="300%">
            <feGaussianBlur stdDeviation="2.2" />
          </filter>
        </defs>

        {/* Soft glow behind it all. */}
        <circle cx={C} cy={C} r={118} fill="url(#hud-glow)" />

        {/* Outer tick ring, every sixth tick longer. */}
        <g stroke="var(--color-fg-3)" strokeOpacity="0.45">
          {Array.from({ length: 72 }, (_, i) => {
            const long = i % 6 === 0;
            const [x1, y1] = at(long ? 108 : 111, i * 5);
            const [x2, y2] = at(115, i * 5);
            return <line key={i} x1={x1} y1={y1} x2={x2} y2={y2} strokeWidth={long ? 1.2 : 0.7} />;
          })}
        </g>

        {/* Turning blue accent arcs just inside the ticks. */}
        <g ref={motion.slow} fill="none" stroke="#4ea3d8" strokeWidth="2.2" strokeLinecap="round">
          <path d={arc(104, 300, 352)} />
          <path d={arc(104, 60, 118)} />
          <path d={arc(104, 160, 196)} />
          <path d={arc(104, 222, 250)} />
        </g>

        {/* The four status arcs with their labels. */}
        {list.map((item, i) => {
          const a = -45 + i * 90 + 6;
          const b = a + 78;
          return (
            // data-launcher-title: the launcher's own tooltip (PageChrome), never the browser's.
            <g key={item.label} data-launcher-title={item.tip} className="cursor-default">
              <path d={band(80, 96, a, b)} fill={fill[item.status]} stroke={stroke[item.status]} strokeWidth="1.3" strokeLinejoin="round" />
              <path id={`hud-label-${i}`} d={textArc(88, a, b)} fill="none" />
              <text
                fill={item.status === 'disabled' ? 'var(--color-fg-3)' : stroke[item.status]}
                fontSize="8.5"
                fontFamily="'Cascadia Mono', Consolas, monospace"
                letterSpacing="2"
                dominantBaseline="central"
              >
                <textPath href={`#hud-label-${i}`} startOffset="50%" textAnchor="middle">
                  {item.label}
                </textPath>
              </text>
            </g>
          );
        })}

        {/* Dashed inner ring, turning the other way, with a glowing dot per status. */}
        <circle ref={motion.back} cx={C} cy={C} r={64} fill="none" stroke="#c08a4a" strokeOpacity="0.7" strokeWidth="1" strokeDasharray="3 4" />
        {list.map((item, i) => {
          const [x, y] = at(64, -45 + i * 90 + 45);
          const color = stroke[item.status];
          return (
            <g key={item.label}>
              <circle cx={x} cy={y} r={6} fill={color} opacity={item.status === 'disabled' ? 0 : 0.55} filter="url(#hud-blur)" />
              <circle cx={x} cy={y} r={3.6} fill={color} stroke="#0b0f14" strokeWidth="1" opacity={item.status === 'disabled' ? 0.4 : 1} />
            </g>
          );
        })}

        {/* The core: three orbits around a nucleus. */}
        <g ref={motion.core} fill="none" stroke="#7fb6d6" strokeOpacity="0.75" strokeWidth="1">
          {[0, 60, 120].map(angle => (
            <g key={angle} transform={`rotate(${angle} ${C} ${C})`}>
              <ellipse cx={C} cy={C} rx={44} ry={15} />
              <circle cx={C + 44} cy={C} r={2.3} fill="#cfe8ff" stroke="none" />
            </g>
          ))}
        </g>
        <circle cx={C} cy={C} r={11} fill="url(#hud-core)" />
        <circle cx={C - 3} cy={C - 4} r={3.2} fill="#fff6e8" opacity="0.6" />
      </svg>

      <div className={`font-mono text-[11px] tracking-[.35em] ${verdictColor}`}>
        {online}/{counted.length} · {verdict}
      </div>
      <div className="font-mono text-[10.5px] text-fg-3">
        API {state?.apiMs != null ? `${state.apiMs} ms` : '—'} · NET {state?.internet === true ? 'online' : state?.internet === false ? 'offline' : '?'} ·{' '}
        {state?.allowLan ? 'LAN' : 'local'}
      </div>
    </div>
  );
}
