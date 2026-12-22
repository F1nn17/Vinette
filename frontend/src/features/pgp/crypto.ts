// OpenPGP in the browser (VIN-226, ADR-0027). The library is loaded only when a key is used or a message is opened, so that it stays out of the first load.
// The private key is kept only in the browser, protected by a passphrase; it is never sent anywhere (the server does not even have an endpoint for it).
type OpenPgp = typeof import('openpgp');

let library: Promise<OpenPgp> | undefined;

function openpgp(): Promise<OpenPgp> {
  library ??= import('openpgp');
  return library;
}

/** What is known about a public key without trusting it. */
export interface KeyInfo {
  /** The fingerprint, upper case, without spaces. */
  fingerprint: string;
  /** Mail addresses in the key's user ids, lower case. */
  addresses: string[];
  /** The first user id's name; empty if none. */
  name: string;
}

export class PgpError extends Error {
  constructor(
    readonly kind: 'badKey' | 'badPassphrase' | 'cannotDecrypt' | 'noKey' | 'badMessage',
  ) {
    super(kind);
  }
}

function addressOf(userId: string): string {
  const m = /<([^>]+)>/.exec(userId);
  return (m?.[1] ?? userId).trim().toLowerCase();
}

/** Makes a key pair for one address. The private half comes back already locked with the passphrase. */
export async function generateKeyPair(
  name: string,
  address: string,
  passphrase: string,
): Promise<{ publicKey: string; privateKey: string }> {
  const pgp = await openpgp();
  const { publicKey, privateKey } = await pgp.generateKey({
    type: 'ecc',
    curve: 'curve25519Legacy',
    userIDs: [{ name, email: address }],
    passphrase,
    format: 'armored',
  });
  return { publicKey, privateKey };
}

export async function publicKeyInfo(armored: string): Promise<KeyInfo> {
  const pgp = await openpgp();
  try {
    const key = await pgp.readKey({ armoredKey: armored });
    if (key.isPrivate()) throw new PgpError('badKey');
    const ids = key.getUserIDs();
    return {
      fingerprint: key.getFingerprint().toUpperCase(),
      addresses: ids.map(addressOf),
      name: ids[0]?.replace(/\s*<[^>]*>\s*$/, '') ?? '',
    };
  } catch (e) {
    if (e instanceof PgpError) throw e;
    throw new PgpError('badKey');
  }
}

/** A public key as a directory published it (binary) in the armored form the keyring keeps. A private key is refused. */
export async function armorBinaryKey(bytes: Uint8Array): Promise<string> {
  const pgp = await openpgp();
  try {
    const key = await pgp.readKey({ binaryKey: bytes });
    if (key.isPrivate()) throw new PgpError('badKey');
    return key.armor();
  } catch (e) {
    if (e instanceof PgpError) throw e;
    throw new PgpError('badKey');
  }
}

/** The public half of an armored private key (to show the fingerprint and to hand out). */
export async function publicFromPrivate(armoredPrivate: string): Promise<string> {
  const pgp = await openpgp();
  try {
    return (await pgp.readPrivateKey({ armoredKey: armoredPrivate })).toPublic().armor();
  } catch {
    throw new PgpError('badKey');
  }
}

/** Opens a private key with its passphrase. Throws `badPassphrase` for a wrong one. */
export async function unlock(armoredPrivate: string, passphrase: string) {
  const pgp = await openpgp();
  let key;
  try {
    key = await pgp.readPrivateKey({ armoredKey: armoredPrivate });
  } catch {
    throw new PgpError('badKey');
  }
  if (key.isDecrypted()) return key;
  try {
    return await pgp.decryptKey({ privateKey: key, passphrase });
  } catch {
    throw new PgpError('badPassphrase');
  }
}

export type UnlockedKey = Awaited<ReturnType<typeof unlock>>;

/** Locks an imported key that came without a passphrase. */
export async function protectPrivate(armoredPrivate: string, passphrase: string): Promise<string> {
  const pgp = await openpgp();
  try {
    const key = await pgp.readPrivateKey({ armoredKey: armoredPrivate });
    if (!key.isDecrypted()) return armoredPrivate;
    return (await pgp.encryptKey({ privateKey: key, passphrase })).armor();
  } catch {
    throw new PgpError('badKey');
  }
}

/** True when the private key is already locked with a password (such a key keeps its own password on import). */
export async function isPrivateKeyProtected(armoredPrivate: string): Promise<boolean> {
  const pgp = await openpgp();
  try {
    const key = await pgp.readPrivateKey({ armoredKey: armoredPrivate });
    return !key.isDecrypted();
  } catch {
    throw new PgpError('badKey');
  }
}

/** How a signature turned out. `unknown`: signed, but with a key the reader has not got. */
export type SignatureOutcome = 'good' | 'bad' | 'unknown' | 'none';

async function outcomeOf(
  signatures: { verified: Promise<boolean> }[],
  haveKeys: boolean,
): Promise<SignatureOutcome> {
  if (signatures.length === 0) return 'none';
  if (!haveKeys) return 'unknown';
  for (const s of signatures) {
    try {
      if (await s.verified) return 'good';
    } catch {
      // not verified: look at the next one
    }
  }
  return 'bad';
}

export interface Opened {
  text: string;
  /** What was decrypted, byte for byte (a PGP/MIME entity may carry files, VIN-265). */
  bytes?: Uint8Array;
  signature: SignatureOutcome;
  /** Whose key made a good signature (fingerprint); absent otherwise. */
  signedBy?: string;
}

/** Decrypts an armored message with an unlocked key; checks a signature in it against the given public keys. */
export async function decryptMessage(
  armored: string,
  key: UnlockedKey,
  senderKeys: string[],
): Promise<Opened> {
  const pgp = await openpgp();
  try {
    const message = await pgp.readMessage({ armoredMessage: armored });
    const verificationKeys = await Promise.all(
      senderKeys.map((k) => pgp.readKey({ armoredKey: k })),
    );
    const { data, signatures } = await pgp.decrypt({
      message,
      decryptionKeys: key,
      verificationKeys,
      format: 'binary',
    });
    const bytes = data as Uint8Array;
    const outcome = await outcomeOf(signatures, verificationKeys.length > 0);
    return {
      text: new TextDecoder().decode(bytes).replace(/\r\n/g, '\n'),
      bytes,
      signature: outcome,
    };
  } catch (e) {
    if (e instanceof PgpError) throw e;
    throw new PgpError('cannotDecrypt');
  }
}

/** Checks a cleartext-signed message (inline form). */
export async function verifyCleartext(armored: string, senderKeys: string[]): Promise<Opened> {
  const pgp = await openpgp();
  try {
    const message = await pgp.readCleartextMessage({ cleartextMessage: armored });
    const verificationKeys = await Promise.all(
      senderKeys.map((k) => pgp.readKey({ armoredKey: k })),
    );
    const { data, signatures } = await pgp.verify({ message, verificationKeys, format: 'utf8' });
    return {
      text: String(data),
      signature: await outcomeOf(signatures, verificationKeys.length > 0),
    };
  } catch {
    throw new PgpError('badMessage');
  }
}

/** Checks a detached signature (PGP/MIME) over the text that was signed. */
export async function verifyDetached(
  signedText: string,
  armoredSignature: string,
  senderKeys: string[],
): Promise<SignatureOutcome> {
  const pgp = await openpgp();
  try {
    const signature = await pgp.readSignature({ armoredSignature });
    const message = await pgp.createMessage({ text: signedText });
    const verificationKeys = await Promise.all(
      senderKeys.map((k) => pgp.readKey({ armoredKey: k })),
    );
    const { signatures } = await pgp.verify({ message, signature, verificationKeys });
    return await outcomeOf(signatures, verificationKeys.length > 0);
  } catch {
    throw new PgpError('badMessage');
  }
}

/** Encrypts a text to the given public keys (and to the sender's own, so that the sent copy can be read); signs it if a key is given. */
export async function encryptText(
  text: string,
  publicKeys: string[],
  signWith?: UnlockedKey,
): Promise<string> {
  const pgp = await openpgp();
  try {
    const encryptionKeys = await Promise.all(publicKeys.map((k) => pgp.readKey({ armoredKey: k })));
    return (await pgp.encrypt({
      message: await pgp.createMessage({ text }),
      encryptionKeys,
      signingKeys: signWith,
      format: 'armored',
    })) as string;
  } catch {
    throw new PgpError('badKey');
  }
}

/** Signs a text, leaving it readable (cleartext signature). */
export async function signText(text: string, key: UnlockedKey): Promise<string> {
  const pgp = await openpgp();
  return (await pgp.sign({
    message: await pgp.createCleartextMessage({ text }),
    signingKeys: key,
    format: 'armored',
  })) as string;
}

export function formatFingerprint(fingerprint: string): string {
  return fingerprint.replace(/(.{4})(?=.)/g, '$1 ');
}

/** The text the OpenPGP library works on for a MIME entity (seven-bit, CRLF): the entity itself, unchanged. */
async function entityMessage(entity: string) {
  const pgp = await openpgp();
  return pgp.createMessage({ text: entity });
}

/** Encrypts a MIME entity to the given public keys (the sender's own among them) and signs it too if a key is given (RFC 3156). Armored, with CRLF line ends. */
export async function encryptEntity(
  entity: string,
  publicKeys: string[],
  signWith?: UnlockedKey,
): Promise<string> {
  const pgp = await openpgp();
  try {
    const encryptionKeys = await Promise.all(publicKeys.map((k) => pgp.readKey({ armoredKey: k })));
    return (await pgp.encrypt({
      message: await entityMessage(entity),
      encryptionKeys,
      signingKeys: signWith,
      format: 'armored',
    })) as string;
  } catch {
    throw new PgpError('badKey');
  }
}

/** A detached signature over a MIME entity (RFC 3156), armored, and the name of its hash for the `micalg` parameter. */
export async function signEntity(
  entity: string,
  key: UnlockedKey,
): Promise<{ armored: string; micalg: string }> {
  const pgp = await openpgp();
  const signature = await pgp.sign({
    message: await entityMessage(entity),
    signingKeys: key,
    detached: true,
    format: 'object',
  });
  const hash = pgp.enums.read(
    pgp.enums.hash,
    (signature.packets[0] as unknown as { hashAlgorithm: number }).hashAlgorithm,
  );
  return { armored: signature.armor(), micalg: `pgp-${String(hash).toLowerCase()}` };
}
