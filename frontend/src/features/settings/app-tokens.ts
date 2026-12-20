import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiPost, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type AppToken = components['schemas']['TokenDto'];
export type AppTokens = components['schemas']['TokensResponse'];
export type CreatedAppToken = components['schemas']['CreatedTokenResponse'];
export type WebhookSet = components['schemas']['WebhookSetResponse'];

export const APP_TOKENS_KEY = ['app-tokens'] as const;
const BASE = '/api/v1/tokens';

/** The keys for scripts and programs the user has made (never their secrets: those are shown once, when a key is made). */
export function useAppTokens(enabled = true) {
  return useQuery({
    enabled,
    queryKey: APP_TOKENS_KEY,
    queryFn: ({ signal }) => apiGet<AppTokens>(BASE, signal),
    retry: false,
  });
}

/** The calls that change them. The password is asked for again on the server before a key is made. */
export function useAppTokenActions() {
  const queryClient = useQueryClient();
  const refresh = () => queryClient.invalidateQueries({ queryKey: APP_TOKENS_KEY });
  return {
    create: useMutation({
      mutationFn: (body: {
        name: string;
        scope: string;
        expiresInDays: number;
        password: string;
      }) => apiPost<CreatedAppToken>(BASE, body),
      onSuccess: refresh,
    }),
    revoke: useMutation({
      mutationFn: (id: string) => apiRequest<void>('DELETE', `${BASE}/${id}`),
      onSuccess: refresh,
    }),
    setWebhook: useMutation({
      mutationFn: ({
        id,
        ...body
      }: {
        id: string;
        url: string;
        includeSender: boolean;
        includeSubject: boolean;
      }) => apiRequest<WebhookSet>('PUT', `${BASE}/${id}/webhook`, { body }),
      onSuccess: refresh,
    }),
    removeWebhook: useMutation({
      mutationFn: (id: string) => apiRequest<void>('DELETE', `${BASE}/${id}/webhook`),
      onSuccess: refresh,
    }),
  };
}
