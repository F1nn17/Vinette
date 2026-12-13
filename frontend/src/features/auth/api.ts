import { ApiError, apiGet, apiPost } from '@/shared/api/client';
import type { AuthConfig } from '@/shared/lib/branding';
import type { components } from '@/shared/api/schema';

export type Me = components['schemas']['MeResponse'];
export type LoginBody = components['schemas']['LoginRequestBody'];

/** Where the browser goes to sign in through the organization (the backend sends it on to the identity provider). */
export const SSO_START_URL = '/api/v1/auth/oidc/start';

/** How people sign in here: with the mailbox password, or through the organization. */
export const fetchAuthConfig = (signal?: AbortSignal) =>
  apiGet<AuthConfig>('/api/v1/auth/config', signal);

/** The signed-in mailbox, or null when there is no (valid) session. */
export async function fetchMe(signal?: AbortSignal): Promise<Me | null> {
  try {
    return await apiGet<Me>('/api/v1/me', signal);
  } catch (error) {
    if (error instanceof ApiError && error.status === 401) return null;
    throw error;
  }
}

export const login = (body: LoginBody) => apiPost<Me>('/api/v1/auth/login', body);

export type LogoutResult = components['schemas']['LogoutResponse'] | undefined;

/** Ends the session; when the organization's sign-in ends too, the answer says where to send the browser next. */
export const logout = () => apiPost<LogoutResult>('/api/v1/auth/logout');

/** Ends every session of the mailbox, on all devices (VIN-147). */
export const logoutEverywhere = () => apiPost<void>('/api/v1/auth/logout-all');
