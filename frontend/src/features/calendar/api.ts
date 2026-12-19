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

/** One event with everything the form needs (`GET /calendar/events/{id}`); not asked for while `id` is null. */
export function useCalendarEvent(id: string | null) {
  return useQuery({
    queryKey: [...CALENDAR_KEY, 'event', id],
    queryFn: ({ signal }) =>
      apiGet<CalendarEvent>(
        `/api/v1/calendar/events/${encodeURIComponent(id!)}?timeZone=${encodeURIComponent(deviceTimeZone())}`,
        signal,
      ),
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

/** Deletes an event; the version it started from is sent so that one changed meanwhile is not deleted unseen. */
export function useDeleteEvent() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, etag }: { id: string; etag: string | null }) =>
      apiRequest<void>(
        'DELETE',
        `/api/v1/calendar/events/${encodeURIComponent(id)}${etag ? `?etag=${encodeURIComponent(etag)}` : ''}`,
      ),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: CALENDAR_KEY }),
  });
}
