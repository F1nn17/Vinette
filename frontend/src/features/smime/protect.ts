import type { DraftContent } from '@/features/compose/draft';
import { innerEntity, type FileToSend } from '@/features/pgp/mime-build';
import { plainOf } from '@/features/pgp/protect';
import type { Pkcs12Identity } from './pkcs12';
import { signMime } from './smime-build';
import { checkSigner } from './identity';

/**
 * The message signed with the S/MIME certificate of the user (VIN-270): the text and the files are one entity, signed here, and what comes back is the whole body of
 * the mail as the server writes it. Throws `SmimeError('certificate')` when the certificate is out of date or does not name the address the message is sent from.
 */
export async function protectSmime(
  content: DraftContent,
  identity: Pkcs12Identity,
  from: string,
  files: FileToSend[],
): Promise<string> {
  checkSigner(identity, from);
  return signMime(innerEntity(plainOf(content), files), identity);
}
