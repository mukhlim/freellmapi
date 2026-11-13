import { useEffect, useState, type ReactNode } from 'react';
import { Bot, Check, ChevronDown, Copy, Eye, EyeOff, Plug, ShieldCheck, UserRound } from 'lucide-react';
import { get, post, put, useLauncher } from './api';
import { Button, Section } from './ui';

type KeyResult = { key: string | null; error: string | null };

// What coding agents (ZCode, Cline, …) should be given with model "auto". Context 128K still
// fits nearly every tool-capable free model after the router's 1.25 safety factor
// (router.ts fitsContextWindow); 32K output stays under most free models' output caps.
const agentSuggestions = [
  { label: 'Model', value: 'auto' },
  { label: 'Context', value: '128000' },
  { label: 'Output', value: '32000' },
];

// The values people paste into their apps: base URLs, the unified key, and agent settings.
export function ConnectionSections() {
  const state = useLauncher(store => store.state);
  const [key, setKey] = useState<KeyResult | null>(null);
  const [reveal, setReveal] = useState(false);

  // Read again once the server runs: its first start creates the database and the key.
  const running = state?.running ?? false;
  useEffect(() => {
    get<KeyResult>('/api/unified-key').then(setKey, (e: Error) => setKey({ key: null, error: e.message }));
  }, [running]);

  // Fresh at copy time, so a key regenerated in the dashboard is never copied stale.
  const currentKey = async () => {
    const latest = await get<KeyResult>('/api/unified-key');
    setKey(latest);
    return latest.key;
  };

  const keyDisplay = key?.key ? (reveal ? key.key : mask(key.key)) : (key?.error ?? 'Loading…');

  return (
    <>
      <Section title="Connection" icon={Plug} summary={<span className="font-mono">{bare(state?.anthropicUrl)}</span>}>
        <CopyField label="OpenAI" value={state?.apiUrl ?? ''} display={bare(state?.apiUrl)} />
        <CopyField label="Anthropic" value={state?.anthropicUrl ?? ''} display={bare(state?.anthropicUrl)} />
        <CopyField label="API key" value={currentKey} display={keyDisplay} muted={!key?.key}>
          <button
            type="button"
            className="input-addon"
            disabled={!key?.key}
            onClick={() => setReveal(!reveal)}
            aria-label={reveal ? 'Hide API key' : 'Show API key'}
            title={reveal ? 'Hide' : 'Show'}
          >
            {reveal ? <EyeOff size={15} strokeWidth={2} /> : <Eye size={15} strokeWidth={2} />}
          </button>
        </CopyField>
        {state?.lanUrl && <CopyField label="LAN" value={`${state.lanUrl}/v1`} display={bare(`${state.lanUrl}/v1`)} />}
      </Section>

      <Section title="Coding agent" icon={Bot} summary={<span className="font-mono">auto · 128K/32K</span>}>
        {agentSuggestions.map(item => (
          <CopyField key={item.label} label={item.label} value={item.value} />
        ))}
        <p className="text-[11.5px] leading-relaxed text-fg-3">
          Untuk ZCode, Cline, dan sejenisnya. Turunkan context ke 100000 bila menambah Groq atau Cerebras.
        </p>
      </Section>

      <SignInSection />
    </>
  );
}

type SessionChoice = { hours: number; label: string };
type DashboardSession = { hours: number; choices: SessionChoice[]; passwordHint: string };

// The FreeLLMAPI dashboard sign-in in this window (the account button in the title bar): how long it lasts, your password
// hint, and the dashboard's own Change password dialog.
function SignInSection() {
  const [session, setSession] = useState<DashboardSession | null>(null);
  const [hint, setHint] = useState('');
  const [note, setNote] = useState<string | null>(null);

  const load = () =>
    get<DashboardSession>('/api/ui/dashboard-session').then(d => {
      setSession(d);
      setHint(d.passwordHint);
    });
  useEffect(() => void load().catch(() => {}), []);

  const flash = (text: string) => {
    setNote(text);
    setTimeout(() => setNote(null), 2000);
  };
  const choose = async (hours: number) => {
    const r = await put('/api/ui/dashboard-session', { hours });
    if (!r.ok) flash(r.error ?? 'Gagal menyimpan.');
    await load();
  };
  const saveHint = async () => {
    if (hint.trim() === (session?.passwordHint ?? '')) return;
    const r = await put('/api/ui/password-hint', { hint });
    flash(r.ok ? (hint.trim() ? 'Hint disimpan' : 'Hint dihapus') : (r.error ?? 'Gagal menyimpan.'));
    await load();
  };

  const label = session?.choices.find(c => c.hours === session.hours)?.label.replace(/ \(.*\)$/, '') ?? '';

  return (
    <Section title="Sign-in" icon={UserRound} summary={<span>{label}</span>}>
      <div
        className="input-group"
        title={'Berapa lama login ke dashboard FreeLLMAPI bertahan di window ini (tombol akun di title bar). FreeLLMAPI sendiri menyimpannya 30 hari; pilihan yang lebih pendek membuat window logout lebih cepat.'}
      >
        <span className="input-label">Lasts</span>
        {/* The native arrow sits flush against the border; this one is the panel's own chevron, with room on its right. */}
        <select
          className="input-bare font-sans! cursor-pointer appearance-none pr-8"
          aria-label="Dashboard sign-in lasts"
          value={session ? String(session.hours) : ''}
          onChange={event => void choose(Number(event.target.value))}
        >
          {session?.choices.map(c => (
            <option key={c.hours} value={String(c.hours)} className="bg-black text-fg">
              {c.label}
            </option>
          ))}
        </select>
        {/* In a box the size of a copy button (.input-addon), so the chevron lines up with the copy icons above. */}
        <span className="pointer-events-none -ml-8 grid w-8 flex-none place-items-center border-l border-transparent text-fg-3">
          <ChevronDown size={15} strokeWidth={2} />
        </span>
      </div>
      <div
        className="input-group"
        title={'Tampil di bawah kotak password di form Sign in dashboard di window ini. Disimpan di PC ini sebagai teks biasa, jadi tulis pengingat, bukan password-nya.'}
      >
        <span className="input-label">Hint</span>
        <input
          className="input-bare font-sans! placeholder:text-fg-3 placeholder:italic"
          maxLength={200}
          placeholder="Pengingat, bukan password"
          aria-label="Password hint"
          value={hint}
          onChange={event => setHint(event.target.value)}
          onKeyDown={event => event.key === 'Enter' && event.currentTarget.blur()}
          onBlur={() => void saveHint()}
        />
      </div>
      <Button
        icon={ShieldCheck}
        title="Membuka dialog Change password milik dashboard FreeLLMAPI. Dialog itu meminta password lama."
        onClick={() => void post('/api/window/change-password')}
      >
        Change password
      </Button>
      {note && <p className="text-[11.5px] text-fg-3">{note}</p>}
    </Section>
  );
}

// The panel is narrow: show the last four characters, which is how people recognise a key.
function mask(key: string) {
  return '•'.repeat(8) + key.slice(-4);
}

// Shown without the scheme to fit the panel; copied in full.
function bare(url: string | undefined) {
  return (url ?? '').replace(/^https?:\/\//, '');
}

// One control: a label, the value and its copy button share the input's border.
function CopyField({
  label,
  value,
  display,
  muted = false,
  children,
}: {
  label: string;
  value: string | (() => Promise<string | null>);
  display?: string;
  muted?: boolean;
  children?: ReactNode;
}) {
  const [copied, setCopied] = useState(false);
  const copy = async () => {
    const text = typeof value === 'string' ? value : await value();
    if (!text) return;
    await navigator.clipboard.writeText(text);
    setCopied(true);
    setTimeout(() => setCopied(false), 1200);
  };
  return (
    <div className="input-group">
      <span className="input-label">{label}</span>
      <input
        className={`input-bare ${muted ? 'text-fg-3! italic' : ''}`}
        readOnly
        value={display ?? (typeof value === 'string' ? value : '')}
        aria-label={label}
        title={typeof value === 'string' ? value : undefined}
        onFocus={event => event.currentTarget.select()}
      />
      {children}
      <button type="button" className="input-addon" disabled={muted} onClick={() => void copy()} aria-label={`Copy ${label}`} title={`Copy ${label}`}>
        {copied ? <Check size={15} strokeWidth={2.2} className="text-good" /> : <Copy size={15} strokeWidth={2} />}
      </button>
    </div>
  );
}
