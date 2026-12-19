import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { App } from '@/app/App';
import { initTheme } from '@/shared/theme';
import { i18nReady } from '@/shared/i18n';
import { registerServiceWorker } from '@/shared/pwa/service-worker';
import '@/styles/global.css';

initTheme();
await i18nReady;

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);

void registerServiceWorker();
