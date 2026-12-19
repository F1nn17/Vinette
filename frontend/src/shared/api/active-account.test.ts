import {
  getActiveAccount,
  isAccountPath,
  setActiveAccount,
  withActiveAccount,
} from './active-account';
import { apiGet, apiPost, resetCsrfToken } from './client';

describe('active account', () => {
  afterEach(() => {
    setActiveAccount(null);
    vi.unstubAllGlobals();
  });

  it('keeps the choice in the session storage and forgets it on null', () => {
    setActiveAccount('h1');
    expect(getActiveAccount()).toBe('h1');
    expect(window.sessionStorage.getItem('vinette.account')).toBe('h1');

    setActiveAccount(null);
    expect(getActiveAccount()).toBeNull();
    expect(window.sessionStorage.getItem('vinette.account')).toBeNull();
  });

  it('is not for the calls about the user himself', () => {
    expect(isAccountPath('/api/v1/messages')).toBe(true);
    expect(isAccountPath('/api/v1/folders')).toBe(true);
    for (const path of ['/api/v1/me', '/api/v1/auth/login', '/api/v1/accounts/x', '/api/v1/csrf']) {
      expect(isAccountPath(path)).toBe(false);
    }
  });

  it('names the mailbox in a link only when a connected one is shown', () => {
    expect(withActiveAccount('/api/v1/messages/a/source')).toBe('/api/v1/messages/a/source');

    setActiveAccount('h 1');

    expect(withActiveAccount('/api/v1/messages/a/source')).toBe(
      '/api/v1/messages/a/source?account=h%201',
    );
    expect(withActiveAccount('/api/v1/messages/a/x?y=1')).toBe(
      '/api/v1/messages/a/x?y=1&account=h%201',
    );
  });

  describe('in requests', () => {
    const headers = (mock: ReturnType<typeof vi.fn<typeof fetch>>, i = 0) =>
      mock.mock.calls[i]?.[1]?.headers as Record<string, string>;

    it('sends the header on mailbox calls and not on the calls about the user', async () => {
      const mock = vi.fn<typeof fetch>(() =>
        Promise.resolve(new Response('{}', { headers: { 'Content-Type': 'application/json' } })),
      );
      vi.stubGlobal('fetch', mock);
      resetCsrfToken();
      setActiveAccount('h1');

      await apiGet('/api/v1/folders');
      await apiGet('/api/v1/me');
      await apiPost('/api/v1/accounts', {});

      expect(headers(mock, 0)['X-Vinette-Account']).toBe('h1');
      expect(headers(mock, 1)['X-Vinette-Account']).toBeUndefined();
      const post = mock.mock.calls.find(([, init]) => init?.method === 'POST');
      expect((post?.[1]?.headers as Record<string, string>)['X-Vinette-Account']).toBeUndefined();
    });

    it('sends no header for the main mailbox', async () => {
      const mock = vi.fn<typeof fetch>(() =>
        Promise.resolve(new Response('{}', { headers: { 'Content-Type': 'application/json' } })),
      );
      vi.stubGlobal('fetch', mock);

      await apiGet('/api/v1/folders');

      expect(headers(mock)['X-Vinette-Account']).toBeUndefined();
    });
  });
});
