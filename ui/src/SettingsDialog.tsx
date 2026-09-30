import { useEffect, useState } from 'react';
import { FolderSearch, Link } from 'lucide-react';
import { get, post, put, useLauncher, type NodeInfo, type PathResult, type Settings } from './api';
import { Button, Check, Field, Modal, type Tone } from './ui';

// Settings, over the control panel. Folder and file pickers are the native Windows dialogs
// (WebHost /api/pick/*); saving goes through PUT /api/settings, which validates.
export function SettingsDialog({
  onClose,
  onRestart,
  onApplyService,
  onMessage,
}: {
  onClose(): void;
  onRestart(): void;
  onApplyService(): void;
  onMessage(tone: Tone, title: string, text: string): void;
}) {
  const service = useLauncher(store => store.state?.serviceInstalled ?? false);
  const [form, setForm] = useState<Settings | null>(null);
  const [node, setNode] = useState<NodeInfo | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [ask, setAsk] = useState<'restart' | 'service' | null>(null);

  const checkNode = (path: string) => void get<NodeInfo>(`/api/settings/node-info?path=${encodeURIComponent(path)}`).then(setNode, () => setNode(null));

  useEffect(() => {
    get<Settings>('/api/settings').then(
      settings => {
        setForm(settings);
        checkNode(settings.nodePath);
      },
      (e: Error) => setError(e.message),
    );
  }, []);

  const set = (patch: Partial<Settings>) => setForm(current => current && { ...current, ...patch });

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

  const save = async () => {
    if (!form) return;
    setSaving(true);
    setError(null);
    try {
      const result = await put('/api/settings', form);
      if (!result.ok) return setError(result.error);
      if (result.serviceApply) setAsk('service');
      else if (result.restartSuggested) setAsk('restart');
      else onClose();
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setSaving(false);
    }
  };

  // The service runs what it was installed with; changing that takes the elevated setup again.
  if (ask === 'service')
    return (
      <Modal
        title="Settings saved"
        tone="question"
        onCancel={onClose}
        actions={
          <>
            <Button variant="primary" onClick={onApplyService}>
              Apply now
            </Button>
            <Button onClick={onClose}>Later</Button>
          </>
        }
      >
        Apply ke Windows service sekarang? Butuh admin rights (UAC), dan server di-restart.
      </Modal>
    );

  if (ask === 'restart')
    return (
      <Modal
        title="Settings saved"
        tone="question"
        onCancel={onClose}
        actions={
          <>
            <Button variant="primary" onClick={onRestart}>
              Restart now
            </Button>
            <Button onClick={onClose}>Later</Button>
          </>
        }
      >
        Restart server sekarang untuk apply settings baru?
      </Modal>
    );

  const nodeHint = !node
    ? 'Checking…'
    : !node.found
      ? <span className="text-bad">Node.js not found.</span>
      : <span className={node.supported ? '' : 'text-bad'}>
          v{node.version} — {node.path}
          {node.supported ? '' : ' (not supported: butuh >=20.18 dan <25)'}
        </span>;

  return (
    <Modal
      title="Settings"
      onCancel={onClose}
      actions={
        <>
          <Button icon={Link} className="mr-auto w-9 px-0!" aria-label="Create desktop shortcut" title="Create desktop shortcut" onClick={() => void shortcut()} />
          <Button variant="primary" disabled={!form || saving} onClick={() => void save()}>
            Save
          </Button>
          <Button onClick={onClose}>Cancel</Button>
        </>
      }
    >
      {!form ? (
        <p>{error ?? 'Memuat…'}</p>
      ) : (
        <div className="flex flex-col gap-3.5 whitespace-normal">
          <Field label="Folder FreeLLMAPI">
            {id => (
              <div className="flex gap-2">
                <input id={id} className="input" data-autofocus value={form.repoPath} onChange={e => set({ repoPath: e.target.value })} />
                <Button icon={FolderSearch} className="shrink-0" aria-label="Browse folder" onClick={() => void pickFolder()} />
              </div>
            )}
          </Field>
          <Field label="Node.js (node.exe)" hint={nodeHint}>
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
                <Button icon={FolderSearch} className="shrink-0" aria-label="Browse node.exe" onClick={() => void pickNode()} />
              </div>
            )}
          </Field>
          <Field label="Port">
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
            label="Allow LAN access (dari perangkat lain di jaringan)"
            hint="Hanya di jaringan tepercaya. Perangkat lain butuh setup code dari log saat membuat account pertama."
            checked={form.allowLan}
            onChange={e => set({ allowLan: e.target.checked })}
          />
          <Check
            label="Auto-start server saat launcher dibuka"
            hint={service ? 'Tidak dipakai selama service ter-install: service auto-start saat Windows boot.' : undefined}
            checked={form.autoStartServer}
            onChange={e => set({ autoStartServer: e.target.checked })}
          />
          <Check label="Run launcher (di tray) saat Windows login" checked={form.runAtLogin} onChange={e => set({ runAtLogin: e.target.checked })} />
          {error && <p className="rounded-[8px] border-2 border-bad/60 bg-bad/10 px-3 py-2 text-[12px] text-fg">{error}</p>}
        </div>
      )}
    </Modal>
  );
}
