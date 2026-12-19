// The body of an encrypted or signed message as PGP/MIME (RFC 3156, VIN-264). It is made here, in the browser, so that the server never sees what is inside the
// encryption: the message with its files is one MIME entity, which is encrypted (or signed) as a whole, and the result is wrapped in the two-part form that other
// mail programs know. Everything is seven-bit text with CRLF line ends, because the server writes the body into the mail as it is (a signature is over its bytes).

export interface FileToSend {
  fileName: string;
  contentType: string;
  bytes: Uint8Array;
}

const CRLF = '\r\n';

export function boundary(): string {
  const random = crypto.getRandomValues(new Uint8Array(12));
  return `vinette-${Array.from(random, (b) => b.toString(16).padStart(2, '0')).join('')}`;
}

/** Base64 in lines of 76 characters. */
export function base64Lines(bytes: Uint8Array): string {
  let binary = '';
  for (let i = 0; i < bytes.length; i += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }
  return (btoa(binary).match(/.{1,76}/g) ?? []).join(CRLF);
}

/** A file name for a header: plain ASCII for old programs, and the real name (RFC 2231) for the rest. */
function fileNameParams(name: string, parameter: 'filename' | 'name'): string {
  const clean =
    name
      .replace(/[/\\]/g, '_')
      // eslint-disable-next-line no-control-regex
      .replace(/[\u0000-\u001f\u007f]/g, ' ')
      .trim()
      .slice(0, 200) || 'file';
  const ascii = clean.replace(/[^\x20-\x7e]/g, '_').replace(/["\\]/g, '_');
  const encoded = encodeURIComponent(clean).replace(
    /['()*]/g,
    (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`,
  );
  return `${parameter}="${ascii}"` + (ascii === clean ? '' : `; ${parameter}*=UTF-8''${encoded}`);
}

/** A content type that is safe to write into a header: a plain `type/subtype`, or "application/octet-stream". */
function safeType(type: string): string {
  return /^[A-Za-z0-9][\w.+-]*\/[A-Za-z0-9][\w.+-]*$/.test(type)
    ? type
    : 'application/octet-stream';
}

/**
 * The message as one MIME entity, the thing that is encrypted or signed: the text alone, or the text with the files around it. No trailing line break (the
 * wrapper adds the one that belongs to the boundary, and a signature does not cover it).
 */
export function innerEntity(text: string, files: FileToSend[]): string {
  const body = (value: string) => base64Lines(new TextEncoder().encode(value));
  const textPart = [
    'Content-Type: text/plain; charset=utf-8',
    'Content-Transfer-Encoding: base64',
    '',
    body(text.replace(/\r?\n/g, CRLF)),
  ].join(CRLF);
  if (files.length === 0) return textPart;
  const b = boundary();
  const parts = files.map((file) =>
    [
      `Content-Type: ${safeType(file.contentType)}; ${fileNameParams(file.fileName, 'name')}`,
      `Content-Disposition: attachment; ${fileNameParams(file.fileName, 'filename')}`,
      'Content-Transfer-Encoding: base64',
      '',
      base64Lines(file.bytes),
    ].join(CRLF),
  );
  return [
    `Content-Type: multipart/mixed; boundary="${b}"`,
    '',
    `--${b}`,
    textPart,
    ...parts.flatMap((part) => [`--${b}`, part]),
    `--${b}--`,
  ].join(CRLF);
}

/** An armored block with the line ends that mail wants. */
const crlf = (armored: string) => armored.trim().replace(/\r?\n/g, CRLF);

/** `multipart/encrypted` (RFC 3156 section 4): the version note and the encrypted data. */
export function wrapEncrypted(armoredMessage: string): string {
  const b = boundary();
  return [
    `Content-Type: multipart/encrypted; protocol="application/pgp-encrypted"; boundary="${b}"`,
    '',
    `--${b}`,
    'Content-Type: application/pgp-encrypted',
    'Content-Description: PGP/MIME version identification',
    '',
    'Version: 1',
    `--${b}`,
    'Content-Type: application/octet-stream; name="encrypted.asc"',
    'Content-Description: OpenPGP encrypted message',
    'Content-Disposition: inline; filename="encrypted.asc"',
    '',
    crlf(armoredMessage),
    `--${b}--`,
    '',
  ].join(CRLF);
}

/** `multipart/signed` (RFC 3156 section 5): the signed entity exactly as it was signed, and the detached signature. */
export function wrapSigned(entity: string, armoredSignature: string, micalg: string): string {
  const b = boundary();
  return [
    `Content-Type: multipart/signed; protocol="application/pgp-signature"; micalg=${micalg}; boundary="${b}"`,
    '',
    `--${b}`,
    entity,
    `--${b}`,
    'Content-Type: application/pgp-signature; name="signature.asc"',
    'Content-Description: OpenPGP digital signature',
    'Content-Disposition: attachment; filename="signature.asc"',
    '',
    crlf(armoredSignature),
    `--${b}--`,
    '',
  ].join(CRLF);
}
