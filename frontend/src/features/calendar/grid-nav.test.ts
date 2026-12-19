import { moveDay } from './grid-nav';

// The 16th of December 2026 is a Wednesday; the week starts on Monday.
const wed = new Date(2026, 11, 16);
const key = (d: Date | null) =>
  d ? `${d.getFullYear()}-${d.getMonth() + 1}-${d.getDate()}` : null;

describe('moving about the grid of days', () => {
  it('goes by a day with left and right, by a week with up and down in the month', () => {
    expect(key(moveDay('ArrowLeft', wed, 'month'))).toBe('2026-12-15');
    expect(key(moveDay('ArrowRight', wed, 'month'))).toBe('2026-12-17');
    expect(key(moveDay('ArrowUp', wed, 'month'))).toBe('2026-12-9');
    expect(key(moveDay('ArrowDown', wed, 'month'))).toBe('2026-12-23');
  });

  it('crosses the end of a month and of a year', () => {
    expect(key(moveDay('ArrowRight', new Date(2026, 11, 31), 'month'))).toBe('2027-1-1');
    expect(key(moveDay('ArrowLeft', new Date(2026, 0, 1), 'month'))).toBe('2025-12-31');
    expect(key(moveDay('ArrowDown', new Date(2026, 11, 28), 'month'))).toBe('2027-1-4');
  });

  it('leaves up and down alone in the week, where the days lie in a row', () => {
    expect(moveDay('ArrowUp', wed, 'week')).toBeNull();
    expect(moveDay('ArrowDown', wed, 'week')).toBeNull();
  });

  it('goes to the first and the last day of the week with Home and End', () => {
    expect(key(moveDay('Home', wed, 'month'))).toBe('2026-12-14');
    expect(key(moveDay('End', wed, 'month'))).toBe('2026-12-20');
    expect(key(moveDay('Home', new Date(2026, 11, 20), 'week'))).toBe('2026-12-14');
  });

  it('goes a month or a week with Page Up and Page Down, keeping the day of the month where there is one', () => {
    expect(key(moveDay('PageDown', wed, 'month'))).toBe('2027-1-16');
    expect(key(moveDay('PageUp', wed, 'month'))).toBe('2026-11-16');
    expect(key(moveDay('PageDown', new Date(2026, 0, 31), 'month'))).toBe('2026-2-28');
    expect(key(moveDay('PageDown', wed, 'week'))).toBe('2026-12-23');
    expect(key(moveDay('PageUp', wed, 'week'))).toBe('2026-12-9');
  });

  it('ignores every other key', () => {
    expect(moveDay('a', wed, 'month')).toBeNull();
    expect(moveDay('Tab', wed, 'week')).toBeNull();
  });
});
