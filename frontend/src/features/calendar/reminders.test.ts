import type { CalendarItem } from './api';
import { dueReminders, readShown, rememberShown, reminderKey } from './reminders';

const item = (over: Partial<CalendarItem>): CalendarItem =>
  ({
    id: 'a.ics',
    eTag: '"1"',
    title: 'Планёрка',
    location: '',
    start: new Date(2026, 11, 16, 14, 0).toISOString(),
    end: new Date(2026, 11, 16, 15, 0).toISOString(),
    allDay: false,
    repeating: false,
    tentative: false,
    reminderMinutes: 15,
    ...over,
  }) as CalendarItem;

const at = (hour: number, minute = 0) => new Date(2026, 11, 16, hour, minute);

describe('dueReminders', () => {
  it('is due from the moment of the reminder until the event starts', () => {
    const items = [item({})];

    expect(dueReminders(items, at(13, 44), new Set())).toHaveLength(0);
    expect(dueReminders(items, at(13, 45), new Set())).toHaveLength(1);
    expect(dueReminders(items, at(13, 59), new Set())).toHaveLength(1);
    expect(dueReminders(items, at(14, 0), new Set())).toHaveLength(0); // it has begun
  });

  it('a reminder at the start is due at the start only for that moment: never, once the event has begun', () => {
    expect(dueReminders([item({ reminderMinutes: 0 })], at(14, 0), new Set())).toHaveLength(0);
    expect(dueReminders([item({ reminderMinutes: 0 })], at(13, 59), new Set())).toHaveLength(0);
  });

  it('is not due twice, and an event without a reminder is never due', () => {
    const first = item({});

    expect(dueReminders([first], at(13, 50), new Set([reminderKey(first)]))).toHaveLength(0);
    expect(dueReminders([item({ reminderMinutes: null })], at(13, 50), new Set())).toHaveLength(0);
    expect(
      dueReminders([item({ reminderMinutes: undefined })], at(13, 50), new Set()),
    ).toHaveLength(0);
  });

  it('keeps one time of a series apart from the next', () => {
    const today = item({ repeating: true });
    const tomorrow = item({
      repeating: true,
      start: new Date(2026, 11, 17, 14, 0).toISOString(),
      end: new Date(2026, 11, 17, 15, 0).toISOString(),
    });

    const due = dueReminders([today, tomorrow], at(13, 50), new Set([reminderKey(today)]));

    expect(due).toHaveLength(0);
    expect(
      dueReminders(
        [today, tomorrow],
        new Date(2026, 11, 17, 13, 50),
        new Set([reminderKey(today)]),
      ),
    ).toHaveLength(1);
  });

  it('a whole-day event is reminded before its midnight, a late one still while it has not begun', () => {
    const holiday = item({
      allDay: true,
      start: '2026-12-17',
      end: '2026-12-18',
      reminderMinutes: 1440,
    });

    expect(dueReminders([holiday], new Date(2026, 11, 15, 23, 59), new Set())).toHaveLength(0);
    expect(dueReminders([holiday], new Date(2026, 11, 16, 0, 0), new Set())).toHaveLength(1);
    expect(dueReminders([holiday], new Date(2026, 11, 16, 23, 0), new Set())).toHaveLength(1);
    expect(dueReminders([holiday], new Date(2026, 11, 17, 0, 0), new Set())).toHaveLength(0);
  });

  it('returns the nearest event first', () => {
    const later = item({
      id: 'b.ics',
      title: 'Позже',
      start: new Date(2026, 11, 16, 14, 10).toISOString(),
      reminderMinutes: 30,
    });

    expect(dueReminders([later, item({})], at(13, 50), new Set()).map((d) => d.title)).toEqual([
      'Планёрка',
      'Позже',
    ]);
  });
});

describe('what has been shown', () => {
  beforeEach(() => localStorage.clear());

  it('survives a reload, and entries of events that began a day ago are forgotten', () => {
    const now = at(12);
    const shown = new Map([
      ['now|x', at(14).getTime()],
      ['old|x', now.getTime() - 2 * 86_400_000],
    ]);

    rememberShown(shown);

    expect([...readShown(now).keys()]).toEqual(['now|x']);
  });

  it('is empty where the storage holds rubbish', () => {
    localStorage.setItem('vinette.calendar.reminded', '{rubbish');

    expect(readShown(at(12)).size).toBe(0);
  });
});
