// Date arithmetic of the calendar, in the time zone of the device (the user's own). Only `Date` and `Intl` are used. Days are added with
// `setDate`, never by adding 24 hours, so that a day with a change of summer time stays one calendar day.

export type CalendarView = 'week' | 'month';

export const HOUR_PX = 48;

export function startOfDay(date: Date): Date {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate());
}

export function addDays(date: Date, days: number): Date {
  const next = new Date(date);
  next.setDate(next.getDate() + days);
  return next;
}

export function addMonths(date: Date, months: number): Date {
  // The 31st plus a month is the last day of the shorter month, not the beginning of the next one.
  const first = new Date(date.getFullYear(), date.getMonth() + months, 1);
  const last = new Date(first.getFullYear(), first.getMonth() + 1, 0).getDate();
  return new Date(first.getFullYear(), first.getMonth(), Math.min(date.getDate(), last));
}

/** The Monday of the week the date is in. */
export function startOfWeek(date: Date): Date {
  const day = startOfDay(date);
  return addDays(day, -((day.getDay() + 6) % 7));
}

export function isSameDay(a: Date, b: Date): boolean {
  return (
    a.getFullYear() === b.getFullYear() &&
    a.getMonth() === b.getMonth() &&
    a.getDate() === b.getDate()
  );
}

const pad = (n: number) => String(n).padStart(2, '0');

/** `2026-12-24` in the local calendar: what the address, the date fields and all-day events use. */
export function dateKey(date: Date): string {
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** The local midnight of `2026-12-24`; null if the text is not a real date. */
export function parseDateKey(text: string | null | undefined): Date | null {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(text ?? '');
  if (!match) return null;
  const [year, month, day] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const date = new Date(year, month - 1, day);
  return date.getFullYear() === year && date.getMonth() === month - 1 && date.getDate() === day
    ? date
    : null;
}

/** `10:30` of a time. */
export function timeKey(date: Date): string {
  return `${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/** The local time made of a date field and a time field; null if either is not valid. */
export function parseDateTime(dateText: string, timeText: string): Date | null {
  const day = parseDateKey(dateText);
  const time = /^(\d{2}):(\d{2})$/.exec(timeText);
  if (!day || !time || Number(time[1]) > 23 || Number(time[2]) > 59) return null;
  return new Date(
    day.getFullYear(),
    day.getMonth(),
    day.getDate(),
    Number(time[1]),
    Number(time[2]),
  );
}

export const weekDays = (date: Date): Date[] => {
  const first = startOfWeek(date);
  return Array.from({ length: 7 }, (_, i) => addDays(first, i));
};

/** The six weeks of a month view: from the Monday on or before the 1st. */
export function monthGrid(date: Date): Date[] {
  const first = startOfWeek(new Date(date.getFullYear(), date.getMonth(), 1));
  return Array.from({ length: 42 }, (_, i) => addDays(first, i));
}

/** The range of days a view shows, as `[from, to)`: the local midnights. */
export function rangeOf(view: CalendarView, date: Date): { from: Date; to: Date } {
  if (view === 'week') {
    const from = startOfWeek(date);
    return { from, to: addDays(from, 7) };
  }
  const grid = monthGrid(date);
  return { from: grid[0]!, to: addDays(grid[41]!, 1) };
}

export function shift(view: CalendarView, date: Date, direction: 1 | -1): Date {
  return view === 'week' ? addDays(date, 7 * direction) : addMonths(date, direction);
}

/** A time of an event as the server sends it: a date for an all-day event (local midnight), a moment otherwise. */
export function readWire(text: string, allDay: boolean): Date {
  return allDay ? (parseDateKey(text) ?? new Date(NaN)) : new Date(text);
}

export interface Span {
  start: Date;
  /** Exclusive. */
  end: Date;
  allDay: boolean;
}

/** Whether the span touches the day (a span with no length counts at its moment). */
export function touchesDay(span: Span, day: Date): boolean {
  const from = startOfDay(day);
  const to = addDays(from, 1);
  return span.start.getTime() === span.end.getTime()
    ? span.start >= from && span.start < to
    : span.start < to && span.end > from;
}

export interface Placed {
  /** Minutes from the top of the day, 0 to 1440. */
  top: number;
  /** Length in minutes, at least `MIN_MINUTES`, cut at the end of the day. */
  height: number;
  /** Which of `columns` side-by-side columns it is in. */
  column: number;
  columns: number;
}

/** The shortest block drawn, in minutes, so that an event with no length can be pressed. */
export const MIN_MINUTES = 30;

/**
 * Places the timed spans of one day: where each starts and how long it is, and, for those that overlap in time, which column each takes of how many
 * (a group of overlapping spans shares the width; spans that only follow each other do not).
 */
export function layoutDay<T extends Span>(items: T[], day: Date): { item: T; placed: Placed }[] {
  const from = startOfDay(day);
  const to = addDays(from, 1);
  const minutes = (d: Date) => Math.round((d.getTime() - from.getTime()) / 60_000);
  const boxes = items
    .map((item) => {
      const top = Math.max(0, minutes(item.start < from ? from : item.start));
      const end = Math.min(1440, minutes(item.end > to ? to : item.end));
      return { item, top, bottom: Math.max(top + MIN_MINUTES, end) };
    })
    .sort((a, b) => a.top - b.top || b.bottom - a.bottom);

  const result: { item: T; placed: Placed }[] = [];
  let group: { item: T; top: number; bottom: number; column: number }[] = [];
  let groupEnd = -1;
  const flush = () => {
    const columns = Math.max(1, ...group.map((g) => g.column + 1));
    for (const g of group) {
      result.push({
        item: g.item,
        placed: { top: g.top, height: Math.min(1440, g.bottom) - g.top, column: g.column, columns },
      });
    }
    group = [];
  };
  for (const box of boxes) {
    if (box.top >= groupEnd && group.length > 0) flush();
    const taken = new Set(group.filter((g) => g.bottom > box.top).map((g) => g.column));
    let column = 0;
    while (taken.has(column)) column++;
    group.push({ ...box, column });
    groupEnd = Math.max(groupEnd, box.bottom);
  }
  flush();
  return result;
}

/** The local time zone of the device, as the server wants it (an IANA name). */
export function deviceTimeZone(): string {
  return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
}
