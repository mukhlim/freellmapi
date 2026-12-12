import { useEffect, useRef } from 'react';
import { useLauncher, type LauncherState } from './api';

// The ring's own clock, in seconds: it only advances while frames are drawn, and by at most 0.1 s a frame. When the
// window stalls or is hidden the motion stops and carries on from the same place, instead of jumping ahead the way a
// CSS animation does; kept in sessionStorage so a reload of the tab does not send it back to zero either.
const CLOCK_KEY = 'hud-clock';
const SPIN_KEY = 'hud-spin';
let hudClock: number | null = null; // read from sessionStorage on first use (tests import this file without a DOM)
// How far the status arcs have turned (degrees, 0..360). They turn left only while every part is green and stop where
// they are when one is not.
let hudSpin = 0;
const SPIN_RATE = 5; // degrees per second: once round in 72 s
const saveClock = () => {
  try {
    if (hudClock !== null) sessionStorage.setItem(CLOCK_KEY, String(hudClock));
    sessionStorage.setItem(SPIN_KEY, String(hudSpin));
  } catch {
    /* no storage: start from zero next time */
  }
};
const saveWhenHidden = () => document.hidden && saveClock();

const ATOM_COLOR: Record<Status, string> = { on: '#43a047', wait: '#f9a825', bad: '#e53935', off: '#9e9e9e', disabled: '#4a5670' };
const SVG_NS = 'http://www.w3.org/2000/svg';
const svgEl = (tag: string, attrs: Record<string, string | number>) => {
  const e = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, String(v));
  return e;
};
type Atom = { orbits: { g: SVGElement; halo: SVGElement; ring: SVGElement; dot: SVGElement }[]; nucleus: SVGElement; spheres: SVGElement[] };

/** The atom's parts, built once inside its (otherwise empty) group: React never renders children there. */
function buildAtom(host: SVGGElement): Atom {
  const orbits = [0, 1, 2, 3].map(() => {
    const ellipse = svgEl('ellipse', { cx: 0, cy: 0, rx: 46, ry: 16, fill: 'none', stroke: '#7fb6d6', 'stroke-opacity': 0.55, 'stroke-width': 1 });
    const halo = svgEl('circle', { r: 5.5, filter: 'url(#hud-blur)' });
    const ring = svgEl('circle', { r: 3.6, fill: 'none', 'stroke-width': 1 });
    const dot = svgEl('circle', { r: 2.2 });
    const g = svgEl('g', {});
    g.append(ellipse, halo, ring, dot);
    return { g, halo, ring, dot };
  });
  const nucleus = svgEl('g', {});
  const spheres = Array.from({ length: 7 }, (_, k) => svgEl('circle', { r: 5.2, fill: `url(#hud-${k % 2 === 0 ? 'cool' : 'warm'})` }));
  host.replaceChildren(...orbits.map(o => o.g), svgEl('circle', { cx: C, cy: C, r: 22, fill: 'url(#hud-nucleus)' }), nucleus);
  return { orbits, nucleus, spheres };
}

/**
 * The atom, as in OmniRouter: one tilted orbit per part, the orbits precessing slowly, each with an electron in its part's
 * colour that runs along it while the part is up (still while it is down), round a nucleus of seven shaded spheres turning
 * slowly, the ones behind drawn first.
 */
function drawAtom(atom: Atom, parts: Status[], t: number) {
  const pulse = 0.5 + 0.5 * Math.sin(t * 5);
  atom.orbits.forEach((o, i) => {
    const part = parts[i] ?? 'off';
    const color = ATOM_COLOR[part];
    const moving = part === 'on' || part === 'wait';
    o.g.setAttribute('transform', `translate(${C} ${C}) rotate(${(i * 45 + t * 4).toFixed(3)})`);
    const phase = i * 1.7 + (moving ? t * (1.1 + i * 0.17) : 0);
    const x = (46 * Math.cos(phase)).toFixed(2);
    const y = (16 * Math.sin(phase)).toFixed(2);
    for (const c of [o.halo, o.ring, o.dot]) {
      c.setAttribute('cx', x);
      c.setAttribute('cy', y);
    }
    o.halo.setAttribute('fill', color);
    o.halo.setAttribute('opacity', String(part === 'disabled' ? 0 : part === 'wait' ? (0.25 + 0.5 * pulse).toFixed(2) : moving ? 0.6 : 0.25));
    o.ring.setAttribute('stroke', color);
    o.dot.setAttribute('fill', part === 'on' ? '#ffffff' : color);
    const dim = String(part === 'disabled' ? 0.35 : 1);
    o.ring.setAttribute('opacity', dim);
    o.dot.setAttribute('opacity', dim);
  });
  const n = 8.5;
  const placed = atom.spheres
    .map((s, k) => {
      if (k === 0) return { s, depth: 0, x: C, y: C };
      const a = (((k - 1) * 60 - t * 25) * Math.PI) / 180;
      return { s, depth: Math.sin(a), x: C + n * 0.68 * Math.cos(a), y: C + n * 0.5 * Math.sin(a) - n * 0.08 };
    })
    .sort((p, q) => p.depth - q.depth);
  for (const p of placed) {
    p.s.setAttribute('cx', p.x.toFixed(2));
    p.s.setAttribute('cy', p.y.toFixed(2));
  }
  atom.nucleus.replaceChildren(...placed.map(p => p.s));
}

/**
 * Moves the ring from one clock: the accent arcs, the dashed ring (degrees per second), the atom, whose electrons follow
 * `parts`, and the status arcs, which turn left while every part is on. Their labels' paths flip as they pass the sides,
 * so the text stays upright.
 */
function useHudMotion(parts: Status[]) {
  const slow = useRef<SVGGElement>(null);
  const back = useRef<SVGCircleElement>(null);
  const atomHost = useRef<SVGGElement>(null);
  const spin = useRef<SVGGElement>(null);
  const labels = useRef<(SVGPathElement | null)[]>([]);
  const status = useRef(parts);
  status.current = parts;
  useEffect(() => {
    if (hudClock === null) {
      try {
        hudClock = Number(sessionStorage.getItem(CLOCK_KEY)) || 0;
        hudSpin = Number(sessionStorage.getItem(SPIN_KEY)) || 0;
      } catch {
        hudClock = 0;
      }
    }
    const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)');
    addEventListener('pagehide', saveClock);
    document.addEventListener('visibilitychange', saveWhenHidden);
    let last: number | null = null;
    let atom: Atom | null = null;
    let frame = requestAnimationFrame(function tick(now) {
      frame = requestAnimationFrame(tick);
      let t = hudClock ?? 0;
      const dt = last !== null && !reduceMotion.matches ? Math.min(Math.max((now - last) / 1000, 0), 0.1) : 0;
      t += dt;
      hudClock = t;
      last = now;
      const turn = (el: SVGElement | null, degPerSec: number) =>
        el?.setAttribute('transform', `rotate(${((t * degPerSec) % 360).toFixed(3)} ${C} ${C})`);
      turn(slow.current, 6); // once a minute
      turn(back.current, -9); // the other way, once in 40 s
      if (status.current.every(part => part === 'on')) hudSpin = (((hudSpin - dt * SPIN_RATE) % 360) + 360) % 360;
      spin.current?.setAttribute('transform', `rotate(${hudSpin.toFixed(3)} ${C} ${C})`);
      labels.current.forEach((path, i) => {
        const d = labelArc(i, hudSpin);
        if (path && path.getAttribute('d') !== d) path.setAttribute('d', d);
      });
      const host = atomHost.current;
      if (host) drawAtom((atom ??= buildAtom(host)), status.current, t);
    });
    return () => {
      cancelAnimationFrame(frame);
      removeEventListener('pagehide', saveClock);
      document.removeEventListener('visibilitychange', saveWhenHidden);
      saveClock();
    };
  }, []);
  return { slow, back, atomHost, spin, labels };
}

// A Jarvis-style status ring for the Server tab: four arcs (server, API, network, OpenCode), each in
// the colour of its status, a glowing dot per arc on the inner ring, and an atom whose electrons run while their part is up.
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
  const agent = state?.agent;
  // Not started yet is not a fault: OpenCode starts when the Code pane is first opened.
  const code: Status = agent === 'running' ? 'on' : agent === 'starting' ? 'wait' : agent === 'failed' ? 'bad' : 'disabled';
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
      label: 'OPENCODE',
      status: code,
      tip:
        code === 'on'
          ? 'OpenCode (coding agent) running.'
          : code === 'wait'
            ? 'OpenCode sedang start…'
            : code === 'bad'
              ? `OpenCode gagal: ${state?.agentError ?? 'lihat log.'}`
              : 'OpenCode belum jalan: start saat pane Code dibuka.',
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

/**
 * An arc for text to follow; on the lower half it runs the other way, so the text stays upright. `turn`: how far the
 * group it is drawn in is rotated, which decides where it really is.
 */
function textArc(r: number, a: number, b: number, turn = 0) {
  const mid = ((((a + b) / 2 + turn) % 360) + 360) % 360;
  const flip = mid > 90 && mid < 270;
  const [sx, sy] = at(r, flip ? b : a);
  const [ex, ey] = at(r, flip ? a : b);
  return `M${sx} ${sy} A${r} ${r} 0 0 ${flip ? 0 : 1} ${ex} ${ey}`;
}

/** Status arc i spans these degrees (before the ring's turn). */
const span = (i: number) => [-45 + i * 90 + 6, -45 + i * 90 + 84] as const;
const labelArc = (i: number, turn: number) => textArc(88, ...span(i), turn);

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
  const motion = useHudMotion(list.map(item => item.status));

  return (
    // Shrinks (down to min-h) when the panel is short, after the sections below have folded.
    <div className="hud flex min-h-[170px] shrink flex-col items-center gap-1.5 pb-1">
      <svg viewBox="0 0 240 240" className="min-h-0 w-full max-w-[240px] flex-1 basis-[240px]" role="img" aria-label={`Status ${online}/${counted.length} ${verdict}`}>
        <defs>
          <radialGradient id="hud-warm" cx="35%" cy="30%" r="75%">
            <stop offset="0%" stopColor="#f8e2c2" />
            <stop offset="55%" stopColor="#c0813a" />
            <stop offset="100%" stopColor="#5b3a17" />
          </radialGradient>
          <radialGradient id="hud-cool" cx="35%" cy="30%" r="75%">
            <stop offset="0%" stopColor="#dff0ff" />
            <stop offset="55%" stopColor="#5b8fb8" />
            <stop offset="100%" stopColor="#1d3349" />
          </radialGradient>
          <radialGradient id="hud-nucleus" r="50%">
            <stop offset="0%" stopColor="#9ecbff" stopOpacity="0.45" />
            <stop offset="100%" stopColor="#9ecbff" stopOpacity="0" />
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

        {/* Dashed inner ring, turning the other way. */}
        <circle ref={motion.back} cx={C} cy={C} r={64} fill="none" stroke="#c08a4a" strokeOpacity="0.7" strokeWidth="1" strokeDasharray="3 4" />

        {/* The four status arcs with their labels and a glowing dot each on the dashed ring; they turn left while all are on. */}
        <g ref={motion.spin} transform={`rotate(${hudSpin.toFixed(3)} ${C} ${C})`}>
          {list.map((item, i) => {
            const [a, b] = span(i);
            return (
              // data-launcher-title: the launcher's own tooltip (PageChrome), never the browser's.
              <g key={item.label} data-launcher-title={item.tip} className="cursor-default">
                <path d={band(80, 96, a, b)} fill={fill[item.status]} stroke={stroke[item.status]} strokeWidth="1.3" strokeLinejoin="round" />
                <path
                  ref={el => {
                    motion.labels.current[i] = el;
                  }}
                  id={`hud-label-${i}`}
                  d={labelArc(i, hudSpin)}
                  fill="none"
                />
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
        </g>

        {/* The atom: drawn every frame by useHudMotion (drawAtom). */}
        <g ref={motion.atomHost} />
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
