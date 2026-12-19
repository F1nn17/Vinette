import { beforeEach, describe, expect, it } from 'vitest';
import { readHiddenCalendars, writeHiddenCalendars } from './hidden-calendars';
import { lookOfIndex, looksOf } from './calendar-colors';

beforeEach(() => localStorage.clear());

describe('hidden calendars', () => {
  it('remembers which calendars were turned off', () => {
    expect(readHiddenCalendars()).toEqual([]);
    writeHiddenCalendars(['home', 'work']);
    expect(readHiddenCalendars()).toEqual(['home', 'work']);
    writeHiddenCalendars([]);
    expect(readHiddenCalendars()).toEqual([]);
    expect(localStorage.getItem('vinette.calendar.hidden')).toBeNull();
  });

  it('reads what was written by something else as nothing rather than failing', () => {
    localStorage.setItem('vinette.calendar.hidden', '{not json');
    expect(readHiddenCalendars()).toEqual([]);
    localStorage.setItem('vinette.calendar.hidden', JSON.stringify([1, 'a', null, 'b']));
    expect(readHiddenCalendars()).toEqual(['a', 'b']);
  });
});

describe('calendar looks', () => {
  it('gives each calendar of the list a look and starts over after the palette', () => {
    const looks = looksOf(['a', 'b', 'c', 'd', 'e']);
    expect(looks.get('a')).toBe(lookOfIndex(0));
    expect(looks.get('b')).not.toBe(looks.get('a'));
    expect(looks.get('e')).toBe(looks.get('a'));
  });
});
