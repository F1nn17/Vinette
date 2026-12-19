import { base64Lines, boundary } from '@/features/pgp/mime-build';
import { signDetached } from './cms';
import type { Pkcs12Identity } from './pkcs12';

const CRLF = '\r\n';

/**
 * The message as S/MIME `multipart/signed` (RFC 8551 section 3.5, VIN-270): the entity exactly as it is signed (seven-bit, CRLF line ends, the same bytes the server
 * writes into the mail) and the detached signature as `application/pkcs7-signature`. The result is the whole body to put in the mail as it is.
 */
export async function signMime(entity: string, identity: Pkcs12Identity): Promise<string> {
  const signature = await signDetached(new TextEncoder().encode(entity), identity);
  const b = boundary();
  return [
    `Content-Type: multipart/signed; protocol="application/pkcs7-signature"; micalg=sha-256; boundary="${b}"`,
    '',
    `--${b}`,
    entity,
    `--${b}`,
    'Content-Type: application/pkcs7-signature; name="smime.p7s"',
    'Content-Transfer-Encoding: base64',
    'Content-Disposition: attachment; filename="smime.p7s"',
    'Content-Description: S/MIME Cryptographic Signature',
    '',
    base64Lines(signature),
    `--${b}--`,
    '',
  ].join(CRLF);
}
