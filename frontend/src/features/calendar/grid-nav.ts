import { addDays, addMonths, startOfWeek, type CalendarView } from './dates';

/**
 * Where a key takes the focus in the grid of days (VIN-268): the arrows go by a day (left, right) or a week (up, down; in the week view, which has the days in a
 * row, up and down stay where they are), Home and End to the first and the last day of the week, Page Up and Page Down to the same day a month (week) before and after.
 * Null for any other key.
 */
export function moveDay(key: string, from: Date, view: CalendarView): Date | null {
  switch (key) {
    case 'ArrowLeft':
      return addDays(from, -1);
    case 'ArrowRight':
      return addDays(from, 1);
    case 'ArrowUp':
      return view === 'month' ? addDays(from, -7) : null;
    case 'ArrowDown':
      return view === 'month' ? addDays(from, 7) : null;
    case 'Home':
      return startOfWeek(from);
    case 'End':
      return addDays(startOfWeek(from), 6);
    case 'PageUp':
      return view === 'month' ? addMonths(from, -1) : addDays(from, -7);
    case 'PageDown':
      return view === 'month' ? addMonths(from, 1) : addDays(from, 7);
    default:
      return null;
  }
}
