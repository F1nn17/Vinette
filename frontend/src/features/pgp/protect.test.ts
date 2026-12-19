// @vitest-environment node
import { beforeAll, describe, expect, it } from 'vitest';
import type { DraftContent } from '@/features/compose/draft';
import {
  decryptMessage,
  generateKeyPair,
  unlock,
  verifyCleartext,
  type UnlockedKey,
} from './crypto';
import { missingKeys, protectContent } from './protect';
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

const content = (over: Partial<DraftContent> = {}): DraftContent =>
  ({
    to: [{ name: '', address: 'bob@vinette.test' }],
    cc: [],
    bcc: [],
    subject: 'Plans',
    text: 'The secret text',
    html: null,
    attachmentIds: [],
    inReplyTo: null,
    references: null,
    requestReceipt: false,
    ...over,
  }) as DraftContent;

describe('protectContent', () => {
  it('leaves the message alone when nothing is asked', async () => {
    const c = content();
    expect(await protectContent(c, { encrypt: false, sign: false }, [], undefined, undefined)).toBe(
      c,
    );
  });

  it('encrypts the text for the recipient and the sender, and keeps subject and addresses', async () => {
    const out = await protectContent(
      content(),
      { encrypt: true, sign: true },
      [entry('bob@vinette.test', bob.publicKey)],
      me.publicKey,
      meKey,
    );
    expect(out.text).toContain('BEGIN PGP MESSAGE');
    expect(out.text).not.toContain('secret');
    expect(out.html).toBeNull();
    expect(out.subject).toBe('Plans');
    expect(out.to).toEqual(content().to);
    expect(await decryptMessage(out.text!, bobKey, [me.publicKey])).toMatchObject({
      text: 'The secret text',
      signature: 'good',
    });
    expect((await decryptMessage(out.text!, meKey, [])).text).toBe('The secret text');
  });

  it('makes text of a formatted body before encrypting it', async () => {
    const out = await protectContent(
      content({ text: null, html: '<p>Hello <b>Bob</b></p><p>Bye</p>' }),
      { encrypt: true, sign: false },
      [entry('bob@vinette.test', bob.publicKey)],
      me.publicKey,
      undefined,
    );
    expect((await decryptMessage(out.text!, bobKey, [])).text).toBe('Hello Bob\nBye');
  });

  it('refuses to encrypt when a recipient has no key', async () => {
    const c = content({ cc: [{ name: '', address: 'carol@vinette.test' }] });
    expect(missingKeys([...c.to!, ...c.cc!], [entry('bob@vinette.test', bob.publicKey)])).toEqual([
      'carol@vinette.test',
    ]);
    await expect(
      protectContent(
        c,
        { encrypt: true, sign: false },
        [entry('bob@vinette.test', bob.publicKey)],
        me.publicKey,
        undefined,
      ),
    ).rejects.toMatchObject({ kind: 'noKey' });
  });

  it('signs a message and leaves it readable', async () => {
    const out = await protectContent(
      content(),
      { encrypt: false, sign: true },
      [],
      me.publicKey,
      meKey,
    );
    expect(out.text).toContain('The secret text');
    expect(out.text).toContain('BEGIN PGP SIGNATURE');
    expect((await verifyCleartext(out.text!, [me.publicKey])).signature).toBe('good');
  });

  it('cannot sign without a key', async () => {
    await expect(
      protectContent(content(), { encrypt: false, sign: true }, [], me.publicKey, undefined),
    ).rejects.toMatchObject({ kind: 'noKey' });
  });
});
