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

/** The answer to signing in: the mailbox, or `secondFactorRequired` when the password was right and a second step comes next. */
export type LoginResult = components['schemas']['LoginResponse'];

export const login = (body: LoginBody) => apiPost<LoginResult>('/api/v1/auth/login', body);

/** The second step of signing in with a code of the authenticator app, or a recovery code. */
export const verifySecondFactorCode = (code: string) =>
  apiPost<LoginResult>('/api/v1/auth/2fa/verify', { code });

/** The options the browser signs in with a passkey by, and the ticket that goes back with its answer. */
export const fetchPasskeySignInOptions = () =>
  apiPost<components['schemas']['PasskeyOptionsResponse']>('/api/v1/auth/2fa/passkey/options');

export const verifySecondFactorPasskey = (ticket: string, response: unknown) =>
  apiPost<LoginResult>('/api/v1/auth/2fa/passkey/verify', { ticket, response });

export type LogoutResult = components['schemas']['LogoutResponse'] | undefined;

/** Ends the session; when the organization's sign-in ends too, the answer says where to send the browser next. */
export const logout = () => apiPost<LogoutResult>('/api/v1/auth/logout');

/** Ends every session of the mailbox, on all devices (VIN-147). */
export const logoutEverywhere = () => apiPost<void>('/api/v1/auth/logout-all');
