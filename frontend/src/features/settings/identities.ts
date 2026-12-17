import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';
import { SETTINGS_KEY, useSettings, type Settings } from './api';

export type Identity = components['schemas']['IdentityDto'];
export type IdentityInput = components['schemas']['IdentityInput'];

/** The addresses the user may send from besides the mailbox itself (they live among the settings, VIN-209). */
export function useIdentities(): Identity[] {
  return useSettings().data?.identities ?? [];
}

/** Saves the whole list of addresses «From». The server refuses an address on a domain the user may not send from. */
export function useSaveIdentities() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (identities: IdentityInput[]) =>
      apiRequest<Settings>('PATCH', '/api/v1/settings', {
        body: { density: null, language: null, labelColors: null, identities },
      }),
    onSuccess: (saved) => queryClient.setQueryData(SETTINGS_KEY, saved),
  });
}
