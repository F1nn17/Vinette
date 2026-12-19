import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';
import { deviceTimeZone } from './dates';

export type CalendarItem = components['schemas']['CalendarItemDto'];
export type CalendarEvent = components['schemas']['CalendarEventDto'];
export type CalendarEventBody = components['schemas']['CalendarEventBody'];
export type CalendarRange = components['schemas']['CalendarRangeResponse'];
export type CalendarInfo = components['schemas']['CalendarInfoDto'];
export type CalendarGuest = components['schemas']['CalendarGuestDto'];

export const CALENDAR_KEY = ['calendar'] as const;

/** The calendars of the user (`GET /calendar/calendars`), in the order the server gives them; the first takes new events unless another is chosen. */
export function useCalendars() {
  return useQuery({
    queryKey: [...CALENDAR_KEY, 'calendars'],
    queryFn: ({ signal }) =>
      apiGet<{ items: CalendarInfo[] }>('/api/v1/calendar/calendars', signal),
    select: (data) => data.items,
    retry: false,
    staleTime: 5 * 60_000,
  });
}

/**
 * The times events happen in `[from, to)` (`GET /calendar/events`), earliest first. The previous period stays on screen while the next one is read.
 * `calendars` names the calendars to read; null reads all of them, and an empty list (all turned off) reads none. `ready` false waits (the list of calendars
 * that tells which are on has not come yet).
 */
export function useCalendarRange(
  from: Date,
  to: Date,
  calendars: string[] | null = null,
  ready = true,
) {
  const f = from.toISOString();
  const t = to.toISOString();
  const named = calendars === null ? null : calendars.join(',');
  return useQuery({
    queryKey: [...CALENDAR_KEY, 'range', f, t, named],
    queryFn: ({ signal }) => {
      const params = new URLSearchParams({ from: f, to: t, timeZone: deviceTimeZone() });
      if (named !== null) params.set('calendars', named);
      return apiGet<CalendarRange>(`/api/v1/calendar/events?${params.toString()}`, signal);
    },
    enabled: ready && (calendars === null || calendars.length > 0),
    placeholderData: keepPreviousData,
    retry: false,
    staleTime: 30_000,
  });
}

/**
 * One event with everything the form needs (`GET /calendar/events/{id}`); not asked for while `id` is null. With `occurrence` (the time of a series, as
 * the item of the range names it) the event as it is at that time: its start and end are those of that time, or the changed occurrence's.
 */
export function useCalendarEvent(id: string | null, occurrence: string | null = null) {
  return useQuery({
    queryKey: [...CALENDAR_KEY, 'event', id, occurrence],
    queryFn: ({ signal }) => {
      const params = new URLSearchParams({ timeZone: deviceTimeZone() });
      if (occurrence) params.set('occurrence', occurrence);
      return apiGet<CalendarEvent>(
        `/api/v1/calendar/events/${encodeURIComponent(id!)}?${params.toString()}`,
        signal,
      );
    },
    enabled: id !== null,
    retry: false,
    gcTime: 0,
  });
}

/** Makes an event (no id) or changes one (its id, with the `eTag` in the body). */
export function useSaveEvent() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, body }: { id: string | null; body: CalendarEventBody }) =>
      id === null
        ? apiRequest<CalendarEvent>('POST', '/api/v1/calendar/events', { body })
        : apiRequest<CalendarEvent>('PUT', `/api/v1/calendar/events/${encodeURIComponent(id)}`, {
            body,
          }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: CALENDAR_KEY }),
  });
}

/** How far a change of an event that repeats reaches: one time, that time and the later ones, or the whole series. */
export type Scope = 'this' | 'following' | 'all';

/**
 * Deletes an event; the version it started from is sent so that one changed meanwhile is not deleted unseen. For a series, `scope` and the `occurrence` it
 * starts at (a time the range named) leave out one time or end the series there.
 */
export function useDeleteEvent() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({
      id,
      etag,
      scope = 'all',
      occurrence = null,
      notify = false,
    }: {
      id: string;
      etag: string | null;
      scope?: Scope;
      occurrence?: string | null;
      /** Tell the guests that the meeting is called off. */
      notify?: boolean;
    }) => {
      const params = new URLSearchParams();
      if (etag) params.set('etag', etag);
      if (notify) params.set('notify', 'true');
      if (scope !== 'all' && occurrence) {
        params.set('scope', scope);
        params.set('occurrence', occurrence);
        params.set('timeZone', deviceTimeZone());
      }
      const query = params.toString();
      return apiRequest<void>(
        'DELETE',
        `/api/v1/calendar/events/${encodeURIComponent(id)}${query ? `?${query}` : ''}`,
      );
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: CALENDAR_KEY }),
  });
}
