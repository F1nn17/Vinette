import { createContext, useContext } from 'react';

/** What an event of one calendar looks like: the colours come from the design tokens, never from the server. */
export interface CalendarLook {
  /** The block or chip of an event: the border and the background. */
  event: string;
  /** The dot that names the calendar in the list of calendars. */
  dot: string;
}

const PALETTE: CalendarLook[] = [
  { event: 'bg-accent-soft border-accent', dot: 'bg-accent' },
  { event: 'bg-label-work-bg border-label-work-dot', dot: 'bg-label-work-dot' },
  { event: 'bg-label-bills-bg border-label-bills-dot', dot: 'bg-label-bills-dot' },
  { event: 'bg-label-personal-bg border-label-personal-dot', dot: 'bg-label-personal-dot' },
];

/** The look of the calendar at this place of the list (the first is the accent colour; the others take the label colours in turn). */
export function lookOfIndex(index: number): CalendarLook {
  return PALETTE[Math.max(0, index) % PALETTE.length]!;
}

/** The looks of the calendars by their ids. */
export type CalendarLooks = ReadonlyMap<string, CalendarLook>;

export function looksOf(ids: readonly string[]): CalendarLooks {
  return new Map(ids.map((id, index) => [id, lookOfIndex(index)]));
}

const Looks = createContext<CalendarLooks>(new Map());

export const CalendarLooksProvider = Looks.Provider;

/** The look of an event's calendar; the first look when the calendar is not known (a single calendar, or the list has not come yet). */
export function useCalendarLook(calendar: string): CalendarLook {
  return useContext(Looks).get(calendar) ?? lookOfIndex(0);
}
