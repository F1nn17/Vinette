/**
 * Passkeys through the browser's own `navigator.credentials` (no library). The options come from the backend as JSON (ids and challenge as Base64Url
 * text) and the browser turns them into what it needs; the answer goes back as JSON as well.
 */

/** Whether this browser can make and use passkeys, in the JSON form that the backend speaks. */
export function passkeysSupported(): boolean {
  return (
    typeof window !== 'undefined' &&
    typeof window.PublicKeyCredential !== 'undefined' &&
    typeof window.PublicKeyCredential.parseCreationOptionsFromJSON === 'function' &&
    typeof window.PublicKeyCredential.parseRequestOptionsFromJSON === 'function' &&
    typeof navigator.credentials?.create === 'function'
  );
}

/** What went wrong with a passkey in the browser: the person said no (or the time ran out), or the browser/device cannot do it. */
export type PasskeyFailure = 'cancelled' | 'unsupported';

export class PasskeyError extends Error {
  constructor(readonly reason: PasskeyFailure) {
    super(reason);
    this.name = 'PasskeyError';
  }
}

function asFailure(error: unknown): PasskeyError {
  if (error instanceof DOMException && ['NotAllowedError', 'AbortError'].includes(error.name)) {
    return new PasskeyError('cancelled');
  }
  return new PasskeyError('unsupported');
}

/** Asks the browser to make a new passkey; returns what it answers (`PublicKeyCredential.toJSON()`). */
export async function createPasskey(options: unknown): Promise<unknown> {
  try {
    const publicKey = PublicKeyCredential.parseCreationOptionsFromJSON(
      options as PublicKeyCredentialCreationOptionsJSON,
    );
    const credential = (await navigator.credentials.create({
      publicKey,
    })) as PublicKeyCredential | null;
    if (!credential) throw new PasskeyError('cancelled');
    return credential.toJSON();
  } catch (error) {
    throw error instanceof PasskeyError ? error : asFailure(error);
  }
}

/** Asks the browser to sign with one of the passkeys; returns what it answers. */
export async function signWithPasskey(options: unknown): Promise<unknown> {
  try {
    const publicKey = PublicKeyCredential.parseRequestOptionsFromJSON(
      options as PublicKeyCredentialRequestOptionsJSON,
    );
    const credential = (await navigator.credentials.get({
      publicKey,
    })) as PublicKeyCredential | null;
    if (!credential) throw new PasskeyError('cancelled');
    return credential.toJSON();
  } catch (error) {
    throw error instanceof PasskeyError ? error : asFailure(error);
  }
}
