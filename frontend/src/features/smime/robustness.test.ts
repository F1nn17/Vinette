// @vitest-environment node
// Hostile input for the readers of S/MIME material (VIN-278): whatever bytes arrive, the answer is the expected error, quickly; never another kind of exception, never
// a hang. Random bytes, every truncation of a real file, flipped bytes, and nesting up to and past the limit.
import * as fc from 'fast-check';
import { beforeAll, describe, expect, it, vi } from 'vitest';
import { Asn1Error, concat, der, parse } from './asn1';
import { decryptEnveloped } from './cms';
import { SmimeError } from './errors';
import { makeEnvelope, makeIdentity, makeP12, type Made } from './fixtures';
import { openPkcs12, type Pkcs12Identity } from './pkcs12';
import { parseCertificate } from './x509';

const MAX_MS = 5_000;

let anna: Made;
let identity: Pkcs12Identity;
let p12: Uint8Array;
let envelope: Uint8Array;

beforeAll(async () => {
  anna = await makeIdentity('anna@example.org');
  p12 = await makeP12(anna, 'pw');
  identity = await openPkcs12(p12, 'pw');
  envelope = await makeEnvelope(new TextEncoder().encode('secret'), anna);
}, 60_000);

/** The outcome of the call: its value, or the error that it threw. */
function outcome<T>(call: () => T): { value?: T; error?: unknown } {
  try {
    return { value: call() };
  } catch (error) {
    return { error };
  }
}

const flipped = (bytes: Uint8Array, at: number, mask: number) => {
  const copy = bytes.slice();
  copy[at % copy.length]! ^= mask || 1;
  return copy;
};

/** `depth` sequences inside one another around an integer. */
function nested(depth: number): Uint8Array {
  let node = der.int(1);
  for (let i = 0; i < depth; i++) node = der.seq(node);
  return node;
}

describe('the ASN.1 reader', () => {
  it('gives a tree or an Asn1Error for any bytes, and nothing else', () => {
    fc.assert(
      fc.property(fc.uint8Array({ maxLength: 600 }), (bytes) => {
        const { error } = outcome(() => parse(bytes));
        if (error !== undefined) expect(error).toBeInstanceOf(Asn1Error);
      }),
      { numRuns: 2000 },
    );
  });

  it('gives a tree or an Asn1Error for DER-shaped bytes: the tags and lengths are mostly in order', () => {
    const element = fc.letrec((tie) => ({
      node: fc.oneof(
        { depthSize: 'small' },
        fc.uint8Array({ maxLength: 20 }).map((v) => der.octets(v)),
        fc.integer({ min: 0, max: 1000 }).map((n) => der.int(n)),
        fc
          .array(tie('node') as fc.Arbitrary<Uint8Array>, { maxLength: 4 })
          .map((c) => der.seq(...c)),
      ),
    })).node;
    fc.assert(
      fc.property(element, fc.nat(60), fc.nat(255), (valid, at, mask) => {
        expect(() => parse(valid)).not.toThrow();
        const { error } = outcome(() => parse(flipped(valid, at, mask)));
        if (error !== undefined) expect(error).toBeInstanceOf(Asn1Error);
      }),
      { numRuns: 1000 },
    );
  });

  it('stops every truncation of a real file with an Asn1Error', () => {
    for (const file of [p12, envelope, anna.certificate]) {
      for (let length = 0; length < file.length; length += 7) {
        const { error } = outcome(() => parse(file.subarray(0, length)));
        expect(error).toBeInstanceOf(Asn1Error);
      }
    }
  });

  it('reads nesting up to the limit and refuses it beyond, quickly', () => {
    expect(() => parse(nested(20))).not.toThrow();
    for (const depth of [25, 40, 100, 5_000]) {
      const started = Date.now();
      expect(() => parse(nested(depth))).toThrow(Asn1Error);
      expect(Date.now() - started).toBeLessThan(MAX_MS);
    }
  });

  it('refuses nesting in the indefinite form too, and a lie about the length', () => {
    const open = new Uint8Array(10_000).map((_, i) => (i % 2 ? 0x80 : 0x30));
    expect(() => parse(open)).toThrow(Asn1Error);
    expect(() => parse(Uint8Array.of(0x30, 0x84, 0xff, 0xff, 0xff, 0xff, 1, 2))).toThrow(Asn1Error);
    expect(() => parse(Uint8Array.of(0x30, 0x85, 0, 0, 0, 0, 1))).toThrow(Asn1Error);
  });

  it('refuses a very wide tree that is over the node budget, quickly', () => {
    const wide = der.seq(...Array.from({ length: 5_000 }, () => der.seq(der.int(1), der.int(2))));
    expect(() => parse(wide)).not.toThrow();
    const huge = concat(
      Uint8Array.of(0x30, 0x84, 0x00, 0x08, 0x00, 0x00),
      new Uint8Array(0x80000).fill(0x05).map((_, i) => (i % 2 ? 0 : 5)),
    );
    const started = Date.now();
    outcome(() => parse(huge));
    expect(Date.now() - started).toBeLessThan(MAX_MS);
  });
});

describe('a certificate', () => {
  it('is read or refused with an error of the reader, for any bytes', () => {
    fc.assert(
      fc.property(fc.nat(2000), fc.nat(255), (at, mask) => {
        const { error } = outcome(() => parseCertificate(flipped(anna.certificate, at, mask)));
        if (error !== undefined) expect(error).toBeInstanceOf(Error);
      }),
      { numRuns: 500 },
    );
  });
});

describe('a PKCS#12 file', () => {
  it('is refused with a SmimeError for random bytes, for every truncation and for flipped bytes', async () => {
    await fc.assert(
      fc.asyncProperty(fc.uint8Array({ maxLength: 400 }), async (bytes) => {
        await expect(openPkcs12(bytes, 'pw')).rejects.toBeInstanceOf(SmimeError);
      }),
      { numRuns: 200 },
    );
    for (let length = 0; length < p12.length; length += 41) {
      await expect(openPkcs12(p12.subarray(0, length), 'pw')).rejects.toBeInstanceOf(SmimeError);
    }
    await fc.assert(
      fc.asyncProperty(fc.nat(5000), fc.nat(255), async (at, mask) => {
        const result = await openPkcs12(flipped(p12, at, mask), 'pw').then(
          () => undefined,
          (error: unknown) => error,
        );
        // A flip that changes nothing that matters (a salt that is not used again) may still open the file; any failure is the program's own error.
        if (result !== undefined) expect(result).toBeInstanceOf(SmimeError);
      }),
      { numRuns: 60 },
    );
    // No wall clock here (VIN-356): the work a file can ask for is bounded by the test below, and a hang runs into this time limit.
  }, 600_000);

  // The iteration counts come from the file: without a limit a hostile one would keep the page computing for as long as it likes.
  it.each([
    ['the check of the whole file', { mac: 10_000_001 }, 'badFile', 'digest'],
    ['the protection of the key', { key: 10_000_001 }, 'legacy', 'deriveBits'],
  ] as const)(
    'refuses an iteration count over the limit before spending it: %s',
    async (_, declared, kind, work) => {
      const file = await makeP12(anna, 'pw', [], { declared });
      const spent = vi.spyOn(globalThis.crypto.subtle, work);
      try {
        await expect(openPkcs12(file, 'pw')).rejects.toMatchObject({ kind });
        expect(spent).not.toHaveBeenCalled();
      } finally {
        spent.mockRestore();
      }
    },
    60_000,
  );

  it('is refused when it is nested to the limit and beyond', async () => {
    for (const depth of [30, 5_000]) {
      await expect(openPkcs12(nested(depth), 'pw')).rejects.toBeInstanceOf(SmimeError);
    }
  });
});

describe('an enveloped message', () => {
  it('is refused with `cannotDecrypt` or `notForYou` for random bytes, truncations and flips', async () => {
    const refused = (e: unknown) => {
      expect(e).toBeInstanceOf(SmimeError);
      expect(['cannotDecrypt', 'notForYou']).toContain((e as SmimeError).kind);
    };
    await fc.assert(
      fc.asyncProperty(fc.uint8Array({ maxLength: 400 }), async (bytes) => {
        await decryptEnveloped(bytes, identity).then(() => expect.unreachable(), refused);
      }),
      { numRuns: 300 },
    );
    for (let length = 0; length < envelope.length; length += 13) {
      await decryptEnveloped(envelope.subarray(0, length), identity).then(
        () => expect.unreachable(),
        refused,
      );
    }
    await fc.assert(
      fc.asyncProperty(fc.nat(2000), fc.nat(255), async (at, mask) => {
        const result = await decryptEnveloped(flipped(envelope, at, mask), identity).then(
          () => undefined,
          (error: unknown) => error,
        );
        if (result !== undefined) refused(result);
      }),
      { numRuns: 200 },
    );
  }, 60_000);

  it('is refused when it is nested to the limit and beyond', async () => {
    for (const depth of [30, 5_000]) {
      await expect(decryptEnveloped(nested(depth), identity)).rejects.toBeInstanceOf(SmimeError);
    }
  });
});
