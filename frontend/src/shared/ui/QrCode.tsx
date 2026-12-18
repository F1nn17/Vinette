import { useMemo } from 'react';
import { cn } from '@/shared/lib';
import { encodeQr } from '@/shared/lib/qr';

export interface QrCodeProps {
  /** What the code says (UTF-8, up to 213 bytes). */
  value: string;
  /** What it is, for assistive technology (the code itself says nothing to them). */
  label: string;
  /** The side in pixels, with the quiet zone. */
  size?: number;
  className?: string;
}

/** The quiet zone a reader needs around a code, in modules. */
const QUIET = 4;

/**
 * A QR code drawn as one SVG path (VIN-245): dark modules on a light sheet, in both themes, with the quiet zone that readers need. It is made here from
 * `value` (no library, nothing sent anywhere). When the text does not fit, nothing is drawn.
 */
export function QrCode({ value, label, size = 192, className }: QrCodeProps) {
  const drawing = useMemo(() => {
    try {
      const modules = encodeQr(value);
      // Each run of dark modules in a row is one rectangle of the path.
      let path = '';
      for (const [r, row] of modules.entries()) {
        for (let c = 0; c < row.length; c++) {
          if (!row[c]) continue;
          let end = c;
          while (end + 1 < row.length && row[end + 1]) end++;
          path += `M${c + QUIET} ${r + QUIET}h${end - c + 1}v1h${-(end - c + 1)}z`;
          c = end;
        }
      }
      return { path, side: modules.length + QUIET * 2 };
    } catch {
      return null;
    }
  }, [value]);
  if (!drawing) return null;

  return (
    <svg
      role="img"
      aria-label={label}
      viewBox={`0 0 ${drawing.side} ${drawing.side}`}
      width={size}
      height={size}
      shapeRendering="crispEdges"
      className={cn('rounded-sm bg-qr-bg', className)}
    >
      <path d={drawing.path} className="fill-qr-fg" />
    </svg>
  );
}
