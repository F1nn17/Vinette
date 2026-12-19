import type { components } from '@/shared/api/schema';

type Invitation = components['schemas']['InvitationDto'];

/** A date of the wire (`2026-12-24`) as a day in the reader's own calendar; a time zone must not move it. */
function dayOf(date: string): Date {
  const [year, month, day] = date.split('-').map(Number);
  return new Date(year ?? 1970, (month ?? 1) - 1, day ?? 1);
}

/**
 * When a meeting is, for the reader: times in the reader's own time zone (or `timeZone`, for tests), a whole-day event as dates (its end on the wire is the day
 * after the last one). Same day: "Tue, 20 Oct, 10:00 – 11:00"; several days: both ends in full.
 */
export function formatMeeting(
  meeting: Pick<Invitation, 'start' | 'end' | 'allDay'>,
  locale: string,
  timeZone?: string,
): string {
  if (meeting.allDay) {
    const first = dayOf(meeting.start);
    const last = dayOf(meeting.end);
    last.setDate(last.getDate() - 1);
    const long = new Intl.DateTimeFormat(locale, {
      weekday: 'short',
      day: 'numeric',
      month: 'long',
    });
    if (last <= first) return long.format(first);
    const short = new Intl.DateTimeFormat(locale, { day: 'numeric', month: 'long' });
    return `${short.format(first)} – ${short.format(last)}`;
  }
  const start = new Date(meeting.start);
  const end = new Date(meeting.end);
  const day = new Intl.DateTimeFormat(locale, {
    weekday: 'short',
    day: 'numeric',
    month: 'long',
    timeZone,
  });
  const time = new Intl.DateTimeFormat(locale, { hour: '2-digit', minute: '2-digit', timeZone });
  if (Number.isNaN(start.getTime())) return '';
  if (Number.isNaN(end.getTime()) || end.getTime() === start.getTime()) {
    return `${day.format(start)}, ${time.format(start)}`;
  }
  const sameDay = day.format(start) === day.format(end);
  return sameDay
    ? `${day.format(start)}, ${time.format(start)} – ${time.format(end)}`
    : `${day.format(start)}, ${time.format(start)} – ${day.format(end)}, ${time.format(end)}`;
}
