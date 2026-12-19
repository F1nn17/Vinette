import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ToastProvider } from '@/shared/toast';
import {
  applyUpdate,
  registerServiceWorker,
  resetUpdateStateForTests,
  useUpdateReady,
} from './service-worker';
import { UpdatePrompt } from './UpdatePrompt';

afterEach(() => {
  resetUpdateStateForTests(null);
  vi.unstubAllGlobals();
});

describe('registerServiceWorker', () => {
  it('does nothing outside a built application (the development server has no worker)', async () => {
    const register = vi.fn();
    vi.stubGlobal('navigator', { ...navigator, serviceWorker: { register } });

    await registerServiceWorker();

    expect(register).not.toHaveBeenCalled();
  });
});

describe('the update of the application', () => {
  it('is offered when a new version waits, and switching to it tells the waiting worker, nothing else', async () => {
    const postMessage = vi.fn();
    render(
      <ToastProvider>
        <UpdatePrompt />
        <Probe />
      </ToastProvider>,
    );
    expect(screen.queryByRole('status', { name: '' })).toBeNull();
    expect(screen.getByTestId('ready')).toHaveTextContent('no');

    act(() => resetUpdateStateForTests({ postMessage } as unknown as ServiceWorker));

    expect(screen.getByTestId('ready')).toHaveTextContent('yes');
    expect(await screen.findByText('Доступна новая версия приложения.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Обновить' }));
    expect(postMessage).toHaveBeenCalledWith({ type: 'SKIP_WAITING' });
  });

  it('does not fail when there is nothing waiting', () => {
    expect(() => applyUpdate()).not.toThrow();
  });
});

function Probe() {
  return <span data-testid="ready">{useUpdateReady() ? 'yes' : 'no'}</span>;
}
