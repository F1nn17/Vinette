import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest, type ApiError } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type Filters = components['schemas']['FiltersResponse'];
export type FilterRule = components['schemas']['FilterRuleDto'];
export type FilterCondition = components['schemas']['FilterConditionDto'];
export type FilterAction = components['schemas']['FilterActionDto'];
export type Vacation = components['schemas']['VacationDto'];
export type Forwarding = components['schemas']['ForwardingDto'];

export const FILTERS_KEY = ['filters'] as const;

export const FIELDS = ['from', 'to', 'subject', 'header'] as const;
export const OPERATORS = [
  'contains',
  'notContains',
  'is',
  'notIs',
  'startsWith',
  'endsWith',
] as const;
export const ACTIONS = ['moveTo', 'markRead', 'flag', 'forwardCopy', 'reject', 'discard'] as const;

/** What the mailbox has: the rules, the automatic answer, the forwarding (`GET /filters`). */
export function useFilters(enabled = true) {
  return useQuery({
    enabled,
    queryKey: FILTERS_KEY,
    queryFn: ({ signal }) => apiGet<Filters>('/api/v1/filters', signal),
    retry: false,
  });
}

/** A `PUT` of one part; the answer is the whole, which replaces what is kept. */
function useSavePart<TBody>(path: string) {
  const queryClient = useQueryClient();
  return useMutation<Filters, ApiError, TBody>({
    mutationFn: (body) => apiRequest<Filters>('PUT', `/api/v1/filters/${path}`, { body }),
    onSuccess: (filters) => queryClient.setQueryData(FILTERS_KEY, filters),
  });
}

/** `currentPassword` is asked for when the rules send mail on to an address that is new (the server asks for it too). */
export const useSaveRules = () =>
  useSavePart<{ rules: FilterRule[]; currentPassword?: string }>('rules');
export const useSaveVacation = () => useSavePart<Vacation>('vacation');
export const useSaveForwarding = () =>
  useSavePart<{
    enabled: boolean;
    address: string;
    keepCopy: boolean;
    confirmed: boolean;
    currentPassword?: string;
  }>('forwarding');

/** A date field (`2026-12-20`, as the browser's date input gives it) as the instant its day begins in the user's time zone. */
export function startOfDay(date: string): string | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
  return m ? new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3])).toISOString() : null;
}

/** The instant the day after `date` begins (the end of a period that includes its last day). */
export function startOfNextDay(date: string): string | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
  return m ? new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]) + 1).toISOString() : null;
}

const pad = (n: number) => String(n).padStart(2, '0');
const toDateField = (d: Date) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;

/** The day an instant is in (the user's time zone), for a date field. */
export function dayOf(instant: string | null | undefined): string {
  return instant ? toDateField(new Date(instant)) : '';
}

/** The last day of a period that ends at `instant` (the start of the day after it). */
export function lastDayOf(instant: string | null | undefined): string {
  return instant ? toDateField(new Date(new Date(instant).getTime() - 1)) : '';
}
