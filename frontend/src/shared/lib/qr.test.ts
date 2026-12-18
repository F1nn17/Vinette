import { encodeQr } from './qr';

// Checked against an independent decoder (jsQR) when it was written: this is what `https://example.org` must come out as.
const EXAMPLE = [
  '#######...#...#.#.#######',
  '#.....#......#.##.#.....#',
  '#.###.#.#.#.....#.#.###.#',
  '#.###.#.#.#.###...#.###.#',
  '#.###.#.####....#.#.###.#',
  '#.....#.#.##.###..#.....#',
  '#######.#.#.#.#.#.#######',
  '........##.#..#.#........',
  '#.#####....#......#####..',
  '..#.#..#####.#...#.#...#.',
  '#.#.###....#.####..#.#.##',
  '###.##..#.####.##.##....#',
  '.###..##...##.##.##.#.###',
  '######.#........#..#.#.#.',
  '#.#####.#..##..#..####.##',
  '#.###...#.##..#######...#',
  '#..##.#.#..#....#####.#..',
  '........###.#####...##...',
  '#######...#..##.#.#.#.###',
  '#.....#.#.#.##..#...##.#.',
  '#.###.#.#.#.#.#######.#.#',
  '#.###.#.##.....#.##.#####',
  '#.###.#.#####..#.....##.#',
  '#.....#..#.#..#.##.###..#',
  '#######.####.....########',
];

const rows = (matrix: boolean[][]) => matrix.map((r) => r.map((b) => (b ? '#' : '.')).join(''));

describe('encodeQr', () => {
  it('draws a known text the way a reader decoded it', () => {
    expect(rows(encodeQr('https://example.org'))).toEqual(EXAMPLE);
  });

  it('grows with the text: version 1 is 21 modules, each version adds 4', () => {
    expect(encodeQr('a')).toHaveLength(21);
    expect(encodeQr('x'.repeat(17))).toHaveLength(25);
    expect(encodeQr('x'.repeat(213))).toHaveLength(57); // the longest text that fits: version 10
  });

  it('puts a finder pattern in three corners', () => {
    const m = encodeQr('otpauth://totp/x');
    const n = m.length;
    for (const [top, left] of [
      [0, 0],
      [0, n - 7],
      [n - 7, 0],
    ] as const) {
      expect(m[top]![left]).toBe(true);
      expect(m[top + 3]![left + 3]).toBe(true);
      expect(m[top + 1]![left + 1]).toBe(false);
    }
  });

  it('counts the bytes of UTF-8, not the letters', () => {
    expect(encodeQr('я'.repeat(17))).toHaveLength(encodeQr('x'.repeat(34)).length);
  });

  it('refuses a text that does not fit, and gives the same picture for the same text', () => {
    expect(() => encodeQr('x'.repeat(214))).toThrow(RangeError);
    expect(encodeQr('same')).toEqual(encodeQr('same'));
  });
});
