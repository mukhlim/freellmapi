import { useEffect, useState, type ReactNode } from 'react';
import { Bot, Check, Copy, Eye, EyeOff, Plug } from 'lucide-react';
import { get, useLauncher } from './api';
import { Section } from './ui';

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

  const keyDisplay = key?.key ? (reveal ? key.key : mask(key.key)) : (key?.error ?? 'Memuat…');

  return (
    <>
      <Section title="Koneksi" icon={Plug} summary={<span className="font-mono">{bare(state?.anthropicUrl)}</span>}>
        <CopyField label="OpenAI" value={state?.apiUrl ?? ''} display={bare(state?.apiUrl)} />
        <CopyField label="Anthropic" value={state?.anthropicUrl ?? ''} display={bare(state?.anthropicUrl)} />
        <CopyField label="API key" value={currentKey} display={keyDisplay} muted={!key?.key}>
          <button
            type="button"
            className="input-addon"
            disabled={!key?.key}
            onClick={() => setReveal(!reveal)}
            aria-label={reveal ? 'Sembunyikan API key' : 'Tampilkan API key'}
            title={reveal ? 'Sembunyikan' : 'Tampilkan'}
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
    </>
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
      <button type="button" className="input-addon" disabled={muted} onClick={() => void copy()} aria-label={`Salin ${label}`} title={`Salin ${label}`}>
        {copied ? <Check size={15} strokeWidth={2.2} className="text-good" /> : <Copy size={15} strokeWidth={2} />}
      </button>
    </div>
  );
}
