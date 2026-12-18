/** Colors of the frame's page; read from the design tokens of the application (the frame cannot see them). */
export interface FrameColors {
  text: string;
  link: string;
  muted: string;
  border: string;
  /** `inverted` mode: the color of the frame's canvas before the filter turns it (the screen's surface, inverted), so that the page and the screen match. */
  canvas?: string;
}

/**
 * How the page of a mail looks. `normal`: transparent, on the screen's own background (the light theme). `inverted`: the dark theme — the whole page is
 * inverted by the application (`filter: invert(1) hue-rotate(180deg)` on the frame, pictures turned back inside it), so a mail written for a white page
 * reads on the dark screen. `paper`: the dark theme with "show as it is": the mail on its own light sheet, with its colors as written.
 */
export type FrameMode = 'normal' | 'inverted' | 'paper';

/** The sheet of the `paper` mode. */
export const PAPER_BACKGROUND = '#ffffff';

/** The filter the frame is given in the `inverted` mode (the same one turns pictures back inside it). */
export const INVERT_FILTER = 'invert(1) hue-rotate(180deg)';

export const DEFAULT_FRAME_COLORS: FrameColors = {
  text: '#23262d',
  link: '#8e2043',
  muted: '#5f6570',
  border: '#e2e4e9',
};

/**
 * The policy inside the frame, on top of the frame's own sandbox: no scripts at all, no network except pictures that are
 * part of the page (`data:`), styles only inline (a mail styles itself), no forms, no `<base>`.
 */
export const FRAME_CSP = [
  "default-src 'none'",
  "script-src 'none'",
  'img-src data:',
  "style-src 'unsafe-inline'",
  "font-src 'none'",
  "connect-src 'none'",
  "media-src 'none'",
  "object-src 'none'",
  "frame-src 'none'",
  "base-uri 'none'",
  "form-action 'none'",
].join('; ');

export type BodyFormat = 'html' | 'text';

/**
 * The whole page shown in the frame: our policy and our base styles (15/1.65, DESIGN.md §5), then the mail's body.
 * `body` must already be cleaned on the server; this is the second layer, not the first.
 */
export function buildFrameDocument(
  body: string,
  format: BodyFormat,
  colors: FrameColors = DEFAULT_FRAME_COLORS,
  mode: FrameMode = 'normal',
): string {
  const paper = mode === 'paper';
  const width = format === 'text' ? 'max-width:68ch;' : '';
  return [
    '<!doctype html><html><head><meta charset="utf-8">',
    `<meta http-equiv="Content-Security-Policy" content="${FRAME_CSP}">`,
    '<meta name="viewport" content="width=device-width,initial-scale=1">',
    // The page of a mail is light whatever the theme of the application is.
    '<meta name="color-scheme" content="light">',
    '<base target="_blank">',
    `<style>
html{-webkit-text-size-adjust:100%${mode === 'inverted' && colors.canvas ? `;background:${colors.canvas}` : ''}}
body{margin:0;padding:${paper ? '16px 20px' : '0'};color:${colors.text};background:${paper ? PAPER_BACKGROUND : 'transparent'};font:15px/1.65 'Golos Text',system-ui,-apple-system,'Segoe UI',Roboto,sans-serif;overflow-wrap:anywhere;word-break:normal}
.mail{${width}}
a{color:${colors.link}}
img{max-width:100%;height:auto}
${mode === 'inverted' ? `img,video,picture,svg{filter:${INVERT_FILTER}}\n` : ''}
table{max-width:100%}
pre{white-space:pre-wrap}
blockquote{margin:0 0 0 4px;padding-left:12px;border-left:3px solid ${colors.border};color:${colors.muted}}
</style>`,
    '</head><body><div class="mail">',
    body,
    '</div></body></html>',
  ].join('');
}
