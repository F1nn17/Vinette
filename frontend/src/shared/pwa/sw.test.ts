import source from '../../../public/sw.js?raw';

/**
 * The worker (public/sw.js) is a plain script. It is run here with a stand-in for the browser's worker environment, to check its
 * policy: which requests it answers from its cache and which it never touches (VIN-230, docs/adr/0029).
 */

type Handler = (event: unknown) => void;

function load() {
  const handlers = new Map<string, Handler>();
  const stored = new Map<string, Response>();
  const fetched: string[] = [];
  const cache = {
    addAll: vi.fn(async () => undefined),
    match: vi.fn(async (request: Request) => stored.get(new URL(request.url).pathname)),
    put: vi.fn(async (request: Request | string, response: Response) => {
      const path = typeof request === 'string' ? request : new URL(request.url).pathname;
      stored.set(path, response);
    }),
  };
  const caches = {
    open: vi.fn(async () => cache),
    match: vi.fn(async (path: string) => stored.get(path)),
    keys: vi.fn(async () => ['vinette-static-old', 'vinette-static-test', 'something-else']),
    delete: vi.fn(async () => true),
  };
  let online = true;
  const self = {
    location: { origin: 'https://mail.example.com' },
    addEventListener: (type: string, handler: Handler) => handlers.set(type, handler),
    skipWaiting: vi.fn(),
    clients: { claim: vi.fn(async () => undefined) },
  };
  const fetchStub = async (request: Request) => {
    fetched.push(new URL(request.url).pathname);
    if (!online) throw new TypeError('offline');
    const path = new URL(request.url).pathname;
    return new Response(path.startsWith('/assets') ? 'js' : '<html></html>', {
      headers: { 'content-type': path.startsWith('/assets') ? 'text/javascript' : 'text/html' },
    });
  };
  new Function('self', 'caches', 'fetch', source.replace('__BUILD_ID__', 'test'))(
    self,
    caches,
    fetchStub,
  );

  const request = (
    path: string,
    init: { method?: string; mode?: string; origin?: string } = {},
  ) => ({
    url: `${init.origin ?? 'https://mail.example.com'}${path}`,
    method: init.method ?? 'GET',
    mode: init.mode ?? 'no-cors',
    headers: new Headers(),
  });
  /** Whether the worker took the request over, and what it answered. */
  async function ask(req: ReturnType<typeof request>) {
    let answer: Promise<Response> | undefined;
    handlers.get('fetch')!({ request: req, respondWith: (p: Promise<Response>) => (answer = p) });
    return answer
      ? { handled: true as const, response: await answer }
      : { handled: false as const };
  }
  return {
    handlers,
    caches,
    cache,
    stored,
    fetched,
    self,
    request,
    ask,
    setOnline: (v: boolean) => (online = v),
  };
}

describe('the service worker', () => {
  it('never touches the API, the live channel, branding, other origins or anything that is not a GET', async () => {
    const sw = load();

    for (const path of [
      '/api/v1/messages',
      '/api/v1/folders',
      '/hubs/mail/negotiate',
      '/branding/logo',
      '/manifest.webmanifest',
      '/sw.js',
      '/something-else.json',
    ]) {
      expect((await sw.ask(sw.request(path))).handled, path).toBe(false);
    }
    expect((await sw.ask(sw.request('/api/v1/messages', { mode: 'navigate' }))).handled).toBe(
      false,
    );
    expect((await sw.ask(sw.request('/hubs/mail', { mode: 'navigate' }))).handled).toBe(false);
    expect(
      (await sw.ask(sw.request('/assets/app.js', { origin: 'https://evil.example' }))).handled,
    ).toBe(false);
    expect((await sw.ask(sw.request('/assets/app.js', { method: 'POST' }))).handled).toBe(false);
    expect(sw.cache.put).not.toHaveBeenCalled();
  });

  it('keeps the built files and gives them from the store the second time', async () => {
    const sw = load();

    await sw.ask(sw.request('/assets/index-abc.js'));
    const second = await sw.ask(sw.request('/assets/index-abc.js'));

    expect(second.handled).toBe(true);
    expect(sw.fetched.filter((p) => p === '/assets/index-abc.js')).toHaveLength(1);
  });

  it('opens the stored page shell when there is no network, and fails like the browser would when there is none stored', async () => {
    const sw = load();
    const online = await sw.ask(sw.request('/mail/INBOX', { mode: 'navigate' }));
    expect(online.handled).toBe(true);
    expect(sw.stored.has('/')).toBe(true);

    sw.setOnline(false);
    const offline = await sw.ask(sw.request('/mail/INBOX', { mode: 'navigate' }));
    expect(offline.handled && (await offline.response.text())).toBe('<html></html>');

    sw.stored.clear();
    await expect(sw.ask(sw.request('/', { mode: 'navigate' }))).rejects.toThrow();
  });

  it('removes the stores of older versions when it takes over, and only its own kind', async () => {
    const sw = load();
    const waits: Promise<unknown>[] = [];
    sw.handlers.get('activate')!({ waitUntil: (p: Promise<unknown>) => waits.push(p) });
    await Promise.all(waits);

    expect(sw.caches.delete).toHaveBeenCalledWith('vinette-static-old');
    expect(sw.caches.delete).not.toHaveBeenCalledWith('vinette-static-test');
    expect(sw.caches.delete).not.toHaveBeenCalledWith('something-else');
    expect(sw.self.clients.claim).toHaveBeenCalled();
  });

  it('waits for the page to say "update" before it takes over', () => {
    const sw = load();

    expect(sw.self.skipWaiting).not.toHaveBeenCalled();
    sw.handlers.get('message')!({ data: { type: 'SOMETHING' } });
    expect(sw.self.skipWaiting).not.toHaveBeenCalled();
    sw.handlers.get('message')!({ data: { type: 'SKIP_WAITING' } });
    expect(sw.self.skipWaiting).toHaveBeenCalledOnce();
  });
});
