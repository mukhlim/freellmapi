import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import {
  Download,
  ExternalLink,
  FileCog,
  FolderOpen,
  Hammer,
  LayoutDashboard,
  Play,
  RefreshCw,
  RotateCw,
  ServerCog,
  ShieldCheck,
  Square,
  TriangleAlert,
  Unplug,
  Wrench,
} from 'lucide-react';
import { post, useLauncher, type OpResult, type ServerState, type UpdateCheck } from './api';

// The server toggle's resting caption: what the server is doing now.
const STATE_CAPTION: Record<ServerState, string> = {
  stopped: 'Stopped',
  starting: 'Starting…',
  running: 'Running',
  external: 'External',
  crashed: 'Crashed',
  busy: 'Busy…',
};
import { ConnectionSections } from './Connection';
import { Hud } from './Hud';
import { SettingsSection } from './SettingsSection';
import { AccordionScope, Button, Dot, Modal, Section, type Tone } from './ui';

type Dialog =
  | { kind: 'message'; tone: Tone; title: string; text: string }
  | { kind: 'confirm'; tone?: Tone; title: string; text: ReactNode; confirm: string; danger?: boolean; onConfirm(): void };

export type ControlsTab = 'server' | 'freellmapi' | 'launcher';

// Each native tab is its own WebView2. Live state is shared through /api/live.
export function Controls({ tab }: { tab: ControlsTab }) {
  const state = useLauncher(store => store.state);
  const operation = useLauncher(store => store.operation);
  const [dialog, setDialog] = useState<Dialog | null>(null);
  const [pending, setPending] = useState<string | null>(null);
  const [serviceResult, setServiceResult] = useState<{ ok: boolean; message: string } | null>(null);
  const upstream = state?.upstreamVersion ?? null;
  const behind = state?.updateBehind ?? 0;
  const latest = state?.latestVersion ?? (behind > 0 ? `+${behind} commit` : null);
  const updateAvailable = behind > 0;
  const checkedAt = state?.updateCheckedAt
    ? new Date(state.updateCheckedAt).toLocaleTimeString('id-ID', { hour: '2-digit', minute: '2-digit' })
    : null;

  const close = useCallback(() => setDialog(null), []);
  const fail = (text: string, title = 'Failed') => setDialog({ kind: 'message', tone: 'error', title, text });

  // Every tab hears completion events; only the tab that started a job shows its result.
  const startedHere = useRef(false);
  useEffect(() => {
    if (!startedHere.current || !operation || operation.state === 'started') return;
    const ok = operation.state === 'succeeded';
    const isService = operation.name.toLowerCase().includes('service');
    const message = operation.message ?? (ok ? 'Pekerjaan selesai.' : 'Cek tab Process untuk detail.');
    if (isService) setServiceResult({ ok, message });
    if (!ok || operation.message || isService) {
      setDialog({ kind: 'message', tone: ok ? 'info' : 'error', title: `${operation.name} ${ok ? 'selesai' : 'failed'}`, text: message });
    }
    startedHere.current = false;
  }, [operation]);

  const run = async (key: string, call: () => Promise<OpResult>) => {
    const longJob = key === 'build' || key === 'update' || key === 'service';
    if (longJob) startedHere.current = true;
    if (key === 'service') setServiceResult(null);
    setPending(key);
    try {
      const result = await call();
      if (longJob && !result.ok) startedHere.current = false;
      if (key === 'service' && !result.ok) setServiceResult({ ok: false, message: result.error ?? 'Perubahan service gagal.' });
      if (result.needsBuild) {
        setDialog({
          kind: 'confirm',
          tone: 'question',
          title: 'Belum di-build',
          text: 'FreeLLMAPI belum di-install atau di-build.\n\nInstall dependencies lalu build sekarang? Butuh internet.',
          confirm: 'Install & build',
          onConfirm: () => void run('build', () => post('/api/maintenance/install-build', { startAfter: true })),
        });
      } else if (!result.ok) {
        fail(result.error ?? 'Terjadi error.');
      } else if (result.message && key !== 'build' && key !== 'update') {
        setDialog({ kind: 'message', tone: 'info', title: 'Selesai', text: result.message });
      }
      return result;
    } catch (error) {
      if (longJob) startedHere.current = false;
      if (key === 'service') setServiceResult({ ok: false, message: (error as Error).message });
      fail((error as Error).message);
    } finally {
      setPending(null);
    }
  };

  const checkUpdate = async () => {
    setPending('check');
    try {
      const check = await post<UpdateCheck>('/api/update/check');
      if (!check.ok) return fail(check.error ?? 'Check update failed.');
      if (check.behind === 0)
        return setDialog({
          kind: 'message',
          tone: 'info',
          title: 'Up to date',
          text: `FreeLLMAPI sudah up to date${check.current ? ` (${check.current})` : ''}.`,
        });
      const more = check.behind - check.commits.length;
      setDialog({
        kind: 'confirm',
        tone: 'question',
        title: `Ada ${check.behind} commit baru`,
        text: (
          <>
            {(check.current || check.latest) && (
              <p className="mb-2 font-mono text-[12px]">
                <span className="text-fg-3">{check.current ?? '?'}</span>
                {' → '}
                <span className="font-bold text-accent-2">{check.latest ?? '?'}</span>
              </p>
            )}
            <ul className="flex flex-col gap-1 font-mono text-[11.5px] text-fg">
              {check.commits.map(commit => (
                <li key={commit} className="truncate">
                  <span className="text-accent-2">{commit.slice(0, 7)}</span>
                  {commit.slice(7)}
                </li>
              ))}
              {more > 0 && <li className="text-fg-3">… dan {more} commit lagi</li>}
            </ul>
            <p className="mt-3">Update sekarang? Server di-stop sebentar lalu di-start lagi.</p>
          </>
        ),
        confirm: 'Update now',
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
  const service = state?.serviceInstalled ?? false;
  const serviceProgress = pending === 'service'
    ? 'Mengirim permintaan perubahan service…'
    : state?.busyTitle?.toLowerCase().includes('service')
      ? `${state.busyTitle} sedang berjalan. Setujui prompt izin administrator (UAC) jika muncul, lalu tunggu hasilnya.`
      : null;

  // Install and update are the same elevated setup (Service/Setup.cs), reported as an operation.
  const installService = () => void run('service', () => post('/api/service/install'));
  const confirmInstall = () =>
    setDialog({
      kind: 'confirm',
      tone: 'question',
      title: 'Install service',
      text:
        'Server akan di-run oleh Windows sebagai service FreeLLMAPI (account NT SERVICE\\FreeLLMAPI):\n\n' +
        '• tetap running walau launcher di-close atau di-update\n' +
        '• auto-start saat Windows boot, sebelum login\n' +
        '• auto-restart kalau crash\n\n' +
        'Butuh admin rights (UAC). Server yang sedang running di-stop sebentar.',
      confirm: 'Install',
      onConfirm: installService,
    });
  const confirmUninstall = () =>
    setDialog({
      kind: 'confirm',
      tone: 'question',
      title: 'Uninstall service',
      text:
        'Service FreeLLMAPI dihapus dan server kembali di-run oleh launcher, jadi ikut stop saat launcher exit.\n\n' +
        'Data dan settings FreeLLMAPI tidak berubah. Butuh admin rights (UAC).',
      confirm: 'Uninstall service',
      danger: true,
      onConfirm: () => void run('service', () => post('/api/service/uninstall')),
    });

  return (
    <div className="relative flex h-full flex-col">
      <div className="flex min-h-0 flex-1 flex-col gap-2.5 overflow-y-auto px-3.5 pt-3 pb-3">
        {/* fit: sections fold one at a time, oldest opened first, while the panel overflows. */}
        <AccordionScope fit>
          {tab === 'server' && (
            <>
              {/* Status above the sections; they fold one at a time (fit) to leave it room. */}
              <Hud />
              <ConnectionSections />
            </>
          )}

          {tab === 'freellmapi' && (
            <>
          <Section title="Dashboard" icon={LayoutDashboard}>
            <div className="flex flex-col gap-2">
              <Button icon={RefreshCw} disabled={!state?.canReload} onClick={() => void run('reload', () => post('/api/dashboard/reload'))}>
                Reload
              </Button>
              <Button icon={ExternalLink} onClick={() => void run('browser', () => post('/api/open/browser'))}>
                Browser
              </Button>
            </div>
          </Section>

          <Section
            title="Maintenance"
            icon={Wrench}
            summary={state?.busyTitle ?? (updateAvailable ? <span className="text-warn">{latest} available</span> : (upstream ?? undefined))}
          >
            <div className="mb-2 flex items-center gap-2 text-[12px]">
              <span className="text-fg-3">Version</span>
              {upstream ? (
                <button
                  type="button"
                  className="cursor-pointer font-mono text-[11.5px] text-accent-2 underline-offset-2 hover:underline focus-visible:underline focus-visible:outline-none"
                  title={`Buka halaman release ${upstream.split('+')[0]} di GitHub, di panel dashboard.`}
                  onClick={() => void run('release', () => post('/api/open/release'))}
                >
                  {upstream}
                </button>
              ) : (
                <span className="font-mono text-[11.5px]">—</span>
              )}
              {updateAvailable ? (
                <span className="ml-auto font-mono text-[11.5px] text-warn">{latest} available</span>
              ) : (
                checkedAt && <span className="ml-auto text-[11px] text-fg-3">dicek {checkedAt}</span>
              )}
            </div>
            <div className="flex flex-col gap-2">
              <Button icon={Download} disabled={!state?.canMaintain || busy} onClick={() => void checkUpdate()}>
                {pending === 'check' ? 'Checking…' : 'Check update'}
              </Button>
              <Button
                icon={Hammer}
                disabled={!state?.canMaintain || busy}
                onClick={() =>
                  setDialog({
                    kind: 'confirm',
                    tone: 'question',
                    title: 'Install & build',
                    text: 'Install dependencies lalu rebuild FreeLLMAPI? Pakai Bun kalau ada, kalau tidak npm.\n\nServer di-stop selama proses ini, lalu di-start lagi.',
                    confirm: 'Start',
                    onConfirm: () => void run('build', () => post('/api/maintenance/install-build', { startAfter: false })),
                  })
                }
              >
                Build
              </Button>
            </div>
          </Section>

          <Section title="Files" icon={FolderOpen}>
            <div className="flex flex-col gap-2">
              <Button icon={FolderOpen} onClick={() => void run('folder', () => post('/api/open/folder'))}>
                Folder
              </Button>
              <Button icon={FileCog} onClick={() => void run('env', () => post('/api/open/env'))}>
                Edit .env
              </Button>
            </div>
          </Section>
            </>
          )}

          {tab === 'launcher' && (
            <>
          <Section
            title="Service"
            icon={ServerCog}
            summary={
              state?.serviceOutdated ? (
                <span className="text-warn">Update needed</span>
              ) : service ? (
                'Windows service'
              ) : (
                'Run by launcher'
              )
            }
          >
            {serviceProgress && <p role="status" className="text-[12px] leading-relaxed text-accent-2">{serviceProgress}</p>}
            {serviceResult && (
              <p role={serviceResult.ok ? 'status' : 'alert'} className={`text-[12px] leading-relaxed ${serviceResult.ok ? 'text-good' : 'text-bad'}`}>
                {serviceResult.message}
              </p>
            )}
            {service ? (
              <>
                <p className="text-[12px] leading-relaxed text-fg-2">
                  Server running sebagai Windows service <span className="font-mono text-fg">FreeLLMAPI</span>: tetap running walau launcher di-close, dan
                  auto-start saat Windows boot.
                </p>
                {state?.serviceOutdated && (
                  <div className="flex gap-2 rounded-[8px] border-2 border-warn/50 bg-warn/10 px-2.5 py-2 text-[12px] leading-snug text-fg">
                    <TriangleAlert size={15} className="mt-px shrink-0 text-warn" />
                    <span>{state.serviceOutdated} Klik Update untuk apply (butuh admin rights).</span>
                  </div>
                )}
                <div className="flex flex-col gap-2">
                  <Button icon={RefreshCw} variant={state?.serviceOutdated ? 'primary' : 'default'} disabled={!state?.serviceAvailable || busy} onClick={installService}>
                    Update
                  </Button>
                  <Button icon={Unplug} disabled={busy} onClick={confirmUninstall}>
                    Uninstall
                  </Button>
                  <Button icon={FolderOpen} onClick={() => void run('service-logs', () => post('/api/open/service-logs'))}>
                    Service log folder
                  </Button>
                </div>
              </>
            ) : (
              <>
                <p className="text-[12px] leading-relaxed text-fg-2">
                  Server sekarang ikut stop saat launcher exit. Sebagai Windows service, server tetap running tanpa launcher dan auto-start saat Windows
                  boot.
                </p>
                <Button icon={ShieldCheck} disabled={!state?.serviceAvailable || !state?.canMaintain || busy} onClick={confirmInstall}>
                  Install service
                </Button>
                {state && !state.serviceAvailable && (
                  <p className="text-[11.5px] text-fg-3">FreeLLMAPI.Service.exe tidak ada di samping launcher. Publish ulang launcher.</p>
                )}
              </>
            )}
          </Section>

          <SettingsSection
            onRestart={() => void run('restart', () => post('/api/server/restart'))}
            onApplyService={installService}
            onMessage={(tone, title, text) => setDialog({ kind: 'message', tone, title, text })}
          />
            </>
          )}
        </AccordionScope>
      </div>

      {tab === 'server' && (
        // Always at hand, outside the sections; the status ring above shows how the server is.
        // 70% wide outline buttons, centred under the status ring. The first is a toggle: its caption is the server's state,
        // and on hover or focus it says what a click does (both stacked in one cell, so the width never jumps).
        <div className="flex shrink-0 flex-col items-center gap-2 border-t border-line px-3.5 pt-3 pb-5">
          <Button
            className={`btn-outline toggle server-toggle ${running ? 'is-on' : 'is-off'} w-[70%]`}
            disabled={!state?.canToggle || busy}
            aria-label={running ? 'Stop server' : 'Start server'}
            onClick={() => void run('toggle', () => post('/api/server/toggle'))}
          >
            <span className="toggle-captions">
              <span className="toggle-state flex items-center justify-center gap-2">
                <Dot state={state?.state} />
                {STATE_CAPTION[state?.state ?? 'stopped']}
              </span>
              <span className="toggle-action flex items-center justify-center gap-2">
                {running ? <Square size={16} strokeWidth={2} /> : <Play size={16} strokeWidth={2} />}
                {running ? 'Stop server' : 'Start server'}
              </span>
            </span>
          </Button>
          <Button
            className="btn-outline w-[70%]"
            icon={RotateCw}
            disabled={!state?.canRestart || busy}
            onClick={() => void run('restart', () => post('/api/server/restart'))}
          >
            Restart
          </Button>
        </div>
      )}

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
              <Button onClick={close}>Cancel</Button>
            </>
          }
        >
          {dialog.text}
        </Modal>
      )}
    </div>
  );
}
