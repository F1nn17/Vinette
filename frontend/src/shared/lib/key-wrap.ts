// How a private key lies in this browser (VIN-351, ASVS 11.4.4): sealed with AES-256-GCM under a key made from the user's password with PBKDF2-SHA-256. It is
// the browser's own cryptography: no library, no WebAssembly. What is inside stays as the other programs know it (an armored OpenPGP key, a .p12 file).

/** OWASP's figure for PBKDF2 with SHA-256. */
export const WRAP_ITERATIONS = 600_000;
/** A record asking for more than this is not ours: opening it would only freeze the page. */
const MAX_ITERATIONS = 10_000_000;

export interface Wrapped {
  version: 1;
  iterations: number;
  salt: Uint8Array;
  iv: Uint8Array;
  data: Uint8Array;
}

async function keyOf(password: string, salt: Uint8Array, iterations: number) {
  const material = await crypto.subtle.importKey(
    'raw',
    new TextEncoder().encode(password),
    'PBKDF2',
    false,
    ['deriveKey'],
  );
  return crypto.subtle.deriveKey(
    { name: 'PBKDF2', hash: 'SHA-256', salt: new Uint8Array(salt), iterations },
    material,
    { name: 'AES-GCM', length: 256 },
    false,
    ['encrypt', 'decrypt'],
  );
}

/** `context` says whose record it is; a record moved under another name does not open. */
function parameters(iv: Uint8Array, context: string) {
  return {
    name: 'AES-GCM',
    iv: new Uint8Array(iv),
    additionalData: new TextEncoder().encode(context),
  };
}

export async function wrapSecret(
  secret: Uint8Array,
  password: string,
  context: string,
): Promise<Wrapped> {
  const salt = crypto.getRandomValues(new Uint8Array(16));
  const iv = crypto.getRandomValues(new Uint8Array(12));
  const key = await keyOf(password, salt, WRAP_ITERATIONS);
  const data = await crypto.subtle.encrypt(parameters(iv, context), key, new Uint8Array(secret));
  return { version: 1, iterations: WRAP_ITERATIONS, salt, iv, data: new Uint8Array(data) };
}

/** Rejects for a wrong password, a changed record or a record of another mailbox: AES-GCM does not tell them apart. */
export async function unwrapSecret(
  wrapped: Wrapped,
  password: string,
  context: string,
): Promise<Uint8Array> {
  if (wrapped.version !== 1 || wrapped.iterations > MAX_ITERATIONS) throw new Error(); // not a form this version writes
  const key = await keyOf(password, wrapped.salt, wrapped.iterations);
  return new Uint8Array(
    await crypto.subtle.decrypt(parameters(wrapped.iv, context), key, new Uint8Array(wrapped.data)),
  );
}
