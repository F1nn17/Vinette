import { useMemo } from 'react';
import { cn } from '@/shared/lib';
import { getBranding } from '@/shared/lib/branding';
import { useResolvedTheme } from '@/shared/theme';
import {
  buildFrameDocument,
  DEFAULT_FRAME_COLORS,
  type BodyFormat,
  type FrameColors,
} from './frame-document';

/**
 * What the frame is allowed. Scripts and the frame's own origin are never among them (AGENTS.md section 10): without
 * `allow-scripts` nothing in the mail can run, without `allow-same-origin` it cannot touch this page, its cookies or its
 * storage. Links open in a new tab (`allow-popups`) that is not itself sandboxed, so that the sites behind them work.
 */
export const FRAME_SANDBOX = 'allow-popups allow-popups-to-escape-sandbox';

function readColors(dark: boolean): FrameColors {
  if (typeof document === 'undefined') return DEFAULT_FRAME_COLORS;
  // On the light sheet of the dark theme the colors of the light theme are used: the tokens now are made for a dark screen.
  if (dark) return { ...DEFAULT_FRAME_COLORS, link: getBranding().accent };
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
  className?: string;
}

/**
 * Shows the body of a message in a sandboxed frame (the only way mail content is ever shown, AGENTS.md section 10). The
 * content goes in through `srcdoc` with its own CSP. Without scripts and without access to its document the page cannot
 * tell how tall the content is, so the frame fills the space it is given and scrolls inside it. It is a flex item of its
 * parent (`flex-1`), not `h-full`: a percentage height resolves to nothing when the parent's height comes from the flow, and
 * the frame then shrank to a strip with an empty space under it.
 */
export function MessageFrame({ title, body, format, className }: MessageFrameProps) {
  const dark = useResolvedTheme() === 'dark';
  const document_ = useMemo(
    () => buildFrameDocument(body, format, readColors(dark), dark),
    [body, format, dark],
  );
  return (
    <iframe
      title={title}
      sandbox={FRAME_SANDBOX}
      srcDoc={document_}
      referrerPolicy="no-referrer"
      className={cn(
        'block min-h-60 w-full flex-1 border-0 bg-transparent',
        dark && 'rounded-md',
        className,
      )}
    />
  );
}
