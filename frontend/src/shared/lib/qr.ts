/**
 * A QR code encoder (ISO/IEC 18004), written here so that the application needs no library for it (VIN-245): byte mode, error correction level M,
 * versions 1 to 10 (up to 213 bytes: enough for the `otpauth://` address of the authenticator app). Nothing leaves the browser: the text is turned into
 * modules here and drawn by `QrCode`.
 */

/** Per version (1..10), level M: error correction codewords per block, and the blocks as [count, data codewords] pairs. */
const BLOCKS_M: readonly { ec: number; groups: readonly (readonly [number, number])[] }[] = [
  { ec: 10, groups: [[1, 16]] },
  { ec: 16, groups: [[1, 28]] },
  { ec: 26, groups: [[1, 44]] },
  { ec: 18, groups: [[2, 32]] },
  { ec: 24, groups: [[2, 43]] },
  { ec: 16, groups: [[4, 27]] },
  { ec: 18, groups: [[4, 31]] },
  {
    ec: 22,
    groups: [
      [2, 38],
      [2, 39],
    ],
  },
  {
    ec: 22,
    groups: [
      [3, 36],
      [2, 37],
    ],
  },
  {
    ec: 26,
    groups: [
      [4, 43],
      [1, 44],
    ],
  },
];

/** Centers of the alignment patterns, per version (1..10). */
const ALIGNMENT: readonly (readonly number[])[] = [
  [],
  [6, 18],
  [6, 22],
  [6, 26],
  [6, 30],
  [6, 34],
  [6, 22, 38],
  [6, 24, 42],
  [6, 26, 46],
  [6, 28, 50],
];

export const MAX_VERSION = BLOCKS_M.length;

const dataCodewords = (version: number): number =>
  BLOCKS_M[version - 1]!.groups.reduce((sum, [count, size]) => sum + count * size, 0);

/** How many bytes fit in the biggest version. */
export const MAX_BYTES = dataCodewords(MAX_VERSION) - 3; // mode and length (3 bytes at version 10), at most

// ---- Reed–Solomon over GF(256), polynomial 0x11d ------------------------------------------------------------------------------------------------

const EXP = new Uint8Array(512);
const LOG = new Uint8Array(256);
{
  let x = 1;
  for (let i = 0; i < 255; i++) {
    EXP[i] = x;
    LOG[x] = i;
    x <<= 1;
    if (x & 0x100) x ^= 0x11d;
  }
  for (let i = 255; i < 512; i++) EXP[i] = EXP[i - 255]!;
}

const mul = (a: number, b: number): number => (a === 0 || b === 0 ? 0 : EXP[LOG[a]! + LOG[b]!]!);

function generator(degree: number): number[] {
  let poly = [1];
  for (let i = 0; i < degree; i++) {
    const next = new Array<number>(poly.length + 1).fill(0);
    for (let j = 0; j < poly.length; j++) {
      next[j] = next[j]! ^ poly[j]!;
      next[j + 1] = next[j + 1]! ^ mul(poly[j]!, EXP[i]!);
    }
    poly = next;
  }
  return poly;
}

function remainder(data: readonly number[], degree: number): number[] {
  const gen = generator(degree);
  const out = new Array<number>(degree).fill(0);
  for (const byte of data) {
    const factor = byte ^ out[0]!;
    out.shift();
    out.push(0);
    for (let i = 0; i < degree; i++) out[i] = out[i]! ^ mul(gen[i + 1]!, factor);
  }
  return out;
}

// ---- The bit stream -----------------------------------------------------------------------------------------------------------------------------

function utf8(text: string): number[] {
  return [...new TextEncoder().encode(text)];
}

function pickVersion(length: number): number {
  for (let v = 1; v <= MAX_VERSION; v++) {
    const countBits = v < 10 ? 8 : 16;
    if (4 + countBits + length * 8 <= dataCodewords(v) * 8) return v;
  }
  throw new RangeError('The text is too long for a QR code of this encoder.');
}

function codewords(bytes: readonly number[], version: number): number[] {
  const capacity = dataCodewords(version) * 8;
  const bits: number[] = [];
  const push = (value: number, count: number) => {
    for (let i = count - 1; i >= 0; i--) bits.push((value >>> i) & 1);
  };
  push(0b0100, 4); // byte mode
  push(bytes.length, version < 10 ? 8 : 16);
  for (const b of bytes) push(b, 8);
  push(0, Math.min(4, capacity - bits.length)); // terminator
  while (bits.length % 8 !== 0) bits.push(0);
  const out: number[] = [];
  for (let i = 0; i < bits.length; i += 8) {
    out.push(bits.slice(i, i + 8).reduce((acc, bit) => (acc << 1) | bit, 0));
  }
  for (let pad = 0xec; out.length < dataCodewords(version); pad = pad === 0xec ? 0x11 : 0xec)
    out.push(pad);
  return out;
}

/** The data cut into blocks, each with its error correction, and the blocks interleaved. */
function interleave(data: readonly number[], version: number): number[] {
  const { ec, groups } = BLOCKS_M[version - 1]!;
  const blocks: { data: number[]; ec: number[] }[] = [];
  let at = 0;
  for (const [count, size] of groups) {
    for (let i = 0; i < count; i++) {
      const part = data.slice(at, at + size);
      at += size;
      blocks.push({ data: part, ec: remainder(part, ec) });
    }
  }
  const out: number[] = [];
  const longest = Math.max(...blocks.map((b) => b.data.length));
  for (let i = 0; i < longest; i++)
    for (const b of blocks) if (i < b.data.length) out.push(b.data[i]!);
  for (let i = 0; i < ec; i++) for (const b of blocks) out.push(b.ec[i]!);
  return out;
}

// ---- The matrix ---------------------------------------------------------------------------------------------------------------------------------

type Matrix = boolean[][];

const MASKS: readonly ((row: number, col: number) => boolean)[] = [
  (r, c) => (r + c) % 2 === 0,
  (r) => r % 2 === 0,
  (_, c) => c % 3 === 0,
  (r, c) => (r + c) % 3 === 0,
  (r, c) => (Math.floor(r / 2) + Math.floor(c / 3)) % 2 === 0,
  (r, c) => ((r * c) % 2) + ((r * c) % 3) === 0,
  (r, c) => (((r * c) % 2) + ((r * c) % 3)) % 2 === 0,
  (r, c) => (((r + c) % 2) + ((r * c) % 3)) % 2 === 0,
];

/** BCH-protected format bits for level M (bits 00) and the mask. */
function formatBits(mask: number): number {
  const data = (0b00 << 3) | mask;
  let rem = data;
  for (let i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >>> 9) * 0x537);
  return ((data << 10) | rem) ^ 0x5412;
}

function versionBits(version: number): number {
  let rem = version;
  for (let i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >>> 11) * 0x1f25);
  return (version << 12) | rem;
}

interface Layout {
  size: number;
  modules: Matrix;
  /** Modules that belong to the pattern (finders, timing, alignment, format, version): data does not go there, and masks do not touch them. */
  reserved: boolean[][];
}

function layout(version: number): Layout {
  const size = 17 + 4 * version;
  const modules: Matrix = Array.from({ length: size }, () => new Array<boolean>(size).fill(false));
  const reserved: boolean[][] = Array.from({ length: size }, () =>
    new Array<boolean>(size).fill(false),
  );
  const set = (r: number, c: number, dark: boolean) => {
    if (r < 0 || c < 0 || r >= size || c >= size) return;
    modules[r]![c] = dark;
    reserved[r]![c] = true;
  };

  const finder = (top: number, left: number) => {
    for (let r = -1; r <= 7; r++) {
      for (let c = -1; c <= 7; c++) {
        const ring = Math.max(Math.abs(r - 3), Math.abs(c - 3));
        set(top + r, left + c, r >= 0 && r <= 6 && c >= 0 && c <= 6 && ring !== 2);
      }
    }
  };
  finder(0, 0);
  finder(0, size - 7);
  finder(size - 7, 0);

  for (let i = 8; i < size - 8; i++) {
    set(6, i, i % 2 === 0);
    set(i, 6, i % 2 === 0);
  }

  const centers = ALIGNMENT[version - 1]!;
  const last = centers.length - 1;
  for (const [i, r] of centers.entries()) {
    for (const [j, c] of centers.entries()) {
      if ((i === 0 && j === 0) || (i === 0 && j === last) || (i === last && j === 0)) continue; // it would sit on a finder
      for (let dr = -2; dr <= 2; dr++) {
        for (let dc = -2; dc <= 2; dc++)
          set(r + dr, c + dc, Math.max(Math.abs(dr), Math.abs(dc)) !== 1);
      }
    }
  }

  // The places of the format bits (filled later) and the dark module.
  for (let i = 0; i < 9; i++) {
    reserved[8]![i] = true;
    reserved[i]![8] = true;
  }
  for (let i = 0; i < 8; i++) {
    reserved[8]![size - 1 - i] = true;
    reserved[size - 1 - i]![8] = true;
  }
  set(size - 8, 8, true);

  if (version >= 7) {
    const bits = versionBits(version);
    for (let i = 0; i < 18; i++) {
      const dark = ((bits >>> i) & 1) === 1;
      const a = Math.floor(i / 3);
      const b = (i % 3) + size - 11;
      set(a, b, dark);
      set(b, a, dark);
    }
  }
  return { size, modules, reserved };
}

function place(base: Layout, stream: readonly number[]): Matrix {
  const { size, modules, reserved } = base;
  const out = modules.map((row) => [...row]);
  let bit = 0;
  let upward = true;
  for (let right = size - 1; right >= 1; right -= 2) {
    if (right === 6) right = 5; // the vertical timing pattern has a column of its own
    for (let step = 0; step < size; step++) {
      const r = upward ? size - 1 - step : step;
      for (const c of [right, right - 1]) {
        if (reserved[r]![c]) continue;
        const byte = stream[bit >>> 3];
        out[r]![c] = byte !== undefined && ((byte >>> (7 - (bit & 7))) & 1) === 1;
        bit++;
      }
    }
    upward = !upward;
  }
  return out;
}

function withMask(base: Layout, placed: Matrix, mask: number): Matrix {
  const { size, reserved } = base;
  const out = placed.map((row) => [...row]);
  for (let r = 0; r < size; r++) {
    for (let c = 0; c < size; c++) {
      if (!reserved[r]![c] && MASKS[mask]!(r, c)) out[r]![c] = !out[r]![c];
    }
  }
  const bits = formatBits(mask);
  const dark = (i: number) => ((bits >>> i) & 1) === 1;
  // The format bits, twice: around the top-left finder, and split between the other two.
  for (let i = 0; i < 6; i++) out[i]![8] = dark(i);
  out[7]![8] = dark(6);
  out[8]![8] = dark(7);
  out[8]![7] = dark(8);
  for (let i = 9; i < 15; i++) out[8]![14 - i] = dark(i);
  for (let i = 0; i < 8; i++) out[8]![size - 1 - i] = dark(i);
  for (let i = 8; i < 15; i++) out[size - 15 + i]![8] = dark(i);
  return out;
}

/** The penalty of ISO 18004 (runs, 2×2 blocks, finder-like patterns, balance): the mask with the least is the one most easily read. */
function penalty(m: Matrix): number {
  const size = m.length;
  let score = 0;
  const lines = (get: (i: number, j: number) => boolean) => {
    for (let i = 0; i < size; i++) {
      let run = 1;
      for (let j = 1; j < size; j++) {
        if (get(i, j) === get(i, j - 1)) {
          run++;
          if (run === 5) score += 3;
          else if (run > 5) score++;
        } else run = 1;
      }
      for (let j = 0; j + 10 < size; j++) {
        const window = Array.from({ length: 11 }, (_, k) => (get(i, j + k) ? 1 : 0)).join('');
        if (window === '10111010000' || window === '00001011101') score += 40;
      }
    }
  };
  lines((i, j) => m[i]![j]!);
  lines((i, j) => m[j]![i]!);
  for (let r = 0; r < size - 1; r++) {
    for (let c = 0; c < size - 1; c++) {
      const v = m[r]![c];
      if (v === m[r]![c + 1] && v === m[r + 1]![c] && v === m[r + 1]![c + 1]) score += 3;
    }
  }
  const dark = m.reduce((sum, row) => sum + row.filter(Boolean).length, 0);
  score += Math.floor(Math.abs((dark * 100) / (size * size) - 50) / 5) * 10;
  return score;
}

/** The modules of the QR code of `text` (UTF-8, level M); `true` is a dark module. Throws a `RangeError` when the text does not fit. */
export function encodeQr(text: string): boolean[][] {
  const bytes = utf8(text);
  const version = pickVersion(bytes.length);
  const stream = interleave(codewords(bytes, version), version);
  const base = layout(version);
  const placed = place(base, stream);
  let best: Matrix | null = null;
  let least = Infinity;
  for (let mask = 0; mask < 8; mask++) {
    const candidate = withMask(base, placed, mask);
    const score = penalty(candidate);
    if (score < least) {
      least = score;
      best = candidate;
    }
  }
  return best!;
}
