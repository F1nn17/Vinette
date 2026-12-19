import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';
import { deviceTimeZone } from './dates';

export type CalendarItem = components['schemas']['CalendarItemDto'];
export type CalendarEvent = components['schemas']['CalendarEventDto'];
export type CalendarEventBody = components['schemas']['CalendarEventBody'];
export type CalendarRange = components['schemas']['CalendarRangeResponse'];

export const CALENDAR_KEY = ['calendar'] as const;

/** The times events happen in `[from, to)` (`GET /calendar/events`), earliest first. The previous period stays on screen while the next one is read. */
export function useCalendarRange(from: Date, to: Date) {
  const f = from.toISOString();
  const t = to.toISOString();
  return useQuery({
    queryKey: [...CALENDAR_KEY, 'range', f, t],
    queryFn: ({ signal }) => {
      const params = new URLSearchParams({ from: f, to: t, timeZone: deviceTimeZone() });
      return apiGet<CalendarRange>(`/api/v1/calendar/events?${params.toString()}`, signal);
    },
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
    }: {
      id: string;
      etag: string | null;
      scope?: Scope;
      occurrence?: string | null;
    }) => {
      const params = new URLSearchParams();
      if (etag) params.set('etag', etag);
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
