import { formatMeeting } from './invitation-time';

describe('formatMeeting', () => {
  it('shows a meeting of one day with the day once and both times, in the given zone', () => {
    const text = formatMeeting(
      { start: '2026-10-20T08:00:00Z', end: '2026-10-20T09:00:00Z', allDay: false },
      'ru',
      'Europe/Berlin',
    );

    expect(text).toContain('20 октября');
    expect(text).toContain('10:00 – 11:00');
    expect(text.match(/20 октября/g)).toHaveLength(1);
  });

  it('moves the day with the zone of the reader', () => {
    const text = formatMeeting(
      { start: '2026-10-20T22:30:00Z', end: '2026-10-20T23:30:00Z', allDay: false },
      'ru',
      'Asia/Tokyo',
    );

    expect(text).toContain('21 октября');
    expect(text).toContain('07:30 – 08:30');
  });

  it('shows both ends in full when the meeting spans midnight', () => {
    const text = formatMeeting(
      { start: '2026-10-20T21:00:00Z', end: '2026-10-21T03:00:00Z', allDay: false },
      'ru',
      'UTC',
    );

    expect(text).toContain('20 октября');
    expect(text).toContain('21 октября');
  });

  it('shows a whole-day event as a date, and a longer one as a range whose end is its last day', () => {
    const one = formatMeeting({ start: '2026-12-24', end: '2026-12-25', allDay: true }, 'ru');
    const range = formatMeeting({ start: '2026-12-24', end: '2026-12-26', allDay: true }, 'ru');

    expect(one).toContain('24 декабря');
    expect(one).not.toMatch(/\d:\d/);
    expect(range).toContain('24 декабря');
    expect(range).toContain('25 декабря');
    expect(range).not.toContain('26 декабря');
  });

  it('does not fail on a time it cannot read', () => {
    expect(formatMeeting({ start: 'soon', end: 'later', allDay: false }, 'ru')).toBe('');
  });
});
