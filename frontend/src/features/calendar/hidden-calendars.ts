const KEY = 'vinette.calendar.hidden';

/** The calendars the user turned off in this browser (their ids). */
export function readHiddenCalendars(): string[] {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(KEY) ?? '[]');
    return Array.isArray(parsed)
      ? parsed.filter((id): id is string => typeof id === 'string').slice(0, 100)
      : [];
  } catch {
    return [];
  }
}

export function writeHiddenCalendars(ids: readonly string[]): void {
  try {
    if (ids.length === 0) localStorage.removeItem(KEY);
    else localStorage.setItem(KEY, JSON.stringify(ids));
  } catch {
    // no storage: the choice lasts until the page is closed
  }
}
