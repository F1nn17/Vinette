import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { apiGet, apiPost, apiRequest } from '@/shared/api/client';
import { getActiveAccount, setActiveAccount } from '@/shared/api/active-account';
import type { components } from '@/shared/api/schema';
import { ME_KEY } from '@/features/auth/session-context';

export type ConnectedAccount = components['schemas']['AccountDto'];
export type AccountsInfo = components['schemas']['AccountsResponse'];
export type ConnectAccountBody = components['schemas']['ConnectAccountBody'];

export const ACCOUNTS_KEY = ['accounts'] as const;

export const fetchAccounts = (signal?: AbortSignal) =>
  apiGet<AccountsInfo>('/api/v1/accounts', signal);

/** The mailboxes connected to this session and the servers a new one can be added from (`GET /api/v1/accounts`). */
export function useAccounts(enabled: boolean) {
  return useQuery({
    queryKey: ACCOUNTS_KEY,
    enabled,
    queryFn: ({ signal }) => fetchAccounts(signal),
    staleTime: 60_000,
    retry: false,
  });
}

/** What is kept for the user himself, not for the mailbox that is shown: the same whichever mailbox is open. */
const isMailboxQuery = (key: readonly unknown[]) =>
  key[0] !== ME_KEY[0] && key[0] !== ACCOUNTS_KEY[0];

/**
 * Shows another mailbox (`null`: the one the user signed in with). Everything cached for the one that was shown goes: its
 * folders, messages and settings must never be seen under the name of the other.
 */
export async function switchAccount(
  queryClient: QueryClient,
  handle: string | null,
): Promise<void> {
  if (getActiveAccount() === handle) return;
  await queryClient.cancelQueries({ predicate: (query) => isMailboxQuery(query.queryKey) });
  setActiveAccount(handle);
  queryClient.removeQueries({ predicate: (query) => isMailboxQuery(query.queryKey) });
}

/** Connects a mailbox of one of the servers the administrator allows. */
export function useConnectAccount() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (body: ConnectAccountBody) => apiPost<ConnectedAccount>('/api/v1/accounts', body),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ACCOUNTS_KEY }),
  });
}

/** Disconnects a mailbox: its password is forgotten at once. When it was the one shown, the screen goes back to the main one. */
export function useDisconnectAccount() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (handle: string) =>
      apiRequest<void>('DELETE', `/api/v1/accounts/${encodeURIComponent(handle)}`),
    onSuccess: async (_, handle) => {
      if (getActiveAccount() === handle) await switchAccount(queryClient, null);
      await queryClient.invalidateQueries({ queryKey: ACCOUNTS_KEY });
    },
  });
}
