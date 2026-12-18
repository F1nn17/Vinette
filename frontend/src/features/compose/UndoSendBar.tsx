import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';

export interface UndoSendBarProps {
  /** How many seconds the message waits. */
  seconds: number;
  /** The user took the message back. */
  onCancel: () => void;
  /** The time is up: the message is to be sent. */
  onElapsed: () => void;
}

/**
 * "The message will be sent in 8 s — Undo" at the bottom of the screen (VIN-220). The message stays in the editor's hands until the time is up;
 * "Undo" gives the editor back. The count is for the eyes; a screen reader is told once, not every second. While it runs, leaving the page asks
 * first (the message is not out yet, but it is still among the drafts).
 */
export function UndoSendBar({ seconds, onCancel, onElapsed }: UndoSendBarProps) {
  const { t } = useTranslation();
  const [left, setLeft] = useState(seconds);
  const elapsed = useRef(onElapsed);
  useEffect(() => {
    elapsed.current = onElapsed;
  });

  useEffect(() => {
    const end = Date.now() + seconds * 1000;
    const tick = setInterval(() => setLeft(Math.max(0, Math.ceil((end - Date.now()) / 1000))), 250);
    const done = setTimeout(() => elapsed.current(), seconds * 1000);
    const onLeave = (e: BeforeUnloadEvent) => e.preventDefault();
    window.addEventListener('beforeunload', onLeave);
    return () => {
      clearInterval(tick);
      clearTimeout(done);
      window.removeEventListener('beforeunload', onLeave);
    };
  }, [seconds]);

  return (
    <div className="pointer-events-none fixed inset-x-0 bottom-6 z-50 flex justify-center px-4 max-md:bottom-24">
      <div
        role="status"
        className="pointer-events-auto flex w-max max-w-full items-center gap-3 rounded-md bg-ink py-2 pr-2 pl-4 text-base text-surface shadow-card"
      >
        <p className="min-w-0 flex-1 py-1">
          <span className="sr-only">{t('compose.undo.pending', { seconds })}</span>
          <span aria-hidden>{t('compose.undo.pending', { seconds: left })}</span>
        </p>
        <button
          type="button"
          autoFocus
          onClick={onCancel}
          className="min-h-10 shrink-0 rounded-xs px-2 font-semibold underline underline-offset-2 hover:bg-surface/15 focus-visible:outline-2 focus-visible:outline-surface max-md:min-h-11"
        >
          {t('compose.undo.cancel')}
        </button>
      </div>
    </div>
  );
}
