import type { TFunction } from 'i18next';
import { type CalendarView, weekDays } from './dates';
import type { Occurrence } from './occurrences';

const cache = new Map<string, Intl.DateTimeFormat>();

function formatter(language: string, options: Intl.DateTimeFormatOptions): Intl.DateTimeFormat {
  const key = language + JSON.stringify(options);
  let known = cache.get(key);
  if (!known) {
    known = new Intl.DateTimeFormat(language, options);
    cache.set(key, known);
  }
  return known;
}

export const formatTime = (date: Date, language: string) =>
  formatter(language, { hour: '2-digit', minute: '2-digit' }).format(date);

/** The day and the time of a moment (the day only for a whole-day event): what a reminder says about when the event is. */
export const formatDateTime = (date: Date, language: string, allDay = false) =>
  formatter(
    language,
    allDay ? { dateStyle: 'full' } : { dateStyle: 'full', timeStyle: 'short' },
  ).format(date);

export const formatLongDay = (date: Date, language: string) =>
  formatter(language, { weekday: 'long', day: 'numeric', month: 'long' }).format(date);

export const formatShortDay = (date: Date, language: string) =>
  formatter(language, { day: 'numeric', month: 'long' }).format(date);

export const weekdayName = (date: Date, language: string) =>
  formatter(language, { weekday: 'short' }).format(date);

const upper = (text: string) => text.charAt(0).toLocaleUpperCase() + text.slice(1);

/** The name of the period on the panel: «14 – 20 декабря 2026 г.» for a week, «Декабрь 2026 г.» for a month. */
export function periodTitle(view: CalendarView, date: Date, language: string): string {
  if (view === 'month') {
    return upper(formatter(language, { month: 'long', year: 'numeric' }).format(date));
  }
  const days = weekDays(date);
  const first = days[0]!;
  const last = days[6]!;
  const end = formatter(language, { day: 'numeric', month: 'long', year: 'numeric' }).format(last);
  const start =
    first.getMonth() === last.getMonth() && first.getFullYear() === last.getFullYear()
      ? String(first.getDate())
      : first.getFullYear() === last.getFullYear()
        ? formatShortDay(first, language)
        : formatter(language, { day: 'numeric', month: 'long', year: 'numeric' }).format(first);
  return `${start} – ${end}`;
}

/** «10:00 – 11:00» (a span with no length: «10:00»); «весь день» for an all-day one. */
export function timeLabel(o: Occurrence, language: string, t: TFunction): string {
  if (o.allDay) return t('calendar.allDay');
  const start = formatTime(o.start, language);
  return o.end.getTime() > o.start.getTime() ? `${start} – ${formatTime(o.end, language)}` : start;
}

/** The accessible name of an event: it starts with the visible title (WCAG 2.5.3). */
export function eventName(o: Occurrence, language: string, t: TFunction): string {
  const title = o.item.title || t('calendar.noTitle');
  if (o.allDay) return t('calendar.eventAllDay', { title });
  const time = timeLabel(o, language, t);
  return o.item.location
    ? t('calendar.eventAtPlace', { title, time, place: o.item.location })
    : t('calendar.eventAt', { title, time });
}
