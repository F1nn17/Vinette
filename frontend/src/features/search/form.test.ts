import { describe, expect, it } from 'vitest';
import { EMPTY_FORM, formToQuery, queryToForm } from './form';

describe('formToQuery', () => {
  it('is empty for an empty form', () => {
    expect(formToQuery(EMPTY_FORM)).toBe('');
  });

  it('puts only what is set, sizes in bytes', () => {
    const query = formToQuery({
      ...EMPTY_FORM,
      q: ' счёт ',
      in: 'subject',
      from: 'bob',
      since: '2026-01-02',
      minSizeMb: '1,5',
      attachment: true,
    });
    const params = new URLSearchParams(query);
    expect(params.get('q')).toBe('счёт');
    expect(params.get('in')).toBe('subject');
    expect(params.get('from')).toBe('bob');
    expect(params.get('since')).toBe('2026-01-02');
    expect(params.get('minSize')).toBe(String(1.5 * 1024 * 1024));
    expect(params.get('attachment')).toBe('true');
    expect(params.has('before')).toBe(false);
    expect(params.has('unread')).toBe(false);
  });

  it('leaves out where-to-look without words, and days that are not days', () => {
    const params = new URLSearchParams(
      formToQuery({ ...EMPTY_FORM, in: 'body', from: 'a', since: 'вчера' }),
    );
    expect(params.has('in')).toBe(false);
    expect(params.has('since')).toBe(false);
  });
});

describe('queryToForm', () => {
  it('is the way back of formToQuery', () => {
    const form = {
      ...EMPTY_FORM,
      q: 'report',
      in: 'body' as const,
      folder: 'Work',
      before: '2026-03-01',
      maxSizeMb: '2',
      unread: true,
      flagged: true,
    };
    expect(queryToForm(formToQuery(form))).toEqual(form);
  });

  it('survives rubbish', () => {
    expect(queryToForm('?in=weird&minSize=abc')).toEqual(EMPTY_FORM);
  });
});
