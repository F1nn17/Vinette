import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider, useLocation } from 'react-router';
import { SidebarSavedSearches } from './SidebarSavedSearches';

const json = (body: unknown) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

function Where() {
  const location = useLocation();
  return <p data-testid="where">{location.pathname + location.search}</p>;
}

function renderSidebar(active?: string) {
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>((input) => {
      const url = new URL(String(input), 'http://localhost');
      if (url.pathname === '/api/v1/settings')
        return Promise.resolve(
          json({
            density: 'comfortable',
            language: null,
            labelColors: {},
            savedSearches: [{ id: 'a1', name: 'Счета', query: 'q=счёт&attachment=true' }],
          }),
        );
      if (url.pathname === '/api/v1/folders')
        return Promise.resolve(
          json({ folders: [{ path: 'INBOX', name: 'INBOX', role: 'inbox' }] }),
        );
      return Promise.resolve(json({}));
    }),
  );
  const router = createMemoryRouter(
    [
      {
        path: '*',
        element: (
          <>
            <SidebarSavedSearches activeId={active} onNavigate={() => undefined} />
            <Where />
          </>
        ),
      },
    ],
    { initialEntries: ['/mail/inbox'] },
  );
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <RouterProvider router={router} />
    </QueryClientProvider>,
  );
}

afterEach(() => vi.unstubAllGlobals());

describe('SidebarSavedSearches', () => {
  it('lists the saved searches as links and marks the open one', async () => {
    renderSidebar('a1');

    const link = await screen.findByRole('link', { name: 'Счета' });
    expect(link).toHaveAttribute('href', '/mail/@search/a1');
    expect(link).toHaveAttribute('aria-current', 'page');
  });

  it('opens the advanced search and goes to its results', async () => {
    const user = userEvent.setup();
    renderSidebar();

    await user.click(screen.getByRole('button', { name: 'Расширенный поиск' }));
    const submit = await screen.findByRole('button', { name: 'Найти' });
    expect(submit).toBeDisabled();

    await user.type(screen.getByLabelText('Слова'), 'отчёт');
    await user.type(screen.getByLabelText('От кого'), 'bob');
    await user.click(screen.getByLabelText('Только с вложениями'));
    await user.click(submit);

    await waitFor(() => {
      const where = screen.getByTestId('where').textContent ?? '';
      expect(where.startsWith('/mail/@search/new?')).toBe(true);
      const params = new URLSearchParams(where.split('?')[1]);
      expect(params.get('q')).toBe('отчёт');
      expect(params.get('from')).toBe('bob');
      expect(params.get('attachment')).toBe('true');
    });
  });
});
