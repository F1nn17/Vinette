/*
 * The service worker of the application (VIN-230). It does one thing: it keeps the static files of the application (the page shell,
 * scripts, styles, fonts, icons) so that the installed application opens without a network. It never touches mail:
 * only the paths listed below are ever answered from the cache; the API, the live channel, the pictures and attachments of messages
 * and everything else go straight to the network as if the worker were not there, and nothing of them is stored.
 * The policy is in docs/adr/0029-installable-app-service-worker.md.
 *
 * BUILD_ID is replaced at build time (vite.config.ts) with a hash of the files of the build, so that every release has a new worker
 * and the browser notices it. A new worker waits until the user agrees to the update (the page asks it with "SKIP_WAITING").
 */
const BUILD_ID = '__BUILD_ID__';
const CACHE = `vinette-static-${BUILD_ID}`;

/** What is stored when the worker is installed: the page shell and the files it needs before anything else. */
const PRECACHE = [
  '/',
  '/favicon.svg',
  '/theme-init.js',
  '/icons/icon-192.png',
  '/icons/icon-512.png',
];

/** The only paths answered from the cache (besides the page shell): the built files (their names carry a hash) and the icons. */
const isStaticFile = (path) =>
  path.startsWith('/assets/') ||
  path.startsWith('/icons/') ||
  path === '/favicon.svg' ||
  path === '/theme-init.js';

/** A page of the application (a navigation): never an address of the server's own endpoints. */
const isAppPage = (path) =>
  !/^\/(api|hubs|branding|manifest\.webmanifest|sw\.js|assets|icons)(\/|$)/.test(path);

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches
      .open(CACHE)
      .then((cache) => cache.addAll(PRECACHE.map((url) => new Request(url, { cache: 'reload' })))),
  );
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches
      .keys()
      .then((names) =>
        Promise.all(
          names
            .filter((name) => name.startsWith('vinette-static-') && name !== CACHE)
            .map((name) => caches.delete(name)),
        ),
      )
      .then(() => self.clients.claim()),
  );
});

self.addEventListener('message', (event) => {
  if (event.data && event.data.type === 'SKIP_WAITING') self.skipWaiting();
});

self.addEventListener('fetch', (event) => {
  const request = event.request;
  if (request.method !== 'GET') return;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) return;

  if (request.mode === 'navigate') {
    if (!isAppPage(url.pathname)) return;
    event.respondWith(shell(request));
    return;
  }
  if (isStaticFile(url.pathname)) event.respondWith(staticFile(request));
  // anything else: no respondWith, the browser asks the network itself
});

/** A page: from the network when there is one (and the shell is refreshed), the stored shell when there is not. */
async function shell(request) {
  try {
    const response = await fetch(request);
    const type = response.headers.get('content-type') || '';
    if (response.ok && type.includes('text/html')) {
      const cache = await caches.open(CACHE);
      await cache.put('/', response.clone());
    }
    return response;
  } catch (error) {
    const stored = await caches.match('/', { cacheName: CACHE });
    if (stored) return stored;
    throw error;
  }
}

/** A built file: the stored copy if there is one, else the network (and the answer is stored). */
async function staticFile(request) {
  const cache = await caches.open(CACHE);
  const stored = await cache.match(request);
  if (stored) return stored;
  const response = await fetch(request);
  if (response.ok) await cache.put(request, response.clone());
  return response;
}
