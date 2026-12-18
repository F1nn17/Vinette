import { describe, expect, it } from 'vitest';
import { parseLocal, presetTime, toLocalInput } from './presets';

// Wednesday 2026-12-16, 10:25
const WED = new Date(2026, 11, 16, 10, 25);

describe('presetTime', () => {
  it('"later" is three hours ahead, on the hour', () => {
    expect(toLocalInput(presetTime('later', WED))).toBe('2026-12-16T13:00');
  });

  it('"tomorrow" is tomorrow at 8', () => {
    expect(toLocalInput(presetTime('tomorrow', WED))).toBe('2026-12-17T08:00');
  });

  it('"weekend" is the coming Saturday at 9', () => {
    expect(toLocalInput(presetTime('weekend', WED))).toBe('2026-12-19T09:00');
  });

  it('"weekend" on a Saturday or Sunday is the next Saturday', () => {
    expect(toLocalInput(presetTime('weekend', new Date(2026, 11, 19, 8)))).toBe('2026-12-26T09:00');
    expect(toLocalInput(presetTime('weekend', new Date(2026, 11, 20, 8)))).toBe('2026-12-26T09:00');
  });

  it('"next week" is the coming Monday at 8, never today', () => {
    expect(toLocalInput(presetTime('nextWeek', WED))).toBe('2026-12-21T08:00');
    expect(toLocalInput(presetTime('nextWeek', new Date(2026, 11, 21, 7)))).toBe(
      '2026-12-28T08:00',
    );
    expect(toLocalInput(presetTime('nextWeek', new Date(2026, 11, 20, 12)))).toBe(
      '2026-12-21T08:00',
    );
  });

  it('every preset is in the future', () => {
    for (const day of [0, 1, 2, 3, 4, 5, 6]) {
      const now = new Date(2026, 11, 13 + day, 23, 59);
      for (const preset of ['later', 'tomorrow', 'weekend', 'nextWeek'] as const)
        expect(presetTime(preset, now).getTime()).toBeGreaterThan(now.getTime());
    }
  });
});

describe('the field value', () => {
  it('goes there and back', () => {
    expect(toLocalInput(parseLocal('2026-12-20T09:30')!)).toBe('2026-12-20T09:30');
  });

  it('refuses what is not a moment', () => {
    expect(parseLocal('')).toBeNull();
    expect(parseLocal('tomorrow')).toBeNull();
  });
});
