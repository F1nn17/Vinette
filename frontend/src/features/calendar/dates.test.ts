import {
  addDays,
  addMonths,
  dateKey,
  layoutDay,
  monthGrid,
  parseDateKey,
  parseDateTime,
  rangeOf,
  readWire,
  shift,
  startOfWeek,
  touchesDay,
  weekDays,
  type Span,
} from './dates';

const at = (y: number, m: number, d: number, h = 0, min = 0) => new Date(y, m - 1, d, h, min);

describe('week and month grids', () => {
  it('a week starts on Monday, whatever day is asked for', () => {
    // 2026-12-20 is a Sunday: its week began on Monday the 14th.
    expect(dateKey(startOfWeek(at(2026, 12, 20)))).toBe('2026-12-14');
    expect(dateKey(startOfWeek(at(2026, 12, 14)))).toBe('2026-12-14');
    expect(weekDays(at(2026, 12, 17)).map((d) => d.getDate())).toEqual([
      14, 15, 16, 17, 18, 19, 20,
    ]);
  });

  it('a month view is six whole weeks that start on a Monday and hold the whole month', () => {
    const grid = monthGrid(at(2026, 12, 17));

    expect(grid).toHaveLength(42);
    expect(grid[0]!.getDay()).toBe(1);
    expect(dateKey(grid[0]!)).toBe('2026-11-30');
    expect(grid.some((d) => dateKey(d) === '2026-12-31')).toBe(true);
  });

  it('the range of a view is [from, to) of whole days, at most 62 days (the limit of the server)', () => {
    const week = rangeOf('week', at(2026, 12, 17));
    const month = rangeOf('month', at(2026, 12, 17));

    expect([dateKey(week.from), dateKey(week.to)]).toEqual(['2026-12-14', '2026-12-21']);
    expect([dateKey(month.from), dateKey(month.to)]).toEqual(['2026-11-30', '2027-01-11']);
    expect((month.to.getTime() - month.from.getTime()) / 86_400_000).toBeLessThanOrEqual(62);
  });

  it('days are added as calendar days: the clock hour stays the same, summer time or not', () => {
    for (const start of [at(2026, 3, 28, 10), at(2026, 10, 24, 10), at(2026, 11, 2, 10)]) {
      const next = addDays(start, 1);
      expect(next.getHours()).toBe(10);
      expect(next.getDate()).toBe(start.getDate() + 1);
    }
    expect(dateKey(addDays(at(2026, 10, 25), 1))).toBe('2026-10-26');
  });

  it('a month added to the 31st lands on the last day of a shorter month', () => {
    expect(dateKey(addMonths(at(2026, 1, 31), 1))).toBe('2026-02-28');
    expect(dateKey(addMonths(at(2026, 12, 15), 1))).toBe('2027-01-15');
    expect(dateKey(addMonths(at(2026, 1, 15), -1))).toBe('2025-12-15');
  });

  it('moves by a week or by a month', () => {
    expect(dateKey(shift('week', at(2026, 12, 17), 1))).toBe('2026-12-24');
    expect(dateKey(shift('month', at(2026, 12, 17), -1))).toBe('2026-11-17');
  });
});

describe('reading dates', () => {
  it('reads only real dates and times', () => {
    expect(dateKey(parseDateKey('2026-12-24')!)).toBe('2026-12-24');
    expect(parseDateKey('2026-02-30')).toBeNull();
    expect(parseDateKey('24.12.2026')).toBeNull();
    expect(parseDateKey(null)).toBeNull();
    expect(parseDateTime('2026-12-24', '10:30')!.getMinutes()).toBe(30);
    expect(parseDateTime('2026-12-24', '25:00')).toBeNull();
    expect(parseDateTime('2026-12-24', '')).toBeNull();
  });

  it('an all-day time of the server is a local midnight, a timed one a moment', () => {
    expect(readWire('2026-12-24', true).getHours()).toBe(0);
    expect(readWire('2026-12-24', true).getDate()).toBe(24);
    expect(readWire('2026-12-24T09:00:00Z', false).toISOString()).toBe('2026-12-24T09:00:00.000Z');
  });
});

describe('what touches a day', () => {
  const span = (start: Date, end: Date, allDay = false): Span => ({ start, end, allDay });

  it('an event that ends at midnight is not on the next day, one that crosses it is on both', () => {
    const late = span(at(2026, 12, 14, 22), at(2026, 12, 15, 0));
    const over = span(at(2026, 12, 14, 22), at(2026, 12, 15, 1));

    expect(touchesDay(late, at(2026, 12, 15))).toBe(false);
    expect(touchesDay(over, at(2026, 12, 15))).toBe(true);
    expect(touchesDay(over, at(2026, 12, 14))).toBe(true);
  });

  it('an all-day event covers its days, the exclusive end day not', () => {
    const holiday = span(at(2026, 12, 24), at(2026, 12, 26), true);

    expect(touchesDay(holiday, at(2026, 12, 25))).toBe(true);
    expect(touchesDay(holiday, at(2026, 12, 26))).toBe(false);
  });

  it('an event with no length is on its day', () => {
    const point = span(at(2026, 12, 14, 9), at(2026, 12, 14, 9));

    expect(touchesDay(point, at(2026, 12, 14))).toBe(true);
    expect(touchesDay(point, at(2026, 12, 15))).toBe(false);
  });
});

describe('placing events in a day', () => {
  const day = at(2026, 12, 14);
  const ev = (name: string, from: number, to: number) => ({
    name,
    start: at(2026, 12, 14, from),
    end: at(2026, 12, 14, to),
    allDay: false,
  });
  const place = (items: ReturnType<typeof ev>[]) =>
    Object.fromEntries(layoutDay(items, day).map(({ item, placed }) => [item.name, placed]));

  it('puts an event where it starts, as long as it lasts', () => {
    expect(place([ev('a', 9, 11)]).a).toEqual({ top: 540, height: 120, column: 0, columns: 1 });
  });

  it('gives events that overlap their own columns, and those that follow each other the whole width', () => {
    const placed = place([ev('a', 9, 11), ev('b', 10, 12), ev('c', 12, 13)]);

    expect([placed.a!.column, placed.a!.columns]).toEqual([0, 2]);
    expect([placed.b!.column, placed.b!.columns]).toEqual([1, 2]);
    expect([placed.c!.column, placed.c!.columns]).toEqual([0, 1]);
  });

  it('three at once take three columns; a free column is used again', () => {
    const placed = place([ev('a', 9, 12), ev('b', 9, 10), ev('c', 9, 10), ev('d', 10, 11)]);

    expect(placed.a!.columns).toBe(3);
    expect(placed.d!.column).toBe(1);
  });

  it('a very short event is drawn half an hour tall, so that it can be pressed', () => {
    expect(place([ev('a', 9, 9)]).a!.height).toBe(30);
  });

  it('cuts an event that crosses midnight at the day it is shown on', () => {
    const night = { start: at(2026, 12, 14, 23), end: at(2026, 12, 15, 2), allDay: false };

    expect(layoutDay([night], day)[0]!.placed).toMatchObject({ top: 1380, height: 60 });
    expect(layoutDay([night], at(2026, 12, 15))[0]!.placed).toMatchObject({ top: 0, height: 120 });
  });
});
