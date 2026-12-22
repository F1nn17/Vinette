import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { resetCsrfToken } from '@/shared/api/client';
import { lazy } from 'react';
import { SecondFactorGate } from './SecondFactorGate';
import { SecondFactorSetup } from './SecondFactorSetup';
import { SessionContext, type SessionValue } from './session-context';

const json = (body: unknown) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

const Setup = lazy(() => Promise.resolve({ default: SecondFactorSetup }));

let me: Record<string, unknown>;
let twoFactor: { authenticatorEnabled: boolean; passkeys: unknown[] };
let meCalls: number;

const session: SessionValue = {
  status: 'signedIn',
  address: 'alice@example.test',
  notice: null,
  signIn: () => Promise.resolve(),
  finishSignIn: () => undefined,
  signOut: vi.fn(() => Promise.resolve()),
};

beforeEach(() => {
  resetCsrfToken();
  meCalls = 0;
  me = {
    address: 'alice@example.test',
    secondFactorRequired: false,
    secondFactorSetupRequired: false,
  };
  twoFactor = { authenticatorEnabled: false, passkeys: [] };
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/me') {
        meCalls += 1;
        return Promise.resolve(json(me));
      }
      if (input === '/api/v1/auth/2fa')
        return Promise.resolve(
          json({ ...twoFactor, recoveryCodesLeft: 0, passkeysAvailable: false }),
        );
      return Promise.resolve(new Response(null, { status: 204 }));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <SessionContext.Provider value={session}>
        <MemoryRouter>
          <Routes>
            <Route element={<SecondFactorGate setup={Setup} />}>
              <Route index element={<p>The mail</p>} />
            </Route>
          </Routes>
        </MemoryRouter>
      </SessionContext.Provider>
    </QueryClientProvider>,
  );
}

describe('SecondFactorGate', () => {
  it('lets everyone through where the profile is off', async () => {
    open();

    expect(await screen.findByText('The mail')).toBeInTheDocument();
  });

  it('shows only the setup of the second step to a mailbox that has none, and the way out', async () => {
    me = { ...me, secondFactorSetupRequired: true };
    open();

    expect(
      await screen.findByRole('heading', { level: 1, name: 'Включите второй шаг при входе' }),
    ).toBeInTheDocument();
    expect(screen.queryByText('The mail')).toBeNull();
    expect(
      await screen.findByRole('button', { name: 'Подключить приложение' }),
    ).toBeInTheDocument();
    // nothing to continue with until a way of taking the step is connected
    expect(screen.getByRole('button', { name: 'Продолжить' })).toBeDisabled();
    expect(document.title).toContain('Включите второй шаг при входе');

    await userEvent.click(screen.getByRole('button', { name: 'Выйти' }));
    expect(session.signOut).toHaveBeenCalled();
  });

  it('opens the mail once there is a step and the server agrees', async () => {
    me = { ...me, secondFactorSetupRequired: true };
    twoFactor = { authenticatorEnabled: true, passkeys: [] };
    open();

    const next = await screen.findByRole('button', { name: 'Продолжить' });
    await vi.waitFor(() => expect(next).toBeEnabled());
    me = { ...me, secondFactorSetupRequired: false };
    const before = meCalls;
    await userEvent.click(next);

    expect(await screen.findByText('The mail')).toBeInTheDocument();
    expect(meCalls).toBeGreaterThan(before);
  });
});
