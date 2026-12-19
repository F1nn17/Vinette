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

// One handler for every message from the page: the update button and the language for the push text.
self.addEventListener('message', (event) => {
  const data = event.data;
  if (!data) return;
  if (data.type === 'SKIP_WAITING') self.skipWaiting();
  if (
    data.type === 'SET_LANGUAGE' &&
    typeof data.language === 'string' &&
    data.language.length < 12
  ) {
    event.waitUntil(
      caches.open(PREFS).then((cache) => cache.put(LANG_KEY, new Response(data.language))),
    );
  }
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

/*
 * Web Push (VIN-250, docs/adr/0031-web-push.md). The server sends only an encrypted "there is new mail" signal; there is nothing of the mail in it, so
 * the notification says only that. The text is in the language the page last told the worker (the page keeps it in a small cache entry), else in the browser's.
 */
const PREFS = 'vinette-prefs';
const LANG_KEY = '/__language';
const NEW_MAIL = {
  ru: 'Новое письмо',
  en: 'New message',
  de: 'Neue Nachricht',
  fr: 'Nouveau message',
  es: 'Nuevo mensaje',
  hy: 'Նոր նամակ',
};

async function newMailText() {
  let language = '';
  try {
    const stored = await (await caches.open(PREFS)).match(LANG_KEY);
    if (stored) language = await stored.text();
  } catch (error) {
    // no stored language: the browser's is used
  }
  const wanted = (language || self.navigator.language || 'en').toLowerCase().slice(0, 2);
  return NEW_MAIL[wanted] || NEW_MAIL.en;
}

self.addEventListener('push', (event) => {
  event.waitUntil(showNewMail());
});

async function showNewMail() {
  const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
  const looking = windows.some((client) => client.visibilityState === 'visible');
  await self.registration.showNotification(await newMailText(), {
    tag: 'vinette-new-mail',
    renotify: !looking,
    silent: looking,
    icon: '/icons/icon-192.png',
    badge: '/icons/icon-192.png',
    data: { url: '/mail/inbox' },
  });
  if (looking) {
    // Somebody is looking at the application already: the browser still wants a notification for every push, so one is shown and taken away at once.
    await new Promise((resolve) => setTimeout(resolve, 1500));
    for (const shown of await self.registration.getNotifications({ tag: 'vinette-new-mail' }))
      shown.close();
  }
}

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  event.waitUntil(openInbox());
});

async function openInbox() {
  const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
  const mine = windows.find((client) => new URL(client.url).origin === self.location.origin);
  if (mine) {
    await mine.focus();
    if ('navigate' in mine && !new URL(mine.url).pathname.startsWith('/mail')) {
      try {
        await mine.navigate('/mail/inbox');
      } catch (error) {
        // a page that cannot be navigated stays where it is
      }
    }
    return;
  }
  await self.clients.openWindow('/mail/inbox');
}
