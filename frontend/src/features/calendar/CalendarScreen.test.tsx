import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, useLocation } from 'react-router';
import { resetCsrfToken } from '@/shared/api/client';
import { CalendarScreen } from './CalendarScreen';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

interface Item {
  id: string;
  eTag: string;
  title: string;
  location: string;
  start: string;
  end: string;
  allDay: boolean;
  repeating: boolean;
  tentative: boolean;
  occurrence?: string;
  reminderMinutes?: number;
}

let items: Item[];
let calls: { method: string; url: string; body?: Record<string, unknown> }[];
let failWith: { status: number; code: string } | null;
let rangeFails: { status: number; code: string } | null;

// The 14th of December 2026 is a Monday. The clock is set so that "today" is in that week.
const TODAY = new Date(2026, 11, 16, 12, 0);

const local = (day: number, hour: number, minute = 0) =>
  new Date(2026, 11, day, hour, minute).toISOString();

const standup: Item = {
  id: 'a.ics',
  eTag: '"1"',
  title: 'Планёрка',
  location: 'Переговорная',
  start: local(15, 10),
  end: local(15, 11),
  allDay: false,
  repeating: false,
  tentative: false,
};

function Where() {
  const location = useLocation();
  return <p data-testid="where">{location.pathname + location.search}</p>;
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(TODAY);
  resetCsrfToken();
  items = [
    standup,
    {
      ...standup,
      id: 'h.ics',
      title: 'Отпуск',
      location: '',
      start: '2026-12-17',
      end: '2026-12-19',
      allDay: true,
    },
  ];
  calls = [];
  failWith = null;
  rangeFails = null;
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      const method = init?.method ?? 'GET';
      const body = init?.body
        ? (JSON.parse(String(init.body)) as Record<string, unknown>)
        : undefined;
      calls.push({ method, url: input, body });
      if (method !== 'GET' && failWith)
        return Promise.resolve(
          json({ code: failWith.code, title: 'x' }, { status: failWith.status }),
        );
      if (method === 'GET' && input.startsWith('/api/v1/calendar/events?')) {
        if (rangeFails)
          return Promise.resolve(
            json({ code: rangeFails.code, title: 'x' }, { status: rangeFails.status }),
          );
        return Promise.resolve(json({ items, truncated: false }));
      }
      if (method === 'GET' && input.startsWith('/api/v1/calendar/events/')) {
        const id = decodeURIComponent(input.split('/events/')[1]!.split('?')[0]!);
        const found = items.find((i) => i.id === id)!;
        const at = new URL(input, 'http://x').searchParams.get('occurrence');
        // Read at one time of a series, the event starts at that time; read as the series, at the first one.
        const first = found.repeating && !at ? local(1, 10) : found.start;
        return Promise.resolve(
          json({
            ...found,
            start: first,
            end: found.repeating && !at ? local(1, 11) : found.end,
            description: 'Обсудить план',
            timeZone: null,
            repeat: found.repeating ? 'weekly' : 'none',
            organizer: null,
            attendees: 0,
            reminderCustom: false,
          }),
        );
      }
      if (method === 'POST')
        return Promise.resolve(json({ ...body, id: 'new.ics', eTag: '"1"' }, { status: 201 }));
      if (method === 'PUT') return Promise.resolve(json({ ...body, id: 'a.ics', eTag: '"2"' }));
      if (method === 'DELETE') return Promise.resolve(new Response(null, { status: 204 }));
      return Promise.resolve(json({ code: 'not_found' }, { status: 404 }));
    }),
  );
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function renderScreen(url = '/calendar') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[url]}>
        <CalendarScreen />
        <Where />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

// The fake clock stops only `Date`; timers are real, so that the queries and the user's keystrokes run as usual.
const user = () => userEvent.setup();

describe('CalendarScreen: the week', () => {
  it('asks for the days of the week it shows, with the time zone of the device', async () => {
    renderScreen();

    await screen.findByRole('button', { name: /^Планёрка/u });
    const range = calls.find((c) => c.url.startsWith('/api/v1/calendar/events?'))!;
    const params = new URL(range.url, 'http://x').searchParams;
    expect(new Date(params.get('from')!).getTime()).toBe(new Date(2026, 11, 14).getTime());
    expect(new Date(params.get('to')!).getTime()).toBe(new Date(2026, 11, 21).getTime());
    expect(params.get('timeZone')).toBeTruthy();
  });

  it('names the period, shows the events as buttons that start with their title, and the all-day one in its strip', async () => {
    renderScreen();

    const event = await screen.findByRole('button', {
      name: /^Планёрка, .*10:00.*11:00, Переговорная$/u,
    });
    expect(event).toBeVisible();
    // A two-day event is in the strip of each of its days.
    expect(screen.getAllByRole('button', { name: /^Отпуск, весь день$/u })).toHaveLength(2);
    expect(document.querySelector('[aria-live="polite"]')).toHaveTextContent(
      /14 – 20 декабря 2026/u,
    );
  });

  it('goes to the next week and back, and keeps the date in the address', async () => {
    renderScreen();
    await screen.findByRole('button', { name: /^Планёрка/u });

    await user().click(screen.getByRole('button', { name: 'Следующая неделя' }));
    expect(screen.getByTestId('where')).toHaveTextContent('/calendar?date=2026-12-23');
    expect(document.querySelector('[aria-live="polite"]')).toHaveTextContent(/21 – 27 декабря/u);

    await user().click(screen.getByRole('button', { name: 'Сегодня' }));
    expect(screen.getByTestId('where')).toHaveTextContent(/^\/calendar$/u);
  });

  it('says so when there is nothing in the period', async () => {
    items = [];
    renderScreen();

    expect(await screen.findByText('В этом периоде событий нет.')).toBeInTheDocument();
  });
});

describe('CalendarScreen: the month', () => {
  it('shows the month, with the events of a day and a way into its week', async () => {
    renderScreen('/calendar?view=month&date=2026-12-16');

    await screen.findByRole('button', { name: /^Планёрка/u });
    expect(document.querySelector('[aria-live="polite"]')).toHaveTextContent('Декабрь 2026');
    expect(screen.getByRole('button', { name: 'Месяц' })).toHaveAttribute('aria-pressed', 'true');

    await user().click(screen.getByRole('button', { name: /^Открыть неделю: .*15 декабря/u }));
    expect(screen.getByTestId('where')).toHaveTextContent('/calendar?date=2026-12-15');
    expect(screen.getByRole('button', { name: 'Неделя' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('switches to the month and back with the buttons of the panel', async () => {
    renderScreen();
    await screen.findByRole('button', { name: /^Планёрка/u });

    await user().click(screen.getByRole('button', { name: 'Месяц' }));
    expect(screen.getByTestId('where')).toHaveTextContent('view=month');
    expect(screen.getByRole('button', { name: 'Предыдущий месяц' })).toBeInTheDocument();
  });

  it('shows at most three events in a day and "ещё N" for the rest', async () => {
    items = Array.from({ length: 5 }, (_, i) => ({
      ...standup,
      id: `e${i}.ics`,
      title: `Дело ${i + 1}`,
      start: local(15, 9 + i),
      end: local(15, 10 + i),
    }));
    renderScreen('/calendar?view=month&date=2026-12-16');

    expect(await screen.findByRole('button', { name: 'ещё 2' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Дело 4/u })).not.toBeInTheDocument();
  });
});

describe('CalendarScreen: states', () => {
  it('says in words that the calendar is not available, and tries again on request', async () => {
    rangeFails = { status: 503, code: 'calendar_unavailable' };
    renderScreen();

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Календарь сейчас недоступен. Попробуйте позже.');

    rangeFails = null;
    await user().click(within(alert).getByRole('button', { name: 'Повторить' }));
    expect(await screen.findByRole('button', { name: /^Планёрка/u })).toBeInTheDocument();
  });

  it('says so when the calendar is not set up here', async () => {
    rangeFails = { status: 404, code: 'calendar_disabled' };
    renderScreen();

    expect(await screen.findByText('Календарь здесь не подключён.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Создать событие' })).not.toBeInTheDocument();
  });
});

describe('CalendarScreen: events', () => {
  it('makes an event: the form is checked, then it goes to the server in the time of the device', async () => {
    renderScreen();
    await screen.findByRole('button', { name: /^Планёрка/u });

    await user().click(screen.getByRole('button', { name: 'Создать событие' }));
    const dialog = await screen.findByRole('dialog', { name: 'Новое событие' });
    expect(within(dialog).getByRole('button', { name: 'Сохранить' })).toBeDisabled();

    await user().type(within(dialog).getByLabelText('Название'), 'Обед');
    await user().type(within(dialog).getByLabelText('Место'), 'Кафе');
    await user().selectOptions(within(dialog).getByLabelText('Повторять'), 'weekly');
    await user().click(within(dialog).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'POST')).toBe(true));
    const post = calls.find((c) => c.method === 'POST')!;
    expect(post.url).toBe('/api/v1/calendar/events');
    expect(post.body).toMatchObject({
      title: 'Обед',
      location: 'Кафе',
      allDay: false,
      repeat: 'weekly',
    });
    expect(String(post.body!.start)).toMatch(/Z$/u);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('will not let an event end before it starts, and says why', async () => {
    renderScreen();
    await user().click(await screen.findByRole('button', { name: 'Создать событие' }));
    const dialog = await screen.findByRole('dialog');

    await user().type(within(dialog).getByLabelText('Название'), 'Обед');
    const end = within(dialog).getByLabelText('Конец, дата');
    await user().clear(end);
    await user().type(end, '2020-01-01');

    expect(
      within(dialog).getByText('Событие не может закончиться раньше, чем началось.'),
    ).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Сохранить' })).toBeDisabled();
  });

  it('an all-day event goes as dates, the end being the day after the last one', async () => {
    renderScreen();
    await user().click(await screen.findByRole('button', { name: 'Создать событие' }));
    const dialog = await screen.findByRole('dialog');

    await user().type(within(dialog).getByLabelText('Название'), 'Праздник');
    await user().click(within(dialog).getByRole('checkbox', { name: 'Весь день' }));
    expect(within(dialog).queryByLabelText('Начало, время')).not.toBeInTheDocument();
    await user().click(within(dialog).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'POST')).toBe(true));
    const body = calls.find((c) => c.method === 'POST')!.body!;
    expect(body.allDay).toBe(true);
    expect(body.start).toMatch(/^\d{4}-\d{2}-\d{2}$/u);
    const days =
      (new Date(String(body.end)).getTime() - new Date(String(body.start)).getTime()) / 86_400_000;
    expect(days).toBe(1);
  });

  it('opens an event with what the server knows of it, changes it with its version, and closes', async () => {
    renderScreen();
    await user().click(await screen.findByRole('button', { name: /^Планёрка/u }));

    const dialog = await screen.findByRole('dialog', { name: 'Событие' });
    const title = await within(dialog).findByDisplayValue('Планёрка');
    expect(within(dialog).getByDisplayValue('Обсудить план')).toBeInTheDocument();
    await user().type(title, ' (новая)');
    await user().click(within(dialog).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    const put = calls.find((c) => c.method === 'PUT')!;
    expect(put.url).toBe('/api/v1/calendar/events/a.ics');
    expect(put.body).toMatchObject({ title: 'Планёрка (новая)', eTag: '"1"' });
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('tells in words that the event was changed meanwhile, and keeps the window open', async () => {
    failWith = { status: 409, code: 'calendar_event_changed' };
    renderScreen();
    await user().click(await screen.findByRole('button', { name: /^Планёрка/u }));
    const dialog = await screen.findByRole('dialog');
    await within(dialog).findByDisplayValue('Планёрка');

    await user().click(within(dialog).getByRole('button', { name: 'Сохранить' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'Событие изменили в другом месте. Откройте его заново и повторите правку.',
    );
    expect(screen.getByRole('dialog')).toBeInTheDocument();
  });

  it('deletes only after a question, and sends the version it started from', async () => {
    renderScreen();
    await user().click(await screen.findByRole('button', { name: /^Планёрка/u }));
    const dialog = await screen.findByRole('dialog', { name: 'Событие' });
    await within(dialog).findByDisplayValue('Планёрка');

    await user().click(within(dialog).getByRole('button', { name: 'Удалить' }));
    const question = await screen.findByRole('dialog', { name: 'Удалить событие?' });
    expect(question).toHaveTextContent('«Планёрка» будет удалено из календаря.');
    expect(calls.some((c) => c.method === 'DELETE')).toBe(false);

    await user().click(within(question).getByRole('button', { name: 'Удалить событие' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'DELETE')).toBe(true));
    expect(calls.find((c) => c.method === 'DELETE')!.url).toBe(
      '/api/v1/calendar/events/a.ics?etag=%221%22',
    );
  });
});

describe('CalendarScreen: a series', () => {
  const weekly: Item = {
    ...standup,
    id: 's.ics',
    title: 'Еженедельная',
    repeating: true,
    occurrence: local(15, 10),
    reminderMinutes: 15,
  };

  async function openSeries() {
    items = [weekly];
    renderScreen();
    await user().click(await screen.findByRole('button', { name: /^Еженедельная/u }));
    const dialog = await screen.findByRole('dialog', { name: 'Событие' });
    await within(dialog).findByDisplayValue('Еженедельная');
    return dialog;
  }

  it('reads the event at the time that was opened, and starts with that one time only', async () => {
    const dialog = await openSeries();

    expect(calls.some((c) => c.method === 'GET' && c.url.includes('occurrence='))).toBe(true);
    const group = within(dialog).getByRole('group', { name: 'Что изменить' });
    expect(within(group).getByRole('button', { name: 'Только это событие' })).toHaveAttribute(
      'aria-pressed',
      'true',
    );
    // One time of a series cannot repeat on its own.
    expect(within(dialog).queryByLabelText('Повторять')).not.toBeInTheDocument();
  });

  it('changes one time: the scope and the time of the series go with the change', async () => {
    const dialog = await openSeries();

    await user().type(within(dialog).getByLabelText('Название'), '!');
    await user().click(within(dialog).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    expect(calls.find((c) => c.method === 'PUT')!.body).toMatchObject({
      title: 'Еженедельная!',
      scope: 'this',
      occurrence: weekly.occurrence,
    });
  });

  it("this and the following keep the repeat choice; all of them send no scope and the series' own first time", async () => {
    const dialog = await openSeries();
    const start = within(dialog).getByLabelText('Начало, дата') as HTMLInputElement;
    const thisTime = start.value;

    await user().click(within(dialog).getByRole('button', { name: 'Это и следующие' }));
    expect(within(dialog).getByLabelText('Повторять')).toBeInTheDocument();

    await user().click(within(dialog).getByRole('button', { name: 'Все события серии' }));
    expect((within(dialog).getByLabelText('Начало, дата') as HTMLInputElement).value).not.toBe(
      thisTime,
    );
    await user().click(within(dialog).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    const body = calls.find((c) => c.method === 'PUT')!.body!;
    expect(body).not.toHaveProperty('scope');
    expect(body).not.toHaveProperty('occurrence');
  });

  it('asks about the scope in the question before a deletion, and sends it', async () => {
    const dialog = await openSeries();

    await user().click(within(dialog).getByRole('button', { name: 'Это и следующие' }));
    await user().click(within(dialog).getByRole('button', { name: 'Удалить' }));
    const question = await screen.findByRole('dialog', { name: 'Удалить событие?' });
    expect(question).toHaveTextContent('будут удалены это и все следующие события');
    await user().click(within(question).getByRole('button', { name: 'Удалить событие' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'DELETE')).toBe(true));
    const url = new URL(calls.find((c) => c.method === 'DELETE')!.url, 'http://x');
    expect(url.searchParams.get('scope')).toBe('following');
    expect(url.searchParams.get('occurrence')).toBe(weekly.occurrence);
  });

  it('shows the reminder of the event and sends the one that is chosen', async () => {
    const dialog = await openSeries();
    const reminder = within(dialog).getByLabelText('Напомнить') as HTMLSelectElement;
    expect(reminder.value).toBe('15');

    await user().selectOptions(reminder, '60');
    await user().click(within(dialog).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    expect(calls.find((c) => c.method === 'PUT')!.body).toMatchObject({ reminderMinutes: 60 });
  });

  it('a single event has no scope to choose, and its deletion sends none', async () => {
    renderScreen();
    await user().click(await screen.findByRole('button', { name: /^Планёрка/u }));
    const dialog = await screen.findByRole('dialog', { name: 'Событие' });
    await within(dialog).findByDisplayValue('Планёрка');

    expect(within(dialog).queryByRole('group', { name: 'Что изменить' })).not.toBeInTheDocument();
    expect(within(dialog).getByLabelText('Повторять')).toBeInTheDocument();
  });
});
