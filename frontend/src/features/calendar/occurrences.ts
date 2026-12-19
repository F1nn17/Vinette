import type { CalendarItem } from './api';
import { readWire, touchesDay, type Span } from './dates';

/** One time of an event on the screen: the item the server sent with its times as local dates. */
export interface Occurrence extends Span {
  key: string;
  item: CalendarItem;
}

export function toOccurrences(items: CalendarItem[]): Occurrence[] {
  return items
    .map((item) => ({
      key: `${item.id}|${item.start}`,
      item,
      start: readWire(item.start, item.allDay),
      end: readWire(item.end, item.allDay),
      allDay: item.allDay,
    }))
    .filter((o) => !Number.isNaN(o.start.getTime()) && !Number.isNaN(o.end.getTime()));
}

/** The occurrences that touch a day, all-day ones first, then by start. */
export function onDay(all: Occurrence[], day: Date): Occurrence[] {
  return all
    .filter((o) => touchesDay(o, day))
    .sort((a, b) => Number(b.allDay) - Number(a.allDay) || a.start.getTime() - b.start.getTime());
}
