import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type OwnSession = components['schemas']['OwnSession'];

const KEY = ['own-sessions'] as const;
const BASE = '/api/v1/auth/sessions';

/** Where the mailbox is signed in now (VIN-331). */
export function useOwnSessions() {
  return useQuery({
    queryKey: KEY,
    queryFn: ({ signal }) => apiGet<components['schemas']['OwnSessionsResponse']>(BASE, signal),
  });
}

/** Ends the sign-in of another device; the list is read again whatever the answer (it may have ended by itself). */
export function useEndSession() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => apiRequest<void>('DELETE', `${BASE}/${encodeURIComponent(id)}`),
    onSettled: () => queryClient.invalidateQueries({ queryKey: KEY }),
  });
}
