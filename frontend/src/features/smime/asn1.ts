// A small ASN.1 reader (BER, so that what mail programs produce is read too: indefinite lengths and constructed octet strings) and writer (DER) for S/MIME
// (VIN-270). It reads untrusted input (a message from anybody), so it is strict about sizes and depth and throws `Asn1Error` for anything it does not understand.

export class Asn1Error extends Error {
  constructor(message = 'bad ASN.1') {
    super(message);
    this.name = 'Asn1Error';
  }
}

export interface Asn1 {
  /** 0 universal, 1 application, 2 context-specific, 3 private. */
  cls: number;
  tag: number;
  constructed: boolean;
  /** The whole element as read (tag, length, content). */
  raw: Uint8Array;
  /** The content bytes (for an indefinite length, up to the end-of-contents marker). */
  value: Uint8Array;
  children: Asn1[];
}

const MAX_DEPTH = 24;
const MAX_NODES = 200_000;

interface Budget {
  nodes: number;
}

function readElement(
  bytes: Uint8Array,
  start: number,
  depth: number,
  budget: Budget,
): { node: Asn1; end: number } {
  if (depth > MAX_DEPTH || ++budget.nodes > MAX_NODES) throw new Asn1Error('too deep or too big');
  let pos = start;
  if (pos >= bytes.length) throw new Asn1Error('truncated');
  const first = bytes[pos++]!;
  const cls = first >> 6;
  const constructed = (first & 0x20) !== 0;
  let tag = first & 0x1f;
  if (tag === 0x1f) {
    tag = 0;
    let more = true;
    let n = 0;
    while (more) {
      if (pos >= bytes.length || ++n > 4) throw new Asn1Error('bad tag');
      const b = bytes[pos++]!;
      tag = (tag << 7) | (b & 0x7f);
      more = (b & 0x80) !== 0;
    }
  }
  if (pos >= bytes.length) throw new Asn1Error('truncated');
  const lenByte = bytes[pos++]!;
  let length: number | null;
  if (lenByte < 0x80) {
    length = lenByte;
  } else if (lenByte === 0x80) {
    if (!constructed) throw new Asn1Error('indefinite length on a primitive');
    length = null;
  } else {
    const count = lenByte & 0x7f;
    if (count > 4 || pos + count > bytes.length) throw new Asn1Error('bad length');
    length = 0;
    for (let i = 0; i < count; i++) length = length * 256 + bytes[pos++]!;
  }
  const contentStart = pos;
  const children: Asn1[] = [];
  let contentEnd: number;
  let end: number;
  if (length === null) {
    let p = contentStart;
    for (;;) {
      if (p + 1 >= bytes.length) throw new Asn1Error('truncated');
      if (bytes[p] === 0 && bytes[p + 1] === 0) break;
      const child = readElement(bytes, p, depth + 1, budget);
      children.push(child.node);
      p = child.end;
    }
    contentEnd = p;
    end = p + 2;
  } else {
    contentEnd = contentStart + length;
    if (contentEnd > bytes.length) throw new Asn1Error('truncated');
    end = contentEnd;
    if (constructed) {
      let p = contentStart;
      while (p < contentEnd) {
        const child = readElement(bytes.subarray(0, contentEnd), p, depth + 1, budget);
        children.push(child.node);
        p = child.end;
      }
    }
  }
  return {
    node: {
      cls,
      tag,
      constructed,
      raw: bytes.subarray(start, end),
      value: bytes.subarray(contentStart, contentEnd),
      children,
    },
    end,
  };
}

/** Reads one element from the start of `bytes`; anything after it is ignored. */
export function parse(bytes: Uint8Array): Asn1 {
  return readElement(bytes, 0, 0, { nodes: 0 }).node;
}

export const isUniversal = (n: Asn1, tag: number) => n.cls === 0 && n.tag === tag;
export const isContext = (n: Asn1, tag: number) => n.cls === 2 && n.tag === tag;

export function expectSequence(n: Asn1 | undefined): Asn1 {
  if (!n || !isUniversal(n, 16) || !n.constructed) throw new Asn1Error('a sequence is expected');
  return n;
}

export function expectSet(n: Asn1 | undefined): Asn1 {
  if (!n || !isUniversal(n, 17) || !n.constructed) throw new Asn1Error('a set is expected');
  return n;
}

/** The bytes of an OCTET STRING, also when it is built of pieces (BER). */
export function octets(n: Asn1 | undefined): Uint8Array {
  if (!n || !isUniversal(n, 4)) throw new Asn1Error('octets are expected');
  return octetContent(n);
}

/** The content of an OCTET STRING, or of an implicitly tagged one (`[0] IMPLICIT`), built of pieces or not. */
export function octetContent(n: Asn1): Uint8Array {
  if (!n.constructed) return n.value;
  return concat(...n.children.map((c) => octetContent(c)));
}

export function oidOf(n: Asn1 | undefined): string {
  if (!n || !isUniversal(n, 6) || n.value.length === 0) throw new Asn1Error('an OID is expected');
  const parts: number[] = [];
  let value = 0;
  for (const b of n.value) {
    value = value * 128 + (b & 0x7f);
    if (value > 2 ** 40) throw new Asn1Error('bad OID');
    if ((b & 0x80) === 0) {
      if (parts.length === 0) {
        const first = Math.min(Math.floor(value / 40), 2);
        parts.push(first, value - first * 40);
      } else {
        parts.push(value);
      }
      value = 0;
    }
  }
  return parts.join('.');
}

export function bigIntOf(n: Asn1 | undefined): bigint {
  if (!n || !isUniversal(n, 2) || n.value.length === 0)
    throw new Asn1Error('an integer is expected');
  return bytesToBigInt(n.value);
}

export function intOf(n: Asn1 | undefined): number {
  const v = bigIntOf(n);
  if (v > BigInt(Number.MAX_SAFE_INTEGER)) throw new Asn1Error('integer too large');
  return Number(v);
}

export function bytesToBigInt(bytes: Uint8Array): bigint {
  let v = 0n;
  for (const b of bytes) v = (v << 8n) | BigInt(b);
  return v;
}

/** An integer's bytes without the sign padding: what two serial numbers or moduli are compared by. */
export function magnitude(bytes: Uint8Array): Uint8Array {
  let i = 0;
  while (i < bytes.length - 1 && bytes[i] === 0) i++;
  return bytes.subarray(i);
}

export function bytesEqual(a: Uint8Array, b: Uint8Array): boolean {
  if (a.length !== b.length) return false;
  for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
  return true;
}

export function concat(...parts: Uint8Array[]): Uint8Array {
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let at = 0;
  for (const p of parts) {
    out.set(p, at);
    at += p.length;
  }
  return out;
}

// ---- writer (DER) ----

function lengthBytes(n: number): Uint8Array {
  if (n < 0x80) return Uint8Array.of(n);
  const bytes: number[] = [];
  for (let v = n; v > 0; v = Math.floor(v / 256)) bytes.unshift(v % 256);
  return Uint8Array.of(0x80 | bytes.length, ...bytes);
}

export function tlv(identifier: number, content: Uint8Array): Uint8Array {
  return concat(Uint8Array.of(identifier), lengthBytes(content.length), content);
}

export const der = {
  seq: (...items: Uint8Array[]) => tlv(0x30, concat(...items)),
  set: (...items: Uint8Array[]) => tlv(0x31, concat(...items)),
  /** A SET OF with its members in the order DER wants (by their bytes). */
  setOf: (...items: Uint8Array[]) =>
    tlv(
      0x31,
      concat(
        ...[...items].sort((a, b) => {
          const n = Math.min(a.length, b.length);
          for (let i = 0; i < n; i++) if (a[i] !== b[i]) return a[i]! - b[i]!;
          return a.length - b.length;
        }),
      ),
    ),
  int: (value: number | bigint) => {
    let v = BigInt(value);
    const bytes: number[] = [];
    do {
      bytes.unshift(Number(v & 0xffn));
      v >>= 8n;
    } while (v > 0n);
    if (bytes[0]! & 0x80) bytes.unshift(0);
    return tlv(0x02, Uint8Array.from(bytes));
  },
  octets: (bytes: Uint8Array) => tlv(0x04, bytes),
  null: () => Uint8Array.of(0x05, 0x00),
  oid: (dotted: string) => {
    const parts = dotted.split('.').map(Number);
    const out: number[] = [parts[0]! * 40 + parts[1]!];
    for (const part of parts.slice(2)) {
      const chunk: number[] = [part & 0x7f];
      for (let v = Math.floor(part / 128); v > 0; v = Math.floor(v / 128))
        chunk.unshift((v & 0x7f) | 0x80);
      out.push(...chunk);
    }
    return tlv(0x06, Uint8Array.from(out));
  },
  utf8: (text: string) => tlv(0x0c, new TextEncoder().encode(text)),
  utcTime: (date: Date) => {
    const p = (n: number) => String(n).padStart(2, '0');
    const text = `${p(date.getUTCFullYear() % 100)}${p(date.getUTCMonth() + 1)}${p(date.getUTCDate())}${p(date.getUTCHours())}${p(date.getUTCMinutes())}${p(date.getUTCSeconds())}Z`;
    return tlv(0x17, new TextEncoder().encode(text));
  },
  /** An explicit or constructed context-specific element `[tag]`. */
  context: (tag: number, ...items: Uint8Array[]) => tlv(0xa0 | tag, concat(...items)),
};
