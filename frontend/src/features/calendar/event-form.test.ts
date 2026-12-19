import type { CalendarEvent } from './api';
import { bodyOf, emptyForm, formOf, guestsAreValid, parseGuests, problemOf } from './event-form';

const base: CalendarEvent = {
  id: 'a.ics',
  eTag: '"1"',
  title: 'Планёрка',
  description: '',
  location: '',
  start: '2026-12-24T09:00:00Z',
  end: '2026-12-24T10:00:00Z',
  allDay: false,
  timeZone: null,
  repeat: 'none',
  organizer: null,
  attendees: 0,
  reminderCustom: false,
  calendar: 'work',
  guests: [],
  canInvite: true,
};

describe('the form of an event', () => {
  it('a new event starts at the time given and lasts an hour', () => {
    const form = emptyForm(new Date(2026, 11, 24, 10, 0));

    expect(form).toMatchObject({
      startDate: '2026-12-24',
      startTime: '10:00',
      endDate: '2026-12-24',
      endTime: '11:00',
      repeat: 'none',
    });
  });

  it('shows the last day of an all-day event, not the exclusive end of the server', () => {
    const form = formOf({ ...base, allDay: true, start: '2026-12-24', end: '2026-12-26' });

    expect(form).toMatchObject({ allDay: true, startDate: '2026-12-24', endDate: '2026-12-25' });
  });

  it('a rule that is not edited here is shown as a choice of its own', () => {
    expect(formOf({ ...base, repeat: 'custom' }).repeat).toBe('custom');
    expect(formOf({ ...base, repeat: 'weekly' }).repeat).toBe('weekly');
  });
});

describe('what is wrong with the form', () => {
  const ok = formOf(base);

  it('a title is needed', () => {
    expect(problemOf({ ...ok, title: '  ' })).toBe('title');
    expect(problemOf(ok)).toBeNull();
  });

  it('the end cannot be before the start, with or without times', () => {
    expect(problemOf({ ...ok, endDate: '2000-01-01' })).toBe('order');
    expect(problemOf({ ...ok, allDay: true, startDate: '2026-12-25', endDate: '2026-12-24' })).toBe(
      'order',
    );
    expect(
      problemOf({ ...ok, allDay: true, startDate: '2026-12-25', endDate: '2026-12-25' }),
    ).toBeNull();
  });

  it('a date or a time that is not one is named', () => {
    expect(problemOf({ ...ok, startDate: '' })).toBe('start');
    expect(problemOf({ ...ok, endTime: '' })).toBe('end');
  });
});

describe('what is sent', () => {
  it('an all-day event goes as dates with the end the day after the last one', () => {
    const form = { ...formOf(base), allDay: true, startDate: '2026-12-24', endDate: '2026-12-25' };

    expect(bodyOf(form, null)).toMatchObject({
      allDay: true,
      start: '2026-12-24',
      end: '2026-12-26',
    });
  });

  it('a timed event goes as moments with an offset', () => {
    const body = bodyOf({ ...emptyForm(new Date(2026, 11, 24, 10, 0)), title: 'Обед' }, '"7"')!;

    expect(body.start).toMatch(/Z$/);
    expect(new Date(body.end!).getTime() - new Date(body.start!).getTime()).toBe(3_600_000);
    expect(body.eTag).toBe('"7"');
    expect(body.timeZone).toBeTruthy();
  });

  it('the title is trimmed, a form with a problem sends nothing, and a new event has no version', () => {
    const form = { ...emptyForm(new Date(2026, 11, 24, 10, 0)), title: '  Обед ' };

    expect(bodyOf(form, null)).toMatchObject({ title: 'Обед' });
    expect(bodyOf(form, null)).not.toHaveProperty('eTag');
    expect(bodyOf({ ...form, title: '' }, null)).toBeNull();
  });
});

describe('reminders', () => {
  it('a form shows the reminder of the event, or that other alarms are left alone, or none', () => {
    expect(formOf({ ...base, reminderMinutes: 15 }).reminder).toBe('15');
    expect(formOf({ ...base, reminderMinutes: 0 }).reminder).toBe('0');
    expect(formOf({ ...base, reminderCustom: true }).reminder).toBe('keep');
    expect(formOf(base).reminder).toBe('none');
    expect(emptyForm(new Date(2026, 11, 24, 10, 0)).reminder).toBe('none');
  });

  it('goes as minutes, as -1 for none, and not at all to leave the alarms as they are', () => {
    const form = { ...formOf(base) };

    expect(bodyOf({ ...form, reminder: '30' }, null)).toMatchObject({ reminderMinutes: 30 });
    expect(bodyOf({ ...form, reminder: '0' }, null)).toMatchObject({ reminderMinutes: 0 });
    expect(bodyOf({ ...form, reminder: 'none' }, null)).toMatchObject({ reminderMinutes: -1 });
    expect(bodyOf({ ...form, reminder: 'keep' }, null)).not.toHaveProperty('reminderMinutes');
  });
});

describe('one time of a series', () => {
  it('names the scope and the time only when the change is not for the whole series', () => {
    const form = formOf(base);

    expect(bodyOf(form, null, { scope: 'this', occurrence: '2026-12-24T09:00:00Z' })).toMatchObject(
      {
        scope: 'this',
        occurrence: '2026-12-24T09:00:00Z',
      },
    );
    expect(
      bodyOf(form, null, { scope: 'following', occurrence: '2026-12-24T09:00:00Z' }),
    ).toMatchObject({ scope: 'following' });
    const all = bodyOf(form, null, { scope: 'all', occurrence: '2026-12-24T09:00:00Z' })!;
    expect(all).not.toHaveProperty('scope');
    expect(all).not.toHaveProperty('occurrence');
  });
});

describe('the guests of an event', () => {
  it('are the addresses of a text, each once, in the order they were written', () => {
    expect(
      parseGuests(' bob@example.org, Carol@Example.org;\nbob@example.org  CAROL@example.org '),
    ).toEqual(['bob@example.org', 'Carol@Example.org']);
    expect(parseGuests('')).toEqual([]);
  });

  it('must be plain addresses and not too many', () => {
    expect(guestsAreValid('')).toBe(true);
    expect(guestsAreValid('bob@example.org, carol@mail.example.org')).toBe(true);
    expect(guestsAreValid('bob')).toBe(false);
    expect(guestsAreValid('<bob@example.org>')).toBe(false);
    expect(guestsAreValid('bob@example')).toBe(false);
    const many = Array.from({ length: 21 }, (_, i) => `g${i}@example.org`).join(', ');
    expect(guestsAreValid(many)).toBe(false);
    expect(guestsAreValid(many.split(', ').slice(0, 20).join(', '))).toBe(true);
  });

  it('make the form invalid when they are not addresses', () => {
    const form = { ...emptyForm(new Date(2026, 11, 24, 10, 0)), title: 'Встреча', guests: 'bob' };

    expect(problemOf(form)).toBe('guests');
    expect(problemOf({ ...form, guests: 'bob@example.org' })).toBeNull();
  });

  it('are sent only where they can be changed, with the answer to "tell them?"', () => {
    const form = { ...formOf(base), guests: 'bob@example.org, carol@example.org' };

    expect(bodyOf(form, null)).not.toHaveProperty('attendees');
    expect(
      bodyOf(form, '"1"', undefined, { send: true, notify: true, newEvent: false }),
    ).toMatchObject({
      attendees: ['bob@example.org', 'carol@example.org'],
      notify: true,
    });
    expect(
      bodyOf(form, null, undefined, { send: true, notify: false, newEvent: false }),
    ).toMatchObject({ notify: false });
  });

  it('tell a new event which calendar it goes into', () => {
    const form = {
      ...emptyForm(new Date(2026, 11, 24, 10, 0)),
      title: 'Встреча',
      calendar: 'home',
    };

    expect(
      bodyOf(form, null, undefined, { send: true, notify: false, newEvent: true }),
    ).toMatchObject({ calendar: 'home' });
    expect(
      bodyOf(form, null, undefined, { send: true, notify: false, newEvent: false }),
    ).not.toHaveProperty('calendar');
    expect(
      bodyOf({ ...form, calendar: '' }, null, undefined, {
        send: true,
        notify: false,
        newEvent: true,
      }),
    ).not.toHaveProperty('calendar');
  });

  it('are listed in the form of an event that has them', () => {
    const form = formOf({
      ...base,
      guests: [
        { address: 'bob@example.org', name: 'Bob', response: 'accepted' },
        { address: 'carol@example.org', name: '', response: 'none' },
      ],
    });

    expect(form.guests).toBe('bob@example.org, carol@example.org');
    expect(form.calendar).toBe('work');
  });
});
