import { useEffect, useRef, useState, type KeyboardEvent } from 'react';
import { dateKey, isSameDay, type CalendarView } from './dates';
import { moveDay } from './grid-nav';

/**
 * The keyboard of a grid of days (VIN-268): one day holds the focus (the others are left out of the tab order, so that Tab does not walk through forty-two
 * days), and the arrows, Home, End, Page Up and Page Down move it. A day the grid does not show is reached by asking the screen to move to it (`onMove`); the focus
 * follows once the new period is on the screen. `date` is the day the screen is on: the focus starts there, and goes there again when it changes.
 */
export function useDayFocus(
  view: CalendarView,
  date: Date,
  days: Date[],
  onMove: (day: Date) => void,
) {
  const [focus, setFocus] = useState(date);
  const [seen, setSeen] = useState(date.getTime());
  const pending = useRef<string | null>(null);

  // The screen moved to another day (the buttons of the panel, the address): the focus goes there too.
  if (seen !== date.getTime()) {
    setSeen(date.getTime());
    setFocus(date);
  }

  useEffect(() => {
    if (pending.current === null) return;
    // There is one grid of days on the screen, so the day is found by its mark.
    const target = document.querySelector<HTMLElement>(`[data-day="${pending.current}"]`);
    if (target) {
      target.focus();
      pending.current = null;
    }
  });

  const onKeyDown = (event: KeyboardEvent) => {
    if (event.altKey || event.ctrlKey || event.metaKey) return;
    const target = moveDay(event.key, focus, view);
    if (!target) return;
    event.preventDefault();
    pending.current = dateKey(target);
    if (days.some((d) => isSameDay(d, target))) setFocus(target);
    else onMove(target);
  };

  return {
    /** Whether this day is the one that holds the focus (tab index 0). */
    isFocus: (day: Date) => isSameDay(day, focus),
    onKeyDown,
  };
}
