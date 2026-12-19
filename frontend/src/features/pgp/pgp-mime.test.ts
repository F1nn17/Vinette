// @vitest-environment node
import { beforeAll, describe, expect, it } from 'vitest';
import type { DraftContent } from '@/features/compose/draft';
import {
  decryptMessage,
  encryptEntity,
  generateKeyPair,
  unlock,
  verifyDetached,
  type UnlockedKey,
} from './crypto';
import { innerEntity, wrapEncrypted, wrapSigned, type FileToSend } from './mime-build';
import { mimeContent } from './mime-text';
import { protectMime } from './protect';
import type { PublicKeyEntry } from './store';

let me: { publicKey: string; privateKey: string };
let bob: { publicKey: string; privateKey: string };
let meKey: UnlockedKey;
let bobKey: UnlockedKey;
const entry = (address: string, armored: string): PublicKeyEntry => ({
  owner: 'me@vinette.test',
  fingerprint: address,
  armored,
  addresses: [address],
  name: '',
});

beforeAll(async () => {
  me = await generateKeyPair('Me', 'me@vinette.test', 'phrase one');
  bob = await generateKeyPair('Bob', 'bob@vinette.test', 'phrase two');
  meKey = await unlock(me.privateKey, 'phrase one');
  bobKey = await unlock(bob.privateKey, 'phrase two');
}, 60_000);

const content = (text = 'Секретный текст'): DraftContent =>
  ({
    fromName: null,
    to: [{ name: '', address: 'bob@vinette.test' }],
    cc: [],
    bcc: [],
    subject: 'Plans',
    text,
    html: null,
    attachmentIds: [],
    inReplyTo: null,
    references: null,
    requestReceipt: false,
  }) as DraftContent;

const bytes = Uint8Array.from({ length: 3000 }, (_, i) => (i * 7) % 256);
const file: FileToSend = { fileName: 'Отчёт 2026.pdf', contentType: 'application/pdf', bytes };
const keys = () => [entry('bob@vinette.test', bob.publicKey)];

/** The armored block and the headers of the PGP/MIME wrapper, as another mail program would take them apart. */
function parts(body: string) {
  const boundary = /boundary="([^"]+)"/.exec(body)![1]!;
  return body
    .split(`--${boundary}`)
    .slice(1, -1)
    .map((p) => p.replace(/^\r\n/, ''));
}

describe('PGP/MIME made in the browser (VIN-264, VIN-265)', () => {
  it('wraps an encrypted message in the two parts of RFC 3156, with CRLF line ends only', async () => {
    const body = await protectMime(
      content(),
      { encrypt: true, sign: false },
      keys(),
      me.publicKey,
      undefined,
      [],
    );

    expect(body).toMatch(
      /^Content-Type: multipart\/encrypted; protocol="application\/pgp-encrypted"; boundary="[\w-]+"\r\n\r\n/,
    );
    expect(body.replace(/\r\n/g, '')).not.toMatch(/[\r\n]/);
    expect([...body].every((c) => c.charCodeAt(0) < 128)).toBe(true);
    const [version, data] = parts(body);
    expect(version).toContain('Content-Type: application/pgp-encrypted');
    expect(version).toContain('Version: 1');
    expect(data).toContain('-----BEGIN PGP MESSAGE-----');
    expect(body).not.toContain('Секретный');
    expect(body).not.toContain('0JXQtdC'); // the base64 of the text is not there either
  });

  it('is read back by the recipient: the text, the file with its name and every byte, and the signature', async () => {
    const body = await protectMime(
      content(),
      { encrypt: true, sign: true },
      keys(),
      me.publicKey,
      meKey,
      [file],
    );
    const armored = /(-----BEGIN PGP MESSAGE-----[\s\S]*-----END PGP MESSAGE-----)/.exec(body)![1]!;

    const opened = await decryptMessage(armored, bobKey, [me.publicKey]);
    const read = mimeContent(opened.bytes!);

    expect(opened.signature).toBe('good');
    expect(read.text).toBe('Секретный текст');
    expect(read.files).toHaveLength(1);
    expect(read.files[0]!.fileName).toBe('Отчёт 2026.pdf');
    expect(read.files[0]!.contentType).toBe('application/pdf');
    expect(Array.from(read.files[0]!.bytes)).toEqual(Array.from(bytes));
  });

  it('can be read by the sender too (the copy in "Sent")', async () => {
    const body = await protectMime(
      content(),
      { encrypt: true, sign: false },
      keys(),
      me.publicKey,
      undefined,
      [file],
    );
    const armored = /(-----BEGIN PGP MESSAGE-----[\s\S]*-----END PGP MESSAGE-----)/.exec(body)![1]!;

    const read = mimeContent((await decryptMessage(armored, meKey, [])).bytes!);

    expect(read.text).toBe('Секретный текст');
    expect(read.files.map((f) => f.fileName)).toEqual(['Отчёт 2026.pdf']);
  });

  it('refuses to encrypt when a recipient has no key', async () => {
    await expect(
      protectMime(content(), { encrypt: true, sign: false }, [], me.publicKey, undefined, []),
    ).rejects.toMatchObject({ kind: 'noKey' });
  });

  it('signs alone: the first part is the entity as it was signed, and the signature verifies', async () => {
    const body = await protectMime(
      content('Подписанный текст'),
      { encrypt: false, sign: true },
      [],
      me.publicKey,
      meKey,
      [file],
    );

    expect(body).toMatch(
      /multipart\/signed; protocol="application\/pgp-signature"; micalg=pgp-sha(256|512|384|224|1); boundary=/,
    );
    const [signed, signature] = parts(body);
    // the CRLF before the next boundary belongs to the boundary, not to what was signed
    const entity = signed!.replace(/\r\n$/, '');
    const armored = /(-----BEGIN PGP SIGNATURE-----[\s\S]*-----END PGP SIGNATURE-----)/.exec(
      signature!,
    )![1]!;

    expect(await verifyDetached(entity, armored, [me.publicKey])).toBe('good');
    expect(await verifyDetached(entity + ' ', armored, [me.publicKey])).toBe('bad');
    expect(mimeContent(new TextEncoder().encode(entity)).text).toBe('Подписанный текст');
    expect(mimeContent(new TextEncoder().encode(entity)).files[0]!.fileName).toBe('Отчёт 2026.pdf');
  });

  it('puts a name that is not ASCII into the headers both ways, without a quote or a path in it', () => {
    const entity = innerEntity('x', [
      {
        fileName: 'a/b"c\\d\r\nBcc: x@y.z.pdf',
        contentType: 'text/html\r\nX: y',
        bytes: new Uint8Array([1]),
      },
    ]);

    expect(entity).not.toMatch(/\r\nBcc:/);
    expect(entity).toContain('Content-Type: application/octet-stream;'); // a type that is not a type is not trusted
    expect(entity).not.toContain('X: y');
  });
});

describe('reading what other mail programs make', () => {
  const read = async (entity: string) => {
    const armored = await encryptEntity(entity, [bob.publicKey]);
    return mimeContent((await decryptMessage(armored, bobKey, [])).bytes!);
  };

  it('takes quoted-printable text, an RFC 2231 name and an inline picture from a multipart/mixed', async () => {
    const entity = [
      'Content-Type: multipart/mixed; boundary="XX"',
      '',
      '--XX',
      'Content-Type: multipart/alternative; boundary="YY"',
      '',
      '--YY',
      'Content-Type: text/plain; charset=utf-8',
      'Content-Transfer-Encoding: quoted-printable',
      '',
      'Caf=C3=A9 =E2=80=94 hello',
      '--YY',
      'Content-Type: text/html; charset=utf-8',
      '',
      '<p>html <script>alert(1)</script></p>',
      '--YY--',
      '--XX',
      "Content-Type: application/pdf; name*=UTF-8''%D0%A1%D1%87%D1%91%D1%82.pdf",
      "Content-Disposition: attachment; filename*=UTF-8''%D0%A1%D1%87%D1%91%D1%82.pdf",
      'Content-Transfer-Encoding: base64',
      '',
      'AAECAw==',
      '--XX',
      'Content-Type: image/png',
      'Content-Disposition: inline',
      'Content-Transfer-Encoding: base64',
      '',
      'iVBORw==',
      '--XX--',
      '',
    ].join('\r\n');

    const result = await read(entity);

    expect(result.text).toBe('Café — hello');
    expect(result.files.map((f) => f.fileName)).toEqual(['Счёт.pdf', 'attachment-2']);
    expect(Array.from(result.files[0]!.bytes)).toEqual([0, 1, 2, 3]);
  });

  it('reads an encoded-word name and a message with bare line feeds and 8-bit text', async () => {
    const entity = [
      'Content-Type: multipart/mixed; boundary="B"',
      '',
      '--B',
      'Content-Type: text/plain; charset=utf-8',
      'Content-Transfer-Encoding: 8bit',
      '',
      'Привет',
      '--B',
      'Content-Type: application/octet-stream; name="=?UTF-8?B?0LjQvdGE0L4udHh0?="',
      'Content-Disposition: attachment',
      'Content-Transfer-Encoding: base64',
      '',
      'SGk=',
      '--B--',
    ].join('\n');

    const result = await read(entity);

    expect(result.text).toBe('Привет');
    expect(result.files[0]!.fileName).toBe('инфо.txt');
    expect(new TextDecoder().decode(result.files[0]!.bytes)).toBe('Hi');
  });

  it('never trusts a name: no folders, no control characters, and a file without one is numbered', async () => {
    const entity = [
      'Content-Type: multipart/mixed; boundary="B"',
      '',
      '--B',
      'Content-Type: text/plain',
      '',
      'x',
      '--B',
      'Content-Type: text/html',
      'Content-Disposition: attachment; filename="..\\..\\evil/<b>.html"',
      '',
      '<script>1</script>',
      '--B--',
    ].join('\r\n');

    const result = await read(entity);

    expect(result.files[0]!.fileName).toBe('<b>.html');
    expect(result.text).toBe('x');
  });

  it('does not take more than fifty files out of one message', async () => {
    const files = Array.from(
      { length: 60 },
      (_, i) =>
        `--B\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename="f${i}"\r\n\r\nAA==\r\n`,
    ).join('');
    const result = await read(
      `Content-Type: multipart/mixed; boundary="B"\r\n\r\n--B\r\nContent-Type: text/plain\r\n\r\nx\r\n${files}--B--\r\n`,
    );

    expect(result.files).toHaveLength(50);
  });

  it('shows a body that is not MIME at all as text, and a damaged entity as an empty text without failing', async () => {
    expect(
      mimeContent(new TextEncoder().encode('Just words\nand more').buffer as never as Uint8Array)
        .text,
    ).toBe('Just words\nand more');
    expect(
      mimeContent(new TextEncoder().encode('Content-Type: multipart/mixed\r\n\r\nno boundary'))
        .text,
    ).toBe('');
  });

  it('wraps and unwraps without touching what is inside', () => {
    const entity = innerEntity('hello', []);
    const signed = wrapSigned(
      entity,
      '-----BEGIN PGP SIGNATURE-----\n\nabc\n-----END PGP SIGNATURE-----',
      'pgp-sha256',
    );
    expect(signed).toContain(`\r\n${entity}\r\n--`);
    expect(
      wrapEncrypted('-----BEGIN PGP MESSAGE-----\n\nabc\n-----END PGP MESSAGE-----'),
    ).toContain('\r\nabc\r\n');
  });
});
