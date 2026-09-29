import { useCallback, useEffect, useState, type ReactNode } from 'react';
import { Download, ExternalLink, FileCog, FolderOpen, Hammer, LayoutDashboard, MoreHorizontal, Play, Power, RefreshCw, RotateCw, ScrollText, Server, Settings2, Square, Wrench } from 'lucide-react';
import { post, useLauncher, type OpResult, type UpdateCheck } from './api';
import { ConnectionSections } from './Connection';
import { SettingsDialog } from './SettingsDialog';
import { AccordionScope, Button, Dot, Modal, Section, type Tone } from './ui';

type Dialog =
  | { kind: 'message'; tone: Tone; title: string; text: string }
  | { kind: 'confirm'; tone?: Tone; title: string; text: ReactNode; confirm: string; danger?: boolean; onConfirm(): void }
  | { kind: 'settings' };

// The right-hand panel: server control, what to paste into apps, dashboard, maintenance and the rest.
// Every action goes through WebHost.cs; the server's state arrives over /api/events.
export function Controls() {
  const state = useLauncher(store => store.state);
  const operation = useLauncher(store => store.operation);
  const [dialog, setDialog] = useState<Dialog | null>(null);
  const [pending, setPending] = useState<string | null>(null);

  const close = useCallback(() => setDialog(null), []);
  const fail = (text: string, title = 'Gagal') => setDialog({ kind: 'message', tone: 'error', title, text });

  // A long job (install & build, update) reports its end as an "operation" event.
  useEffect(() => {
    if (operation?.state === 'failed') setDialog({ kind: 'message', tone: 'error', title: `${operation.name} gagal`, text: operation.message ?? 'Lihat log untuk detailnya.' });
    if (operation?.state === 'succeeded' && operation.message) setDialog({ kind: 'message', tone: 'info', title: `${operation.name} selesai`, text: operation.message });
  }, [operation]);

  const run = async (key: string, call: () => Promise<OpResult>) => {
    setPending(key);
    try {
      const result = await call();
      if (result.needsBuild) {
        setDialog({
          kind: 'confirm',
          tone: 'question',
          title: 'Belum di-build',
          text: 'FreeLLMAPI belum di-install atau di-build.\n\nJalankan "npm ci" dan "npm run build" sekarang? Butuh beberapa menit dan koneksi internet.',
          confirm: 'Install & build',
          onConfirm: () => void run('build', () => post('/api/maintenance/install-build', { startAfter: true })),
        });
      } else if (!result.ok) {
        fail(result.error ?? 'Terjadi kesalahan.');
      } else if (result.message && key !== 'build' && key !== 'update') {
        setDialog({ kind: 'message', tone: 'info', title: 'Selesai', text: result.message });
      }
      return result;
    } catch (error) {
      fail((error as Error).message);
    } finally {
      setPending(null);
    }
  };

  const checkUpdate = async () => {
    setPending('check');
    try {
      const check = await post<UpdateCheck>('/api/update/check');
      if (!check.ok) return fail(check.error ?? 'Gagal mengecek update.');
      if (check.behind === 0) return setDialog({ kind: 'message', tone: 'info', title: 'Sudah terbaru', text: 'FreeLLMAPI sudah versi terbaru.' });
      const more = check.behind - check.commits.length;
      setDialog({
        kind: 'confirm',
        tone: 'question',
        title: `Ada ${check.behind} perubahan baru`,
        text: (
          <>
            <ul className="flex flex-col gap-1 font-mono text-[11.5px] text-fg">
              {check.commits.map(commit => (
                <li key={commit} className="truncate">
                  <span className="text-accent-2">{commit.slice(0, 7)}</span>
                  {commit.slice(7)}
                </li>
              ))}
              {more > 0 && <li className="text-fg-3">… dan {more} lainnya</li>}
            </ul>
            <p className="mt-3">Update sekarang? Server dihentikan sebentar lalu dijalankan lagi.</p>
          </>
        ),
        confirm: 'Update sekarang',
        onConfirm: () => void run('update', () => post('/api/update/apply')),
      });
    } catch (error) {
      fail((error as Error).message);
    } finally {
      setPending(null);
    }
  };

  const busy = pending !== null || state?.state === 'busy';
  const running = state?.running ?? false;

  return (
    <div className="relative flex h-full flex-col">
      <div className="flex min-h-0 flex-1 flex-col gap-2.5 overflow-y-auto px-3.5 pt-3 pb-3">
        <AccordionScope>
          <Section
            title="Server"
            icon={Server}
            pinned
            summary={
              <>
                <Dot state={state?.state} />
                {state?.title}
              </>
            }
          >
            <Button
              size="lg"
              variant={running ? 'stop' : 'start'}
              icon={running ? Square : Play}
              disabled={!state?.canToggle || busy}
              onClick={() => void run('toggle', () => post('/api/server/toggle'))}
            >
              {running ? 'Hentikan server' : 'Jalankan server'}
            </Button>
            <Button icon={RotateCw} disabled={!state?.canRestart || busy} onClick={() => void run('restart', () => post('/api/server/restart'))}>
              Restart
            </Button>
          </Section>

          <ConnectionSections />

          <Section title="Dashboard" icon={LayoutDashboard}>
            <div className="grid grid-cols-2 gap-2">
              <Button icon={RefreshCw} disabled={!state?.canReload} onClick={() => void run('reload', () => post('/api/dashboard/reload'))}>
                Muat ulang
              </Button>
              <Button icon={ExternalLink} onClick={() => void run('browser', () => post('/api/open/browser'))}>
                Browser
              </Button>
            </div>
          </Section>

          <Section title="Perawatan" icon={Wrench} summary={state?.busyTitle ?? undefined}>
            <div className="grid grid-cols-2 gap-2">
              <Button icon={Download} disabled={!state?.canMaintain || busy} onClick={() => void checkUpdate()}>
                {pending === 'check' ? 'Mengecek…' : 'Cek update'}
              </Button>
              <Button
                icon={Hammer}
                disabled={!state?.canMaintain || busy}
                onClick={() =>
                  setDialog({
                    kind: 'confirm',
                    tone: 'question',
                    title: 'Install & build',
                    text: 'Install ulang dependensi (npm ci) lalu build ulang (npm run build)?\n\nServer dihentikan selama proses ini, lalu dijalankan lagi.',
                    confirm: 'Mulai',
                    onConfirm: () => void run('build', () => post('/api/maintenance/install-build', { startAfter: false })),
                  })
                }
              >
                Build
              </Button>
            </div>
          </Section>

          <Section title="Lainnya" icon={MoreHorizontal}>
            <div className="grid grid-cols-2 gap-2">
              <Button icon={ScrollText} onClick={() => void run('log', () => post('/api/log/visible', { visible: !state?.logVisible }))}>
                {state?.logVisible ? 'Tutup log' : 'Log'}
              </Button>
              <Button icon={Settings2} onClick={() => setDialog({ kind: 'settings' })}>
                Pengaturan
              </Button>
              <Button icon={FolderOpen} onClick={() => void run('folder', () => post('/api/open/folder'))}>
                Folder
              </Button>
              <Button icon={FileCog} onClick={() => void run('env', () => post('/api/open/env'))}>
                Edit .env
              </Button>
            </div>
          </Section>
        </AccordionScope>
      </div>

      {/* Exiting lives in the tray menu; the window's X only hides it there. */}
      <div className="flex items-center justify-center gap-1.5 border-t border-line py-2 font-mono text-[10px] text-fg-3">
        <Power size={11} /> Launcher {state?.version ?? ''} · keluar lewat menu tray
      </div>

      {dialog?.kind === 'message' && (
        <Modal title={dialog.title} tone={dialog.tone} onCancel={close} actions={<Button onClick={close}>OK</Button>}>
          {dialog.text}
        </Modal>
      )}
      {dialog?.kind === 'confirm' && (
        <Modal
          title={dialog.title}
          tone={dialog.tone}
          onCancel={close}
          actions={
            <>
              <Button
                variant={dialog.danger ? 'danger' : 'primary'}
                onClick={() => {
                  close();
                  dialog.onConfirm();
                }}
              >
                {dialog.confirm}
              </Button>
              <Button onClick={close}>Batal</Button>
            </>
          }
        >
          {dialog.text}
        </Modal>
      )}
      {dialog?.kind === 'settings' && (
        <SettingsDialog
          onClose={close}
          onRestart={() => {
            close();
            void run('restart', () => post('/api/server/restart'));
          }}
          onMessage={(tone, title, text) => setDialog({ kind: 'message', tone, title, text })}
        />
      )}
    </div>
  );
}
