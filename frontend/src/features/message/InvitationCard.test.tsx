import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { ToastProvider } from '@/shared/toast';
import type { components } from '@/shared/api/schema';
import type { MessageDetail } from './api';
import { InvitationCard } from './InvitationCard';

type Invitation = components['schemas']['InvitationDto'];

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

const invitation = (over: Partial<Invitation> = {}): Invitation => ({
  method: 'request',
  title: 'Планирование',
  location: 'Переговорная 4',
  description: 'Приготовьте заметки',
  start: '2026-10-20T08:00:00Z',
  end: '2026-10-20T09:00:00Z',
  allDay: false,
  repeat: 'weekly',
  organizer: { name: 'Ольга', address: 'olga@example.org' },
  attendeeCount: 3,
  attendees: [],
  myResponse: 'none',
  updated: false,
  canRespond: true,
  canUseCalendar: true,
  organizerDiffers: false,
  ...over,
});

const detail = (inv: Invitation | null): MessageDetail =>
  ({ id: 'SU5CT1g.1.7', invitation: inv }) as MessageDetail;

let posts: { url: string; body: unknown }[];
let answer: () => Response;

beforeEach(() => {
  resetCsrfToken();
  posts = [];
  answer = () => json({ response: 'accepted', replySent: true, calendar: 'saved', copy: 'saved' });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      posts.push({ url: String(input), body: init?.body ? JSON.parse(String(init.body)) : null });
      return Promise.resolve(answer());
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function show(message: MessageDetail) {
  return render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <ToastProvider>
        <InvitationCard message={message} />
      </ToastProvider>
    </QueryClientProvider>,
  );
}

describe('InvitationCard', () => {
  it('shows nothing for a message without a meeting', () => {
    const { container } = show(detail(null));

    expect(container).toBeEmptyDOMElement();
  });

  it('shows what, when, where and who, and offers three answers', () => {
    show(detail(invitation()));

    expect(screen.getByText('Планирование')).toBeInTheDocument();
    expect(screen.getByText(/20 октября/)).toBeInTheDocument();
    expect(screen.getByText('Переговорная 4')).toBeInTheDocument();
    expect(screen.getByText('Организатор: Ольга')).toBeInTheDocument();
    expect(screen.getByText('Повторяется каждую неделю')).toBeInTheDocument();
    expect(screen.getByText('Приглашены 3 человека')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Принять' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Возможно' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Отклонить' })).toBeInTheDocument();
  });

  it('sends the decision only when a button is pressed, and says what it did', async () => {
    show(detail(invitation()));
    expect(posts).toHaveLength(0);

    await userEvent.click(screen.getByRole('button', { name: 'Принять' }));

    await waitFor(() => expect(posts).toHaveLength(1));
    expect(posts[0]).toEqual({
      url: '/api/v1/messages/SU5CT1g.1.7/invitation',
      body: { response: 'accepted' },
    });
    expect(await screen.findByText('Ответ отправлен, встреча в календаре')).toBeInTheDocument();
    expect(screen.getByText('Вы приняли приглашение')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Принять' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('shows the answer given before', () => {
    show(detail(invitation({ myResponse: 'declined' })));

    expect(screen.getByRole('status')).toHaveTextContent('Вы отклонили приглашение');
    expect(screen.getByRole('button', { name: 'Отклонить' })).toHaveAttribute(
      'aria-pressed',
      'true',
    );
  });

  it('says so when the answer was sent but the calendar did not take it', async () => {
    answer = () =>
      json({ response: 'accepted', replySent: true, calendar: 'failed', copy: 'saved' });
    show(detail(invitation()));

    await userEvent.click(screen.getByRole('button', { name: 'Принять' }));

    expect(await screen.findByText(/с календарём не вышло/)).toBeInTheDocument();
  });

  it('does not talk about a calendar that is not there', async () => {
    answer = () => json({ response: 'accepted', replySent: true, calendar: 'none', copy: 'saved' });
    show(detail(invitation({ canUseCalendar: false })));

    await userEvent.click(screen.getByRole('button', { name: 'Принять' }));

    expect(await screen.findByText('Ответ отправлен')).toBeInTheDocument();
  });

  it('shows the reason in words when the answer was refused', async () => {
    answer = () => json({ code: 'send_refused', title: 'x', status: 422 }, { status: 422 });
    show(detail(invitation()));

    await userEvent.click(screen.getByRole('button', { name: 'Принять' }));

    expect(await screen.findByRole('alert')).toBeInTheDocument();
  });

  it('warns when the organizer is not the sender, and says where the answer goes', () => {
    show(detail(invitation({ organizerDiffers: true })));

    expect(screen.getByRole('note')).toHaveTextContent('olga@example.org');
    expect(screen.getByRole('note')).toHaveTextContent('Ответ уйдёт организатору');
  });

  it('offers no answer where none can be given, and says why', () => {
    show(detail(invitation({ canRespond: false })));

    expect(screen.queryByRole('button', { name: 'Принять' })).not.toBeInTheDocument();
    expect(screen.getByText(/Ответить на это приглашение отсюда нельзя/)).toBeInTheDocument();
  });

  it('marks a changed meeting', () => {
    show(detail(invitation({ updated: true })));

    expect(screen.getByRole('region', { name: 'Встречу изменили' })).toBeInTheDocument();
  });

  it('offers to take a called-off meeting out of the calendar, and does it on request', async () => {
    answer = () => json({ response: 'remove', replySent: false, calendar: 'removed' });
    show(detail(invitation({ method: 'cancel', canRespond: false })));

    expect(screen.getByRole('region', { name: 'Встреча отменена' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Принять' })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Убрать из календаря' }));

    await waitFor(() => expect(posts[0]?.body).toEqual({ response: 'remove' }));
    expect(
      await screen.findByText('Встреча убрана из календаря', { selector: '[role="status"]' }),
    ).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Убрать из календаря' })).not.toBeInTheDocument();
  });

  it('has no calendar button where there is no calendar', () => {
    show(detail(invitation({ method: 'cancel', canRespond: false, canUseCalendar: false })));

    expect(screen.queryByRole('button', { name: 'Убрать из календаря' })).not.toBeInTheDocument();
  });

  it('adds a shared event to the calendar without answering anybody', async () => {
    answer = () => json({ response: 'add', replySent: false, calendar: 'saved' });
    show(
      detail(invitation({ method: 'publish', canRespond: false, organizer: null, repeat: 'none' })),
    );

    await userEvent.click(screen.getByRole('button', { name: 'Добавить в календарь' }));

    await waitFor(() => expect(posts[0]?.body).toEqual({ response: 'add' }));
    expect(
      await screen.findByText('Добавлено в календарь', { selector: '[role="status"]' }),
    ).toBeInTheDocument();
  });

  it("shows somebody else's answer as a sentence, with no buttons", () => {
    show(
      detail(
        invitation({
          method: 'reply',
          canRespond: false,
          attendees: [{ name: 'Борис', address: 'bob@example.org', response: 'accepted' }],
        }),
      ),
    );

    expect(screen.getByText('Борис принимает приглашение')).toBeInTheDocument();
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
  });

  it("takes a guest's answer into the meeting the reader organizes, on the button", async () => {
    answer = () => json({ response: 'apply', replySent: false, calendar: 'updated' });
    show(
      detail(
        invitation({
          method: 'reply',
          canRespond: true,
          attendees: [{ name: 'Борис', address: 'bob@example.org', response: 'declined' }],
        }),
      ),
    );

    await userEvent.click(screen.getByRole('button', { name: 'Учесть ответ в календаре' }));

    expect(posts.at(-1)).toEqual({
      url: '/api/v1/messages/SU5CT1g.1.7/invitation',
      body: { response: 'apply' },
    });
    expect(await screen.findByText('Ответ учтён в календаре')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Учесть ответ в календаре' })).toBeDisabled();
  });

  it('says when the answer could not be taken in', async () => {
    answer = () => json({ response: 'apply', replySent: false, calendar: 'none' });
    show(detail(invitation({ method: 'reply', canRespond: true, attendees: [] })));

    await userEvent.click(screen.getByRole('button', { name: 'Учесть ответ в календаре' }));

    expect(await screen.findByText(/Ответ не учтён/u)).toBeInTheDocument();
  });

  it('shows markup in a title as text, never as markup', () => {
    const { container } = show(
      detail(
        invitation({
          title: '<img src=x onerror=alert(1)>Встреча',
          location: 'javascript:alert(1)',
        }),
      ),
    );

    expect(screen.getByText('<img src=x onerror=alert(1)>Встреча')).toBeInTheDocument();
    expect(container.querySelector('img')).toBeNull();
    expect(container.querySelector('a')).toBeNull();
  });

  it('shows a whole-day event by its dates', () => {
    show(
      detail(invitation({ allDay: true, start: '2026-12-24', end: '2026-12-26', repeat: 'none' })),
    );

    expect(screen.getByText(/24 декабря – 25 декабря/)).toBeInTheDocument();
  });
});
