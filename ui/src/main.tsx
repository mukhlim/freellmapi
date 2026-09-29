import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import './styles.css';
import { Controls } from './Controls';
import { LogPanel } from './LogPanel';
import { Tray } from './Tray';
import { loadSectionState } from './ui';

// One bundle, three WebView2 panes: /controls (right panel), /log (under the dashboard), /tray (the tray popup).
const view = location.pathname.replace(/^\/+/, '') || 'controls';
document.documentElement.dataset.view = view;
const Root = view === 'log' ? LogPanel : view === 'tray' ? Tray : Controls;

const render = () =>
  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      <Root />
    </StrictMode>,
  );

// The control panel's accordion opens in its remembered state, so load that first.
if (Root === Controls) void loadSectionState().finally(render);
else render();
