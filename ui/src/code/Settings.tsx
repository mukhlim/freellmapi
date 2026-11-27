import { useCallback, useEffect, useMemo, useState, type ReactNode } from 'react';
import { Check, Copy, Eye, EyeOff, FlipHorizontal2, Pencil, Plug, Plus, RefreshCw, Search, Server, Settings2, Star, Trash2, X, Zap } from 'lucide-react';
import { code, tokens, useCode, type Preset, type Provider, type ProviderModel, type Providers } from './store';
import { Badge, Combo, HealthDot, Toggle } from './widgets';

type Page = 'providers' | 'general';

// Code → Settings: a window over the Code pane. Providers: the list (connected / not configured, presets, custom), and for
// the chosen one its address and key and its models (fetch, all on/off, invert, filter, on/off and default per model).
export function SettingsDialog({ onClose, initialProvider }: { onClose(): void; initialProvider?: string }) {
  const [page, setPage] = useState<Page>('providers');
  const status = useCode(s => s.status);

  useEffect(() => {
    const keydown = (event: KeyboardEvent) => event.key === 'Escape' && !event.defaultPrevented && onClose();
    window.addEventListener('keydown', keydown);
    return () => window.removeEventListener('keydown', keydown);
  }, [onClose]);

  return (
    <div className="absolute inset-0 z-30 flex items-center justify-center bg-black/65 p-2">
      <div role="dialog" aria-label="Settings" className="@container flex h-full max-h-[880px] w-full max-w-[1400px] flex-col overflow-hidden rounded-[10px] border-2 border-edge bg-canvas shadow-2xl">
        <header className="flex h-12 shrink-0 items-center gap-2 border-b border-line px-4">
          <Settings2 size={17} className="text-accent-2" />
          <h2 className="text-[15px] font-bold">Settings</h2>
          <button type="button" className="log-action log-action-close ml-auto" onClick={onClose} title="Tutup (Esc)">
            <X size={16} />
          </button>
        </header>
        <div className="flex min-h-0 flex-1">
          <nav className="flex w-14 shrink-0 flex-col gap-1 border-r border-line p-2 @4xl:w-48 @4xl:p-3">
            <NavItem icon={<Plug size={16} />} label="Providers" active={page === 'providers'} onClick={() => setPage('providers')} />
            <NavItem icon={<Server size={16} />} label="General" active={page === 'general'} onClick={() => setPage('general')} />
          </nav>
          <div className="min-w-0 flex-1">{page === 'providers' ? <ProvidersPage initial={initialProvider} /> : <GeneralPage />}</div>
        </div>
        <footer className="flex h-7 shrink-0 items-center border-t border-line bg-sunken text-[11.5px] text-fg-3">
          <span className="flex-1 px-3">{status?.fetching ? 'Fetching models…' : 'Ready'}</span>
          <span className="border-l border-line px-3">{status?.connected ?? 0} connected</span>
          <span className="border-l border-line px-3">
            {status?.modelsOn ?? 0} models on · {status?.modelsOff ?? 0} off
          </span>
        </footer>
      </div>
    </div>
  );
}

function NavItem({ icon, label, active, onClick }: { icon: ReactNode; label: string; active: boolean; onClick(): void }) {
  return (
    <button type="button" className={`side-item justify-center @4xl:justify-start ${active ? 'selected' : ''}`} onClick={onClick} title={label}>
      {icon}
      <span className="hidden text-[13px] font-semibold @4xl:inline">{label}</span>
    </button>
  );
}

// ───────────── Providers ─────────────

type Selection = { kind: 'provider'; id: string } | { kind: 'preset'; id: string } | { kind: 'custom' };
type Filter = 'all' | 'connected' | 'error' | 'off';

function useProviders() {
  const [data, setData] = useState<Providers | null>(null);
  const revision = useCode(s => s.status?.revision ?? 0);
  const fetching = useCode(s => s.status?.fetching ?? false);
  const load = useCallback(async () => setData(await code.get<Providers>('/providers')), []);
  useEffect(() => {
    void load();
  }, [load, revision, fetching]);
  return { data, load };
}

function ProvidersPage({ initial }: { initial?: string }) {
  const { data, load } = useProviders();
  const [selection, setSelection] = useState<Selection>(initial ? { kind: 'provider', id: initial } : { kind: 'provider', id: 'freellmapi' });
  const [filter, setFilter] = useState<Filter>('all');
  const [query, setQuery] = useState('');

  const providers = data?.providers ?? [];
  const presets = data?.presets ?? [];
  const state = (p: Provider): Filter => (p.connected ? 'connected' : p.error && p.enabled ? 'error' : 'off');
  const counts = {
    all: providers.length + presets.length,
    connected: providers.filter(p => state(p) === 'connected').length,
    error: providers.filter(p => state(p) === 'error').length,
    off: providers.filter(p => state(p) === 'off').length + presets.length,
  };
  const q = query.trim().toLowerCase();
  const match = (name: string, url: string) => !q || name.toLowerCase().includes(q) || url.toLowerCase().includes(q);
  const shownProviders = providers.filter(p => (filter === 'all' || state(p) === filter) && match(p.name, p.baseUrl));
  const shownPresets = filter === 'all' || filter === 'off' ? presets.filter(p => match(p.name, p.baseUrl)) : [];
  const connected = shownProviders.filter(p => p.connected);
  const others = shownProviders.filter(p => !p.connected);

  const current = selection.kind === 'provider' ? providers.find(p => p.id === selection.id) : undefined;
  const preset = selection.kind === 'preset' ? presets.find(p => p.id === selection.id) : undefined;

  return (
    <div className="flex h-full min-h-0">
      <aside className="flex w-[232px] shrink-0 flex-col gap-2 border-r border-line p-2.5 @5xl:w-[300px] @5xl:p-3">
        <div className="text-[13px] font-bold text-fg-2">Providers</div>
        <div className="grid grid-cols-4 gap-1 rounded-[8px] bg-sunken p-1 text-[12px]">
          <FilterTab active={filter === 'all'} onClick={() => setFilter('all')} title="Semua provider">
            <b>All</b> {counts.all}
          </FilterTab>
          <FilterTab active={filter === 'connected'} onClick={() => setFilter('connected')} title="Connected">
            <span className="size-2 rounded-full bg-good" /> {counts.connected}
          </FilterTab>
          <FilterTab active={filter === 'error'} onClick={() => setFilter('error')} title="Error">
            <span className="size-2 rounded-full bg-warn" /> {counts.error}
          </FilterTab>
          <FilterTab active={filter === 'off'} onClick={() => setFilter('off')} title="Not configured / disabled">
            <span className="size-2 rounded-full bg-idle" /> {counts.off}
          </FilterTab>
        </div>
        <div className="input-group">
          <Search size={14} className="ml-2 shrink-0 self-center text-fg-3" />
          <input className="input-bare" placeholder="Find a provider" value={query} onChange={event => setQuery(event.target.value)} />
        </div>
        <button type="button" className={`side-item ${selection.kind === 'custom' ? 'selected' : ''}`} onClick={() => setSelection({ kind: 'custom' })}>
          <Plus size={16} />
          <span className="font-semibold">Add custom provider</span>
        </button>
        <div className="min-h-0 flex-1 overflow-y-auto pr-1">
          {connected.length > 0 && <GroupTitle>Connected</GroupTitle>}
          {connected.map(p => (
            <ProviderRow key={p.id} name={p.name} dot={state(p)} selected={current?.id === p.id} onClick={() => setSelection({ kind: 'provider', id: p.id })} />
          ))}
          {others.length + shownPresets.length > 0 && <GroupTitle>Not configured</GroupTitle>}
          {others.map(p => (
            <ProviderRow key={p.id} name={p.name} dot={state(p)} selected={current?.id === p.id} onClick={() => setSelection({ kind: 'provider', id: p.id })} />
          ))}
          {shownPresets.map(p => (
            <ProviderRow key={p.id} name={p.name} dot="off" selected={preset?.id === p.id} onClick={() => setSelection({ kind: 'preset', id: p.id })} />
          ))}
        </div>
      </aside>
      <section className="min-w-0 flex-1 overflow-x-hidden overflow-y-auto p-4 @5xl:p-5">
        {current && <ProviderDetail key={current.id} provider={current} reload={load} onRemoved={() => setSelection({ kind: 'provider', id: 'freellmapi' })} />}
        {preset && <ProviderForm key={preset.id} preset={preset} onSaved={id => setSelection({ kind: 'provider', id })} />}
        {selection.kind === 'custom' && <ProviderForm key="custom" onSaved={id => setSelection({ kind: 'provider', id })} />}
        {!current && !preset && selection.kind !== 'custom' && <div className="text-fg-3">Pilih provider di kiri.</div>}
      </section>
    </div>
  );
}

function FilterTab({ active, onClick, title, children }: { active: boolean; onClick(): void; title: string; children: ReactNode }) {
  return (
    <button type="button" title={title} onClick={onClick} className={`flex h-7 items-center justify-center gap-1.5 rounded-[6px] ${active ? 'bg-surface text-fg' : 'text-fg-3 hover:text-fg'}`}>
      {children}
    </button>
  );
}

function GroupTitle({ children }: { children: ReactNode }) {
  return <div className="mt-2 mb-1 px-1 text-[12px] font-bold text-fg-3">{children}</div>;
}

function Monogram({ name, large = false }: { name: string; large?: boolean }) {
  return (
    <span className={`grid shrink-0 place-items-center rounded-[6px] bg-[#d9733f] font-bold text-white ${large ? 'size-8 text-[15px]' : 'size-6 text-[12px]'}`}>
      {name.replace(/[^A-Za-z0-9]/g, '').charAt(0).toUpperCase() || '?'}
    </span>
  );
}

function ProviderRow({ name, dot, selected, onClick }: { name: string; dot: Filter; selected: boolean; onClick(): void }) {
  const color = { connected: 'bg-good', error: 'bg-warn', off: 'bg-idle', all: 'bg-idle' }[dot];
  return (
    <button type="button" className={`side-item ${selected ? 'selected' : ''}`} onClick={onClick}>
      <Monogram name={name} />
      <span className="min-w-0 flex-1 truncate text-[13.5px] font-semibold">{name}</span>
      <span className={`size-2 shrink-0 rounded-full ${color}`} />
    </button>
  );
}

function useAction() {
  const [busy, setBusy] = useState<string | null>(null);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const run = async (name: string, work: () => Promise<{ ok: boolean; error: string | null; message: string | null } | void>) => {
    setBusy(name);
    setMessage(null);
    try {
      const result = await work();
      if (result && !result.ok) setMessage({ ok: false, text: result.error ?? 'Gagal.' });
      else if (result?.error) setMessage({ ok: false, text: result.error });
      else if (result?.message && name !== 'save') setMessage({ ok: true, text: result.message });
    } catch (error) {
      setMessage({ ok: false, text: (error as Error).message });
    } finally {
      setBusy(null);
    }
  };
  return { busy, message, run, setMessage };
}

function CopyButton({ text, label }: { text: string; label: string }) {
  const [copied, setCopied] = useState(false);
  return (
    <button
      type="button"
      className="log-action log-action-close"
      title={`Copy ${label}`}
      onClick={async () => {
        await navigator.clipboard.writeText(text);
        setCopied(true);
        setTimeout(() => setCopied(false), 1200);
      }}
    >
      {copied ? <Check size={15} className="text-good" /> : <Copy size={15} />}
    </button>
  );
}

function ProviderDetail({ provider, reload, onRemoved }: { provider: Provider; reload(): Promise<void>; onRemoved(): void }) {
  const [editing, setEditing] = useState(false);
  const [confirmRemove, setConfirmRemove] = useState(false);
  const { busy, message, run } = useAction();
  const status = useCode(s => s.status);

  const save = (body: Record<string, unknown>) => run('save', () => code.post('/providers', { id: provider.id, ...body }));
  const noKey = provider.needsKey && !provider.hasKey;
  const statusLabel = !provider.enabled ? 'Disabled' : provider.fetching ? 'Fetching…' : provider.connected ? 'Connected' : noKey ? 'No key' : provider.error ? 'Error' : 'Not connected';
  const statusClass = provider.connected ? 'bg-[#235c36] text-[#d7f5da]' : provider.error && provider.enabled ? 'bg-[#6b4a12] text-[#ffe2a8]' : 'bg-[#2a303c] text-fg-2';

  return (
    <div className="flex max-w-[920px] flex-col gap-4">
      <div className="flex items-center gap-3">
        <Monogram name={provider.name} large />
        <h3 className="min-w-0 flex-1 truncate text-[19px] font-bold">{provider.name}</h3>
        <Toggle on={provider.enabled} onChange={enabled => void save({ enabled })} title="Provider ini dipakai di Code (model-nya muncul di picker)." />
        <span className={`grid h-7 shrink-0 place-items-center rounded-full px-3 text-[12px] font-semibold ${statusClass}`} title={provider.error ?? (noKey ? 'Isi API key lewat Edit.' : undefined)}>
          {statusLabel}
        </span>
      </div>

      {editing ? (
        <ProviderForm provider={provider} onSaved={() => setEditing(false)} onCancel={() => setEditing(false)} />
      ) : (
        <>
          <div className="rounded-[8px] border border-line bg-sunken px-4 py-2">
            <div className="flex h-9 items-center gap-3">
              <span className="w-20 shrink-0 text-fg-3">Address</span>
              <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] font-bold select-text">{provider.baseUrl}</span>
              <CopyButton text={provider.baseUrl} label="address" />
            </div>
            <div className="flex h-9 items-center gap-3">
              <span className="w-20 shrink-0 text-fg-3">API key</span>
              <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] font-bold">
                {provider.kind === 'freellmapi' ? 'unified API key (otomatis)' : provider.hasKey ? provider.keyHint : provider.needsKey ? <span className="text-warn">belum di-set</span> : 'tanpa key (lokal)'}
              </span>
              {provider.hasKey && <span className="text-[11.5px] text-fg-3">tersimpan terenkripsi (DPAPI)</span>}
            </div>
          </div>
          {provider.note && <p className="text-[12.5px] leading-relaxed text-fg-2">{provider.note}</p>}
          {provider.keysUrl && (
            <p className="text-[12px] text-fg-3">
              Ambil key di <span className="font-mono text-accent-2 select-text">{provider.keysUrl}</span>
            </p>
          )}
          {provider.error && provider.enabled && <div className="rounded-[8px] border border-bad/50 bg-bad/10 px-3 py-2 text-[12.5px] text-[#ffb4ae]">{provider.error}</div>}
          {message && <div className={`rounded-[8px] border px-3 py-2 text-[12.5px] ${message.ok ? 'border-good/50 bg-good/10 text-[#b9efbe]' : 'border-bad/50 bg-bad/10 text-[#ffb4ae]'}`}>{message.text}</div>}
          <div className="flex flex-wrap items-center justify-end gap-2">
            {provider.kind === 'openrouter' && (
              <label className="mr-auto flex items-center gap-2 text-[12.5px] text-fg-2" title="Hanya model gratis yang ditawarkan, dan tiap request dikunci provider.max_price = 0.">
                Free only
                <Toggle on={provider.freeOnly} onChange={freeOnly => void save({ freeOnly })} />
              </label>
            )}
            <button type="button" className="btn btn-sm" disabled={!!busy} onClick={() => void run('test', () => code.post(`/providers/${provider.id}/test`))}>
              <Zap size={14} /> {busy === 'test' ? 'Testing…' : 'Test'}
            </button>
            {provider.kind !== 'freellmapi' && (
              <button type="button" className="btn btn-sm" onClick={() => setEditing(true)}>
                <Pencil size={14} /> Edit
              </button>
            )}
            {provider.removable &&
              (confirmRemove ? (
                <>
                  <span className="text-[12px] text-fg-2">Hapus {provider.name}?</span>
                  <button type="button" className="btn btn-sm btn-danger" onClick={() => void run('remove', async () => { const r = await code.del(`/providers/${provider.id}`); if (r.ok) onRemoved(); return r; })}>
                    Ya, hapus
                  </button>
                  <button type="button" className="btn btn-sm" onClick={() => setConfirmRemove(false)}>
                    Batal
                  </button>
                </>
              ) : (
                <button type="button" className="btn btn-sm btn-outline btn-stop" style={{ borderRadius: 6 }} onClick={() => setConfirmRemove(true)}>
                  <Trash2 size={14} /> Remove
                </button>
              ))}
          </div>
        </>
      )}

      <ModelsSection provider={provider} defaultModel={status?.defaultModel ?? ''} reload={reload} />
    </div>
  );
}

function ProviderForm({ provider, preset, onSaved, onCancel }: { provider?: Provider; preset?: Preset; onSaved(id: string): void; onCancel?(): void }) {
  const [name, setName] = useState(provider?.name ?? preset?.name ?? '');
  const [url, setUrl] = useState(provider?.baseUrl ?? preset?.baseUrl ?? 'http://127.0.0.1:8317/v1');
  const [key, setKey] = useState('');
  const [reveal, setReveal] = useState(false);
  const { busy, message, run } = useAction();
  const fixedUrl = provider?.kind === 'openrouter';
  const needsKey = provider ? provider.needsKey : preset ? preset.needsKey : !/^https?:\/\/(127\.0\.0\.1|localhost)/.test(url);

  const submit = () =>
    run('save', async () => {
      const result = await code.post('/providers', {
        id: provider?.id ?? null,
        presetId: preset?.id ?? null,
        name,
        baseUrl: fixedUrl ? null : url,
        key: key || null,
      });
      if (result.ok) onSaved(result.message ?? provider?.id ?? '');
      return result;
    });

  return (
    <div className="flex max-w-[720px] flex-col gap-3">
      {!provider && (
        <div className="flex items-center gap-3">
          <Monogram name={name || 'C'} large />
          <h3 className="text-[19px] font-bold">{preset ? preset.name : 'Add custom provider'}</h3>
        </div>
      )}
      {preset && <p className="text-[12.5px] text-fg-2">{preset.note}</p>}
      {!provider && !preset && <p className="text-[12.5px] text-fg-2">Endpoint OpenAI-compatible apa pun: router lokal (EasyProxy, 9Router, OmniRouter, LiteLLM), Ollama, atau API cloud.</p>}
      <label className="flex flex-col gap-1.5">
        <span className="text-[12.5px] text-fg-2">Nama</span>
        <input className="input" value={name} onChange={event => setName(event.target.value)} placeholder="EasyProxy" />
      </label>
      <label className="flex flex-col gap-1.5">
        <span className="text-[12.5px] text-fg-2">Address (base URL, biasanya diakhiri /v1)</span>
        <input className="input" value={url} disabled={fixedUrl} onChange={event => setUrl(event.target.value)} placeholder="http://127.0.0.1:8317/v1" />
      </label>
      <label className="flex flex-col gap-1.5">
        <span className="text-[12.5px] text-fg-2">API key {needsKey ? '' : '(opsional untuk endpoint lokal)'}</span>
        <div className="input-group">
          <input
            className="input-bare"
            type={reveal ? 'text' : 'password'}
            value={key}
            autoComplete="off"
            onChange={event => setKey(event.target.value)}
            placeholder={provider?.hasKey ? `${provider.keyHint} (tersimpan; kosongkan untuk tetap memakainya)` : 'sk-…'}
          />
          <button type="button" className="input-addon" onClick={() => setReveal(r => !r)} title={reveal ? 'Sembunyikan' : 'Tampilkan'}>
            {reveal ? <EyeOff size={15} /> : <Eye size={15} />}
          </button>
        </div>
      </label>
      {preset?.keysUrl && (
        <p className="text-[12px] text-fg-3">
          Ambil key di <span className="font-mono text-accent-2 select-text">{preset.keysUrl}</span>
        </p>
      )}
      {message && <div className={`rounded-[8px] border px-3 py-2 text-[12.5px] ${message.ok ? 'border-good/50 bg-good/10 text-[#b9efbe]' : 'border-bad/50 bg-bad/10 text-[#ffb4ae]'}`}>{message.text}</div>}
      <div className="flex justify-end gap-2">
        {provider?.hasKey && (
          <button type="button" className="btn btn-sm mr-auto" disabled={!!busy} onClick={() => void run('clear', () => code.post('/providers', { id: provider.id, clearKey: true }))}>
            Hapus key
          </button>
        )}
        {onCancel && (
          <button type="button" className="btn btn-sm" onClick={onCancel}>
            Batal
          </button>
        )}
        <button type="button" className="btn btn-sm btn-primary" disabled={!!busy || !name.trim() || !url.trim()} onClick={() => void submit()}>
          {busy ? 'Menyimpan & fetch…' : provider ? 'Simpan' : 'Add & fetch models'}
        </button>
      </div>
    </div>
  );
}

type ModelFilter = 'all' | 'on' | 'off';

function ModelsSection({ provider, defaultModel, reload }: { provider: Provider; defaultModel: string; reload(): Promise<void> }) {
  const [view, setView] = useState<ModelFilter>('all');
  const [query, setQuery] = useState('');
  const { busy, message, run } = useAction();
  const prefix = `lt-${provider.id}/`;

  const shown = useMemo(() => {
    const q = query.trim().toLowerCase();
    return provider.models.filter(m => (view === 'all' || (view === 'on') === m.on) && (!q || m.id.toLowerCase().includes(q) || m.name.toLowerCase().includes(q)));
  }, [provider.models, view, query]);
  const scope = query.trim() || view !== 'all' ? shown.map(m => m.id) : undefined;

  const toggle = (body: Record<string, unknown>) => run('toggle', async () => {
    const result = await code.put(`/providers/${provider.id}/models`, body);
    await reload();
    return result;
  });

  const off = provider.models.length - provider.onCount;
  return (
    <div className="flex flex-col gap-3">
      <div className="text-[14px] text-fg-2">
        Models · {provider.models.length} · {off} off
        {provider.fetchedAt && <span className="ml-2 text-[11.5px] text-fg-3">fetched {new Date(provider.fetchedAt).toLocaleString()}</span>}
      </div>
      <div className="flex flex-wrap items-center gap-2">
        <button type="button" className="btn" disabled={!!busy || provider.fetching} onClick={() => void run('fetch', () => code.post(`/providers/${provider.id}/fetch`))}>
          <RefreshCw size={15} className={provider.fetching || busy === 'fetch' ? 'animate-spin' : ''} /> Fetch models
        </button>
        <button type="button" className="btn" disabled={!!busy} onClick={() => void toggle({ all: 'on', ids: scope })} title={scope ? 'Nyalakan yang tampil' : 'Nyalakan semua'}>
          <Eye size={15} /> All on
        </button>
        <button type="button" className="btn" disabled={!!busy} onClick={() => void toggle({ all: 'off', ids: scope })} title={scope ? 'Matikan yang tampil' : 'Matikan semua'}>
          <EyeOff size={15} /> All off
        </button>
        <button type="button" className="btn" disabled={!!busy} onClick={() => void toggle({ all: 'invert', ids: scope })}>
          <FlipHorizontal2 size={15} /> Invert
        </button>
        <Combo
          className="w-[104px]"
          value={view}
          onChange={value => setView(value as ModelFilter)}
          items={[
            { value: 'all', label: 'All', hint: String(provider.models.length) },
            { value: 'on', label: 'On', hint: String(provider.onCount) },
            { value: 'off', label: 'Off', hint: String(off) },
          ]}
          renderValue={item => (
            <span className="flex gap-2">
              {item?.label} <span className="text-fg-3">{item?.hint}</span>
            </span>
          )}
        />
        <div className="input-group min-w-[140px] flex-1 basis-[160px]">
          <Search size={14} className="ml-2 shrink-0 self-center text-fg-3" />
          <input className="input-bare" placeholder="Filter" value={query} onChange={event => setQuery(event.target.value)} />
        </div>
      </div>
      {message && !message.ok && <div className="rounded-[8px] border border-bad/50 bg-bad/10 px-3 py-2 text-[12.5px] text-[#ffb4ae]">{message.text}</div>}
      <div className="overflow-hidden rounded-[8px] border border-line">
        {shown.length === 0 && (
          <div className="px-4 py-6 text-center text-fg-3">{provider.models.length > 0 ? 'Tidak ada yang cocok.' : provider.needsKey && !provider.hasKey ? 'Isi API key dulu (Edit), lalu Fetch models.' : 'Belum ada model. Klik Fetch models.'}</div>
        )}
        {shown.map((model, i) => (
          <ModelRow
            key={model.id}
            model={model}
            odd={i % 2 === 1}
            isDefault={defaultModel === prefix + model.id}
            onToggle={on => void toggle(on ? { on: [model.id] } : { off: [model.id] })}
            onDefault={() =>
              void run('default', async () => {
                if (!model.on) await code.put(`/providers/${provider.id}/models`, { on: [model.id] });
                return code.put('/settings', { defaultModel: prefix + model.id });
              })
            }
          />
        ))}
      </div>
    </div>
  );
}

function ModelRow({ model, odd, isDefault, onToggle, onDefault }: { model: ProviderModel; odd: boolean; isDefault: boolean; onToggle(on: boolean): void; onDefault(): void }) {
  return (
    <div className={`flex items-center gap-3 border-b border-line px-4 py-2.5 last:border-b-0 ${odd ? 'bg-white/[0.025]' : ''}`}>
      <div className="min-w-0 flex-1">
        <div className="flex items-center gap-2">
          {model.health !== 'unknown' && <HealthDot health={model.health} uptime={model.uptime} />}
          <span className="truncate font-mono text-[13.5px] font-bold">{model.name}</span>
        </div>
        <div className="mt-1 flex flex-wrap items-center gap-1.5">
          <span className="mr-1 truncate font-mono text-[11.5px] text-fg-3 select-text">{model.id}</span>
          {model.context ? <Badge tone="mono">{tokens(model.context)}</Badge> : null}
          {model.free && <Badge tone="good">Free</Badge>}
          {model.vision && <Badge>Vision</Badge>}
          {model.router && <Badge tone="accent">Router</Badge>}
          {model.score != null && <Badge title="Artificial Analysis intelligence index">IQ {Math.round(model.score)}</Badge>}
        </div>
      </div>
      {isDefault ? (
        <span className="flex h-7 items-center gap-1 px-2 text-[12px] font-semibold text-warn">
          <Star size={13} fill="currentColor" /> Default
        </span>
      ) : (
        <button type="button" className="btn btn-sm" onClick={onDefault} title="Model awal untuk session baru">
          Make default
        </button>
      )}
      <Toggle on={model.on} onChange={onToggle} />
    </div>
  );
}

// ───────────── General ─────────────

function GeneralPage() {
  const status = useCode(s => s.status);
  const [path, setPath] = useState(status?.opencodePath ?? '');
  const [models, setModels] = useState<{ key: string; id: string; providerId: string; name: string }[]>([]);
  const { busy, message, run } = useAction();
  const fallbacks = status?.fallbackModels ?? [];

  useEffect(() => {
    void code.get<{ key: string; id: string; providerId: string; name: string }[]>('/models').then(setModels);
  }, [status?.revision]);
  const openRouter = models.filter(m => m.providerId === 'openrouter' && m.id !== 'openrouter/free');

  return (
    <div className="flex h-full max-w-[760px] flex-col gap-5 overflow-x-hidden overflow-y-auto p-5">
      <section className="flex flex-col gap-2">
        <h3 className="text-[15px] font-bold">OpenCode</h3>
        <div className="text-[12.5px] text-fg-2">
          Status: <b>{status?.agent}</b>
          {status?.agentVersion && <> · v{status.agentVersion}</>}
          {status?.agentExe && <span className="ml-1 font-mono text-[11.5px] break-all text-fg-3 select-text">({status.agentExe})</span>}
        </div>
        {status?.agentError && <div className="text-[12.5px] text-[#ffb4ae]">{status.agentError}</div>}
        <label className="flex flex-col gap-1.5">
          <span className="text-[12.5px] text-fg-2">Path opencode.exe (kosong = cari otomatis: Bun global, lalu PATH)</span>
          <input className="input" value={path} onChange={event => setPath(event.target.value)} placeholder="C:\Users\…\opencode.exe" />
        </label>
        <div className="flex gap-2">
          <button type="button" className="btn btn-sm btn-primary" disabled={!!busy} onClick={() => void run('path', () => code.put('/settings', { opencodePath: path }))}>
            Simpan path
          </button>
          <button type="button" className="btn btn-sm" disabled={!!busy} onClick={() => void run('restart', () => code.post('/agent/restart'))}>
            <RefreshCw size={14} /> Restart OpenCode
          </button>
        </div>
      </section>

      <section className="flex flex-col gap-2">
        <h3 className="text-[15px] font-bold">Fallback OpenRouter</h3>
        <p className="text-[12.5px] leading-relaxed text-fg-2">
          Model OpenRouter yang dicoba otomatis bila model pilihan sedang down atau kena rate limit (maks. 2 dipakai per request, hanya yang gratis bila model pilihan gratis).
        </p>
        <div className="flex flex-wrap gap-2">
          {fallbacks.length === 0 && <span className="text-[12.5px] text-fg-3">Belum ada.</span>}
          {fallbacks.map(id => (
            <span key={id} className="flex h-7 items-center gap-1.5 rounded-[6px] border border-edge bg-sunken pr-1 pl-2.5 font-mono text-[11.5px]">
              {id}
              <button type="button" className="grid size-5 place-items-center rounded text-fg-3 hover:text-fg" title="Hapus" onClick={() => void run('fb', () => code.put('/settings', { fallbackModels: fallbacks.filter(f => f !== id) }))}>
                <X size={12} />
              </button>
            </span>
          ))}
        </div>
        <Combo
          className="w-[420px]"
          value={null}
          placeholder="Tambah fallback…"
          items={openRouter.filter(m => !fallbacks.includes(m.id)).map(m => ({ value: m.id, label: m.name, hint: m.id }))}
          onChange={id => void run('fb', () => code.put('/settings', { fallbackModels: [...fallbacks, id] }))}
        />
      </section>

      <section className="flex flex-col gap-2">
        <h3 className="text-[15px] font-bold">Gateway lokal</h3>
        <p className="text-[12.5px] leading-relaxed text-fg-2">
          Semua provider lewat gateway di <span className="font-mono">http://127.0.0.1:{status?.gatewayPort}/p/&lt;provider&gt;/v1</span>, jadi key tidak pernah masuk ke config OpenCode.
          {status?.gatewayError && <span className="text-[#ffb4ae]"> {status.gatewayError}</span>}
        </p>
      </section>
      {message && <div className={`rounded-[8px] border px-3 py-2 text-[12.5px] ${message.ok ? 'border-good/50 bg-good/10 text-[#b9efbe]' : 'border-bad/50 bg-bad/10 text-[#ffb4ae]'}`}>{message.text}</div>}
    </div>
  );
}
