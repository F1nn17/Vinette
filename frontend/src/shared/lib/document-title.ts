import { useEffect, useId } from 'react';
import { getBranding } from './branding';

// The title of the browser tab names the screen (WCAG 2.4.2): "Inbox — Vinette", "Settings — Vinette". A single-page application does not
// load a page when the screen changes, so without this the title stays the same and a screen reader or a list of tabs says nothing new.

interface Entry {
  title: string;
  priority: number;
}

const entries = new Map<string, Entry>();
let unread = 0;

function apply(): void {
  let best: Entry | undefined;
  for (const entry of entries.values()) {
    if (!best || entry.priority >= best.priority) best = entry;
  }
  const brand = getBranding().name;
  const name = best ? `${best.title} — ${brand}` : brand;
  // The number of unread messages in the inbox goes in front, so that a tab in the background shows that there is mail (VIN-230).
  document.title = unread > 0 ? `(${unread > 99 ? '99+' : unread}) ${name}` : name;
}

/**
 * Names the screen in the title of the tab while the component is shown. When several are shown at once (the list and an open message), the
 * one with the higher priority wins (the message, 1, over its folder, 0); when none is shown the title is the name of the product.
 */
export function useDocumentTitle(title: string | null | undefined, priority = 0): void {
  const id = useId();
  useEffect(() => {
    if (!title) return undefined;
    entries.set(id, { title, priority });
    apply();
    return () => {
      entries.delete(id);
      apply();
    };
  }, [id, title, priority]);
}

/** Puts the number of unread messages of the inbox in front of the title of the tab while the component is shown. */
export function useUnreadInTitle(count: number): void {
  useEffect(() => {
    unread = Math.max(0, count);
    apply();
    return () => {
      unread = 0;
      apply();
    };
  }, [count]);
}
