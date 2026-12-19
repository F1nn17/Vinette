import type { DraftContent } from '@/features/compose/draft';
import {
  encryptEntity,
  encryptText,
  PgpError,
  signEntity,
  signText,
  type UnlockedKey,
} from './crypto';
import { innerEntity, wrapEncrypted, wrapSigned, type FileToSend } from './mime-build';
import type { PublicKeyEntry } from './store';

export interface Protection {
  encrypt: boolean;
  sign: boolean;
  /** The old "inline" form: armored text in the body, and the files go out unprotected. Off by default: the message is PGP/MIME (VIN-264). */
  inline?: boolean;
  /** The message is signed with the S/MIME certificate of the user, not the OpenPGP key (VIN-270). Only a signature: the text stays readable. */
  smime?: boolean;
}

/** The message goes as PGP/MIME: the text and the files are one entity that is encrypted or signed (VIN-264, VIN-265). */
export const usesMime = (p: Protection) => (p.encrypt || p.sign) && !p.inline;

/** A plain-text version of a formatted body, for the text that is encrypted or signed (the formatting is not kept). */
export function plainOf(content: DraftContent): string {
  if (content.text !== null) return content.text;
  return (content.html ?? '')
    .replace(/<(style|script)[\s\S]*?<\/\1>/gi, '')
    .replace(/<br\s*\/?>|<\/p>|<\/div>|<\/li>/gi, '\n')
    .replace(/<[^>]*>/g, '')
    .replace(/&nbsp;/g, ' ')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&amp;/g, '&')
    .trim();
}

const recipientsOf = (c: DraftContent) => [...(c.to ?? []), ...(c.cc ?? []), ...(c.bcc ?? [])];

/** The addresses of the recipients that no public key is known for. */
export function missingKeys(recipients: { address: string }[], keys: PublicKeyEntry[]): string[] {
  const known = new Set(keys.flatMap((k) => k.addresses));
  return recipients
    .map((r) => r.address.toLowerCase())
    .filter((a, i, all) => !known.has(a) && all.indexOf(a) === i);
}

/**
 * The message as it is to be sent: the text encrypted to every recipient (and to the sender, so the copy in "Sent" can be read) and/or signed. This runs in the browser,
 * before the message goes to the server, so the server only ever gets the armored text. Subject and addresses stay readable (the mail system needs them).
 */
export async function protectContent(
  content: DraftContent,
  protection: Protection,
  keys: PublicKeyEntry[],
  ownPublicKey: string | undefined,
  signer: UnlockedKey | undefined,
): Promise<DraftContent> {
  if (!protection.encrypt && !protection.sign) return content;
  if (protection.sign && !signer) throw new PgpError('noKey');
  const text = plainOf(content);
  let armored: string;
  if (protection.encrypt) {
    const missing = missingKeys(recipientsOf(content), keys);
    if (missing.length > 0 || !ownPublicKey) throw new PgpError('noKey');
    const wanted = new Set(recipientsOf(content).map((r) => r.address.toLowerCase()));
    const recipientKeys = keys
      .filter((k) => k.addresses.some((a) => wanted.has(a)))
      .map((k) => k.armored);
    armored = await encryptText(
      text,
      [...recipientKeys, ownPublicKey],
      protection.sign ? signer : undefined,
    );
  } else {
    armored = await signText(text, signer!);
  }
  return { ...content, text: armored, html: null };
}

/**
 * The message as PGP/MIME (RFC 3156, VIN-264): the text and the files of the message are made into one MIME entity here, in the browser, and that entity is encrypted
 * to every recipient and to the sender (and signed too, if asked) or signed alone; what comes back is the whole body to be put into the mail as it is. The server
 * gets nothing but this body, so it never sees the text or the files in the clear. The subject and the addresses stay readable (the mail system needs them).
 */
export async function protectMime(
  content: DraftContent,
  protection: Protection,
  keys: PublicKeyEntry[],
  ownPublicKey: string | undefined,
  signer: UnlockedKey | undefined,
  files: FileToSend[],
): Promise<string> {
  if (!protection.encrypt && !protection.sign) throw new PgpError('noKey');
  if (protection.sign && !signer) throw new PgpError('noKey');
  const entity = innerEntity(plainOf(content), files);
  if (!protection.encrypt) {
    const signature = await signEntity(entity, signer!);
    return wrapSigned(entity, signature.armored, signature.micalg);
  }
  const missing = missingKeys(recipientsOf(content), keys);
  if (missing.length > 0 || !ownPublicKey) throw new PgpError('noKey');
  const wanted = new Set(recipientsOf(content).map((r) => r.address.toLowerCase()));
  const recipientKeys = keys
    .filter((k) => k.addresses.some((a) => wanted.has(a)))
    .map((k) => k.armored);
  return wrapEncrypted(
    await encryptEntity(
      entity,
      [...recipientKeys, ownPublicKey],
      protection.sign ? signer : undefined,
    ),
  );
}
