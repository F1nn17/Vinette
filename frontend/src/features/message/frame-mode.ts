import type { BodyFormat, FrameMode } from './frame-document';

// Which dark-theme mode suits a message (VIN-253). A mail written for a white page is turned dark (`inverted`); a mail that is already dark, that has
// pictures behind its text, or that is mostly a picture would come out wrong when inverted, so it stays as written on a light sheet (`paper`).
// The frame has no scripts, so the choice is made here, on the body the server has already cleaned. It is read with `DOMParser` into an inert document
// (no script runs, no picture is fetched, nothing of it goes into the page) and only measured: the text of the mail is never inserted anywhere.

type Rgb = [number, number, number];

const NAMED: Record<string, Rgb> = {
  black: [0, 0, 0],
  white: [255, 255, 255],
  silver: [192, 192, 192],
  gray: [128, 128, 128],
  grey: [128, 128, 128],
  red: [255, 0, 0],
  maroon: [128, 0, 0],
  yellow: [255, 255, 0],
  olive: [128, 128, 0],
  lime: [0, 255, 0],
  green: [0, 128, 0],
  aqua: [0, 255, 255],
  teal: [0, 128, 128],
  blue: [0, 0, 255],
  navy: [0, 0, 128],
  fuchsia: [255, 0, 255],
  purple: [128, 0, 128],
  orange: [255, 165, 0],
  darkblue: [0, 0, 139],
  darkgray: [169, 169, 169],
  darkgrey: [169, 169, 169],
  lightgray: [211, 211, 211],
  lightgrey: [211, 211, 211],
};

/** The color a CSS value stands for (`#rgb`, `#rrggbb`, `rgb()`, a basic name), or null: transparent, `inherit`, anything not understood. */
export function parseColor(value: string): Rgb | null {
  const v = value.trim().toLowerCase();
  let m = /^#([0-9a-f]{3})$/.exec(v);
  if (m) return [...m[1]!].map((c) => parseInt(c + c, 16)) as Rgb;
  m = /^#([0-9a-f]{6})(?:[0-9a-f]{2})?$/.exec(v);
  if (m) return [0, 2, 4].map((i) => parseInt(m![1]!.slice(i, i + 2), 16)) as Rgb;
  m =
    /^rgba?\(\s*(\d{1,3})\s*[, ]\s*(\d{1,3})\s*[, ]\s*(\d{1,3})\s*(?:[,/]\s*([\d.]+%?)\s*)?\)$/.exec(
      v,
    );
  if (m) {
    const alpha =
      m[4] === undefined ? 1 : m[4].endsWith('%') ? parseFloat(m[4]) / 100 : parseFloat(m[4]);
    return alpha < 0.5 ? null : ([m[1], m[2], m[3]].map((c) => Math.min(255, Number(c))) as Rgb);
  }
  return NAMED[v] ?? null;
}

/** WCAG relative luminance, 0 (black) to 1 (white). */
export function luminance([r, g, b]: Rgb): number {
  const lin = (c: number) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
}

/** The value of a CSS property in an inline style (`color` does not match `background-color`), or null. */
function styleValue(style: string, property: string): string | null {
  const m = new RegExp(`(?:^|;)\\s*${property}\\s*:\\s*([^;]+)`, 'i').exec(style);
  return m ? m[1]!.trim() : null;
}

/** The background an element declares (`bgcolor`, `background-color`, or a color in the `background` shorthand), or null. */
function declaredBackground(el: Element): Rgb | null {
  const style = el.getAttribute('style') ?? '';
  const own =
    styleValue(style, 'background-color') ??
    styleValue(style, 'background')
      ?.split(/\s+(?![^(]*\))/)
      .find((part) => parseColor(part)) ??
    el.getAttribute('bgcolor');
  return own ? parseColor(own) : null;
}

function hasBackgroundPicture(el: Element): boolean {
  if (el.hasAttribute('background')) return true;
  const style = el.getAttribute('style') ?? '';
  return /background(?:-image)?\s*:[^;]*url\(/i.test(style);
}

function declaredText(el: Element): Rgb | null {
  const own = styleValue(el.getAttribute('style') ?? '', 'color') ?? el.getAttribute('color');
  return own ? parseColor(own) : null;
}

/** How dark a declared background must be to count as a dark design, and how light a declared text must be to ask for a dark page. */
const DARK_BACKGROUND = 0.2;
const LIGHT_TEXT = 0.6;
/** Only the outer layers of the layout say what the page is; deeper boxes are the bands and buttons of it. */
const OUTER_DEPTH = 4;

export function chooseFrameMode(body: string, format: BodyFormat): FrameMode {
  if (format === 'text' || typeof DOMParser === 'undefined') return 'inverted';
  const doc = new DOMParser().parseFromString(body, 'text/html');
  const root = doc.body;

  // A picture behind the text: the filter turns the text, not the picture, and the two no longer go together.
  if ([root, ...root.querySelectorAll('[background], [style]')].some(hasBackgroundPicture))
    return 'paper';

  // A mail that is mostly a picture (a poster, a scan, a card) has nothing to turn.
  const text = (root.textContent ?? '').replace(/\s+/g, ' ').trim();
  if (text.length < 80 && root.querySelector('img') !== null) return 'paper';

  // The first background that the outer layers of the layout declare is the page of the mail.
  let page: Rgb | null = declaredBackground(doc.documentElement) ?? declaredBackground(root);
  if (!page) {
    const outer = [
      ...root.querySelectorAll('table, td, div, center, section, article, main, body'),
    ];
    for (const el of outer) {
      let depth = 0;
      for (let p = el.parentElement; p && p !== root; p = p.parentElement) depth++;
      if (depth > OUTER_DEPTH) continue;
      page = declaredBackground(el);
      if (page) break;
    }
  }
  if (page) return luminance(page) < DARK_BACKGROUND ? 'paper' : 'inverted';

  // No page color at all, but light text: the mail was written for a dark page that the sender expected to be there.
  for (const el of root.querySelectorAll('[style], font')) {
    const color = declaredText(el);
    if (color && luminance(color) > LIGHT_TEXT && (el.textContent ?? '').trim().length >= 20)
      return 'paper';
  }
  return 'inverted';
}
