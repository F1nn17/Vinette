import { useMemo } from 'react';
import { cn } from '@/shared/lib';
import { getBranding } from '@/shared/lib/branding';
import { useResolvedTheme } from '@/shared/theme';
import {
  buildFrameDocument,
  DEFAULT_FRAME_COLORS,
  INVERT_FILTER,
  type BodyFormat,
  type FrameColors,
  type FrameMode,
} from './frame-document';
import { chooseFrameMode } from './frame-mode';

/**
 * What the frame is allowed. Scripts and the frame's own origin are never among them (AGENTS.md section 10): without
 * `allow-scripts` nothing in the mail can run, without `allow-same-origin` it cannot touch this page, its cookies or its
 * storage. Links open in a new tab (`allow-popups`) that is not itself sandboxed, so that the sites behind them work.
 */
export const FRAME_SANDBOX = 'allow-popups allow-popups-to-escape-sandbox';

/** `hue-rotate(180deg)` as the filter defines it. Turning by 180 degrees twice is a full turn, so this matrix is its own inverse. */
const HUE_180 = [
  [-0.574, 1.43, 0.144],
  [0.426, 0.43, 0.144],
  [0.426, 1.43, -0.856],
] as const;

/**
 * The color that `invert(1) hue-rotate(180deg)` turns into `hex` (`#rrggbb`), so that the canvas of the frame comes out as the surface of the screen:
 * `invert` comes first, so the answer is `1 - M·surface`, M being the matrix above.
 */
function invertedHex(hex: string): string {
  const m = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(hex);
  if (!m) return '#e5e3de';
  const surface = [m[1], m[2], m[3]].map((c) => parseInt(c!, 16) / 255);
  const channel = (row: readonly number[]) => {
    const turned = row.reduce((sum, k, i) => sum + k * surface[i]!, 0);
    return Math.round(Math.min(1, Math.max(0, 1 - turned)) * 255)
      .toString(16)
      .padStart(2, '0');
  };
  return `#${HUE_180.map(channel).join('')}`;
}

function readColors(dark: boolean): FrameColors {
  if (typeof document === 'undefined') return DEFAULT_FRAME_COLORS;
  // The page of a mail is written in the colors of the light theme and turned dark (or shown on a light sheet): the tokens now are made for a dark screen.
  if (dark) {
    const surface = getComputedStyle(document.documentElement).getPropertyValue('--surface').trim();
    return { ...DEFAULT_FRAME_COLORS, link: getBranding().accent, canvas: invertedHex(surface) };
  }
  const style = getComputedStyle(document.documentElement);
  const read = (name: string, fallback: string) => style.getPropertyValue(name).trim() || fallback;
  return {
    text: read('--text-body', DEFAULT_FRAME_COLORS.text),
    link: read('--accent', DEFAULT_FRAME_COLORS.link),
    muted: read('--muted', DEFAULT_FRAME_COLORS.muted),
    border: read('--border', DEFAULT_FRAME_COLORS.border),
  };
}

export interface MessageFrameProps {
  /** The name of the frame for assistive technology, e.g. the subject of the message. */
  title: string;
  /** The body as the server cleaned it. */
  body: string;
  /** `text` bodies get the reading width of DESIGN.md (68ch). */
  format: BodyFormat;
  /** In the dark theme: force the mail as it was written (true) or turned dark (false); without it the mode is chosen from the mail itself (VIN-253). */
  original?: boolean;
  className?: string;
}

/**
 * Shows the body of a message in a sandboxed frame (the only way mail content is ever shown, AGENTS.md section 10). The
 * content goes in through `srcdoc` with its own CSP. Without scripts and without access to its document the page cannot
 * tell how tall the content is, so the frame fills the space it is given and scrolls inside it. It is a flex item of its
 * parent (`flex-1`), not `h-full`: a percentage height resolves to nothing when the parent's height comes from the flow, and
 * the frame then shrank to a strip with an empty space under it.
 */
export function MessageFrame({ title, body, format, original, className }: MessageFrameProps) {
  const dark = useResolvedTheme() === 'dark';
  const automatic = useMemo(
    () => (dark && original === undefined ? chooseFrameMode(body, format) : 'inverted'),
    [body, format, dark, original],
  );
  const mode: FrameMode = !dark
    ? 'normal'
    : (original ?? automatic === 'paper')
      ? 'paper'
      : 'inverted';
  const document_ = useMemo(
    () => buildFrameDocument(body, format, readColors(dark), mode),
    [body, format, dark, mode],
  );
  return (
    <iframe
      title={title}
      sandbox={FRAME_SANDBOX}
      srcDoc={document_}
      referrerPolicy="no-referrer"
      style={mode === 'inverted' ? { filter: INVERT_FILTER } : undefined}
      className={cn(
        'block min-h-60 w-full flex-1 border-0 bg-transparent',
        dark && 'rounded-md',
        className,
      )}
    />
  );
}
