import { useEffect, useState } from 'react';
import { FolderSearch, Link, RotateCcw, Save, Settings2 } from 'lucide-react';
import { get, post, put, useLauncher, type NodeInfo, type PathResult, type Settings } from './api';
import { Button, Check, Field, Modal, Section, type Tone } from './ui';

// The launcher's settings, inline in the Launcher tab. Folder and file pickers are the native
// Windows dialogs (WebHost /api/pick/*); Save goes through PUT /api/settings, which validates.
// Every explanation is a tooltip on its label; only a problem (Node.js) stays in the layout.
export function SettingsSection({
  onRestart,
  onApplyService,
  onMessage,
}: {
  onRestart(): void;
  onApplyService(): void;
  onMessage(tone: Tone, title: string, text: string): void;
}) {
  const service = useLauncher(store => store.state?.serviceInstalled ?? false);
  const [saved, setSaved] = useState<Settings | null>(null);
  const [form, setForm] = useState<Settings | null>(null);
  const [node, setNode] = useState<NodeInfo | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [ask, setAsk] = useState<'restart' | 'service' | null>(null);

  const checkNode = (path: string) => void get<NodeInfo>(`/api/settings/node-info?path=${encodeURIComponent(path)}`).then(setNode, () => setNode(null));

  useEffect(() => {
    get<Settings>('/api/settings').then(
      settings => {
        setSaved(settings);
        setForm(settings);
        checkNode(settings.nodePath);
      },
      (e: Error) => setError(e.message),
    );
  }, []);

  const set = (patch: Partial<Settings>) => setForm(current => current && { ...current, ...patch });
  const dirty = form != null && saved != null && JSON.stringify(form) !== JSON.stringify(saved);

  const pickFolder = async () => {
    const result = await post<PathResult>('/api/pick/folder', { initial: form?.repoPath ?? null });
    if (result.path) set({ repoPath: result.path });
  };
  const pickNode = async () => {
    const result = await post<PathResult>('/api/pick/node');
    if (result.path) {
      set({ nodePath: result.path });
      checkNode(result.path);
    }
  };
  const shortcut = async () => {
    const result = await post('/api/shortcut');
    onMessage(result.ok ? 'info' : 'error', 'Shortcut', (result.ok ? result.message : result.error) ?? '');
  };
  const revert = () => {
    if (!saved) return;
    setForm(saved);
    setError(null);
    checkNode(saved.nodePath);
  };

  const save = async () => {
    if (!form) return;
    setSaving(true);
    setError(null);
    try {
      const result = await put('/api/settings', form);
      if (!result.ok) return setError(result.error);
      setSaved(form);
      if (result.serviceApply) setAsk('service');
      else if (result.restartSuggested) setAsk('restart');
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setSaving(false);
    }
  };

  // Which node.exe runs the server goes in the label's tooltip.
  const nodeTip = !node
    ? 'Checking node.exe…'
    : node.found
      ? `v${node.version} — ${node.path}\n\nKosongkan untuk memakai node.exe dari PATH.`
      : 'Kosongkan untuk memakai node.exe dari PATH.';
  const nodeProblem = !node
    ? undefined
    : !node.found
      ? <span className="text-bad">Node.js not found.</span>
      : !node.supported
        ? <span className="text-bad">v{node.version} not supported: butuh &gt;=20.18 dan &lt;25.</span>
        : undefined;

  const summary = saved && (
    <span className="font-mono">
      :{saved.port}
      {saved.allowLan ? ' · LAN' : ''}
      {dirty ? <span className="text-warn"> · unsaved</span> : null}
    </span>
  );

  return (
    <>
      <Section title="Settings" icon={Settings2} summary={summary}>
        {!form ? (
          <p className="text-[12px] text-fg-3">{error ?? 'Memuat…'}</p>
        ) : (
          <>
            <Field label="Folder FreeLLMAPI" tip="Folder hasil git clone FreeLLMAPI (yang berisi package.json dan server/).">
              {id => (
                <div className="flex gap-2">
                  <input id={id} className="input" value={form.repoPath} onChange={e => set({ repoPath: e.target.value })} />
                  <Button icon={FolderSearch} className="shrink-0" aria-label="Browse folder" title="Pilih folder" onClick={() => void pickFolder()} />
                </div>
              )}
            </Field>
            <Field label="Node.js (node.exe)" tip={nodeTip} hint={nodeProblem}>
              {id => (
                <div className="flex gap-2">
                  <input
                    id={id}
                    className="input"
                    placeholder="Auto (dari PATH)"
                    value={form.nodePath}
                    onChange={e => set({ nodePath: e.target.value })}
                    onBlur={e => checkNode(e.target.value)}
                  />
                  <Button icon={FolderSearch} className="shrink-0" aria-label="Browse node.exe" title="Pilih node.exe" onClick={() => void pickNode()} />
                </div>
              )}
            </Field>
            <Field label="Port" tip="Port tempat server FreeLLMAPI listen. Default 3001.">
              {id => (
                <input
                  id={id}
                  className="input w-28!"
                  type="number"
                  min={1}
                  max={65535}
                  value={form.port}
                  onChange={e => set({ port: Number(e.target.value) })}
                />
              )}
            </Field>
            <Check
              label="Allow LAN access"
              tip="Server juga bisa diakses dari perangkat lain di jaringan. Hanya di jaringan tepercaya; perangkat lain butuh setup code dari log saat membuat account pertama."
              checked={form.allowLan}
              onChange={e => set({ allowLan: e.target.checked })}
            />
            <Check
              label="Auto-start server saat launcher dibuka"
              tip={
                service
                  ? 'Tidak dipakai selama service ter-install: service auto-start saat Windows boot.'
                  : 'Launcher langsung start server FreeLLMAPI setiap kali dibuka.'
              }
              checked={form.autoStartServer}
              onChange={e => set({ autoStartServer: e.target.checked })}
            />
            <Check
              label="Run launcher saat Windows login"
              tip="Launcher dibuka di tray (tanpa window) setiap kali Anda login ke Windows."
              checked={form.runAtLogin}
              onChange={e => set({ runAtLogin: e.target.checked })}
            />
            {error && <p className="rounded-[8px] border-2 border-bad/60 bg-bad/10 px-3 py-2 text-[12px] text-fg">{error}</p>}
            <div className="mt-1 flex flex-col gap-2">
              <Button icon={Save} variant="primary" disabled={!dirty || saving} onClick={() => void save()}>
                {saving ? 'Saving…' : 'Save'}
              </Button>
              <Button icon={RotateCcw} disabled={!dirty || saving} title="Kembalikan ke settings yang tersimpan." onClick={revert}>
                Revert
              </Button>
              <Button icon={Link} title="Buat shortcut launcher di Desktop." onClick={() => void shortcut()}>
                Desktop shortcut
              </Button>
            </div>
          </>
        )}
      </Section>

      {/* The service runs what it was installed with; changing that takes the elevated setup again. */}
      {ask === 'service' && (
        <Modal
          title="Settings saved"
          tone="question"
          onCancel={() => setAsk(null)}
          actions={
            <>
              <Button
                variant="primary"
                onClick={() => {
                  setAsk(null);
                  onApplyService();
                }}
              >
                Apply now
              </Button>
              <Button onClick={() => setAsk(null)}>Later</Button>
            </>
          }
        >
          Apply ke Windows service sekarang? Butuh admin rights (UAC), dan server di-restart.
        </Modal>
      )}
      {ask === 'restart' && (
        <Modal
          title="Settings saved"
          tone="question"
          onCancel={() => setAsk(null)}
          actions={
            <>
              <Button
                variant="primary"
                onClick={() => {
                  setAsk(null);
                  onRestart();
                }}
              >
                Restart now
              </Button>
              <Button onClick={() => setAsk(null)}>Later</Button>
            </>
          }
        >
          Restart server sekarang untuk apply settings baru?
        </Modal>
      )}
    </>
  );
}
