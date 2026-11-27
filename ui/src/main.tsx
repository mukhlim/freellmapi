import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import './styles.css';
import { Controls, type ControlsTab } from './Controls';
import { LogPanel } from './LogPanel';
import { Tray } from './Tray';
import { Code } from './code/Code';
import { loadSectionState } from './ui';

// One bundle for /controls/<tab>, /log/<page>, /code and the tray popup.
const [view = 'controls', sub] = location.pathname.replace(/^\/+/, '').split('/');
document.documentElement.dataset.view = view || 'controls';
const tabs: ControlsTab[] = ['server', 'freellmapi', 'launcher'];
const tab: ControlsTab = tabs.find(name => name === sub) ?? 'server';
const controls = view !== 'log' && view !== 'tray' && view !== 'code';
const page = view === 'code' ? <Code /> : view === 'log' ? <LogPanel kind={sub === 'models' ? 'models' : 'process'} /> : view === 'tray' ? <Tray /> : <Controls tab={tab} />;

const render = () =>
  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      {page}
    </StrictMode>,
  );

// The control panel's accordion opens in its remembered state, so load that first.
if (controls) void loadSectionState().finally(render);
else render();
