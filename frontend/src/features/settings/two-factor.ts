import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiPost } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type TwoFactorStatus = components['schemas']['TwoFactorStatusResponse'];
export type PasskeyInfo = components['schemas']['PasskeyInfo'];
export type AuthenticatorSetup = components['schemas']['AuthenticatorSetupResponse'];
export type PasskeyOptions = components['schemas']['PasskeyOptionsResponse'];
export type FactorEnabled = components['schemas']['FactorEnabledResponse'];

/** What was changed in the second step of sign-in (the reason the other sessions are offered to end). */
export type OtherSessionsReason =
  'authenticatorOn' | 'authenticatorOff' | 'passkeyAdded' | 'passkeyRemoved' | 'recoveryCodes';

export const TWO_FACTOR_KEY = ['two-factor'] as const;

const BASE = '/api/v1/auth/2fa';

/** What is set up for the second step of signing in: the authenticator app, the passkeys, the recovery codes left. */
export function useTwoFactor(enabled = true) {
  return useQuery({
    queryKey: TWO_FACTOR_KEY,
    queryFn: ({ signal }) => apiGet<TwoFactorStatus>(BASE, signal),
    enabled,
    retry: false,
  });
}

/** The calls that change it. Each one that takes `currentPassword` asks for the password again on the server. */
export function useTwoFactorActions() {
  const queryClient = useQueryClient();
  const setStatus = (status: TwoFactorStatus) => queryClient.setQueryData(TWO_FACTOR_KEY, status);

  return {
    beginAuthenticator: useMutation({
      mutationFn: (currentPassword: string) =>
        apiPost<AuthenticatorSetup>(`${BASE}/authenticator/begin`, { currentPassword }),
    }),
    enableAuthenticator: useMutation({
      mutationFn: (body: { ticket: string; code: string }) =>
        apiPost<FactorEnabled>(`${BASE}/authenticator`, body),
      onSuccess: (done) => setStatus(done.status),
    }),
    disableAuthenticator: useMutation({
      mutationFn: (currentPassword: string) =>
        apiPost<TwoFactorStatus>(`${BASE}/authenticator/remove`, { currentPassword }),
      onSuccess: setStatus,
    }),
    newRecoveryCodes: useMutation({
      mutationFn: (currentPassword: string) =>
        apiPost<{ recoveryCodes: string[] }>(`${BASE}/recovery-codes`, { currentPassword }),
      onSuccess: () => void queryClient.invalidateQueries({ queryKey: TWO_FACTOR_KEY }),
    }),
    beginPasskey: useMutation({
      mutationFn: (currentPassword: string) =>
        apiPost<PasskeyOptions>(`${BASE}/passkeys/options`, { currentPassword }),
    }),
    addPasskey: useMutation({
      mutationFn: (body: { ticket: string; name: string; response: unknown }) =>
        apiPost<FactorEnabled>(`${BASE}/passkeys`, body),
      onSuccess: (done) => setStatus(done.status),
    }),
    removePasskey: useMutation({
      mutationFn: ({ id, currentPassword }: { id: string; currentPassword: string }) =>
        apiPost<TwoFactorStatus>(`${BASE}/passkeys/${encodeURIComponent(id)}/remove`, {
          currentPassword,
        }),
      onSuccess: setStatus,
    }),
  };
}

/** The choice after a change of the second step: end the other sessions of the mailbox (the current one stays) or keep them; the server records it. */
export function useOtherSessions() {
  return useMutation({
    mutationFn: (body: { end: boolean; after: OtherSessionsReason }) =>
      apiPost<components['schemas']['OtherSessionsResponse']>('/api/v1/auth/other-sessions', body),
  });
}
