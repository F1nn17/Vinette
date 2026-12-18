/** The ready times of the "Snooze" window (local time of the user). */
export type SnoozePreset = 'later' | 'tomorrow' | 'weekend' | 'nextWeek';

export const PRESETS: SnoozePreset[] = ['later', 'tomorrow', 'weekend', 'nextWeek'];

const at = (date: Date, hour: number): Date => {
  const copy = new Date(date);
  copy.setHours(hour, 0, 0, 0);
  return copy;
};

const addDays = (date: Date, days: number): Date => {
  const copy = new Date(date);
  copy.setDate(copy.getDate() + days);
  return copy;
};

/**
 * The moment a preset stands for, counted from `now`: "later" is in three hours (on the hour), "tomorrow" is tomorrow at 8,
 * "weekend" is the coming Saturday at 9 (the next one when it is already Saturday or Sunday), "next week" is the coming Monday at 8
 * (always after today).
 */
export function presetTime(preset: SnoozePreset, now: Date): Date {
  switch (preset) {
    case 'later': {
      const target = new Date(now.getTime() + 3 * 60 * 60 * 1000);
      target.setMinutes(0, 0, 0);
      return target.getTime() > now.getTime()
        ? target
        : new Date(target.getTime() + 60 * 60 * 1000);
    }
    case 'tomorrow':
      return at(addDays(now, 1), 8);
    case 'weekend': {
      const day = now.getDay(); // 0 is Sunday
      const ahead = day === 6 ? 7 : (6 - day + 7) % 7;
      return at(addDays(now, ahead === 0 ? 7 : ahead), 9);
    }
    case 'nextWeek': {
      const day = now.getDay();
      const ahead = ((8 - day) % 7) + (day === 1 ? 7 : 0);
      return at(addDays(now, ahead === 0 ? 7 : ahead), 8);
    }
  }
}

/** A value of the browser's `datetime-local` field (`2026-12-20T09:30`) as a moment, or null if it is not one. */
export function parseLocal(value: string): Date | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})$/.exec(value);
  if (!m) return null;
  const date = new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]), Number(m[4]), Number(m[5]));
  return Number.isNaN(date.getTime()) ? null : date;
}

/** The value for a `datetime-local` field (local time, to the minute). */
export function toLocalInput(date: Date): string {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/** The days a reminder can be set for. */
export const REMINDER_DAYS = [1, 2, 3, 5, 7, 14] as const;
