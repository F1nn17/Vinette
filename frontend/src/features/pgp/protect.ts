import type { DraftContent } from '@/features/compose/draft';
import { encryptText, PgpError, signText, type UnlockedKey } from './crypto';
import type { PublicKeyEntry } from './store';

export interface Protection {
  encrypt: boolean;
  sign: boolean;
}

/** A plain-text version of a formatted body, for the text that is encrypted or signed (the formatting is not kept). */
function plainOf(content: DraftContent): string {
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
