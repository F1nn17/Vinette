import { dayOf, lastDayOf, startOfDay, startOfNextDay, type FilterRule } from './api';
import { ruleProblem, summarize } from './rule-summary';

const rule = (over: Partial<FilterRule> = {}): FilterRule => ({
  name: 'News',
  enabled: true,
  matchAll: true,
  conditions: [{ field: 'from', header: null, operator: 'contains', value: 'news@example.org' }],
  actions: [{ type: 'moveTo', value: 'News' }],
  stop: false,
  ...over,
});

describe('ruleProblem', () => {
  it('accepts a complete rule', () => expect(ruleProblem(rule())).toBeNull());

  it.each([
    [{ name: '  ' }, 'name'],
    [{ conditions: [{ field: 'from', header: null, operator: 'is', value: ' ' }] }, 'condition'],
    [
      { conditions: [{ field: 'header', header: 'X Bad', operator: 'is', value: 'x' }] },
      'condition',
    ],
    [{ actions: [{ type: 'moveTo', value: '' }] }, 'action'],
    [{ actions: [{ type: 'forwardCopy', value: 'not an address' }] }, 'action'],
    [{ actions: [{ type: 'reject', value: '' }] }, 'action'],
  ] as const)('%j → %s', (over, expected) => {
    expect(ruleProblem(rule(over as Partial<FilterRule>))).toBe(expected);
  });

  it('needs no text for an action without one', () => {
    expect(ruleProblem(rule({ actions: [{ type: 'markRead', value: null }] }))).toBeNull();
  });
});

describe('summarize', () => {
  const t = (key: string) =>
    ({
      'filters.field.from': 'From',
      'filters.operator.contains': 'contains',
      'filters.action.moveTo': 'Move',
      'filters.action.markRead': 'Read',
      'filters.and': 'and',
      'filters.or': 'or',
    })[key] ?? key;

  it('says what the rule tests and does', () => {
    const r = rule({
      actions: [
        { type: 'moveTo', value: 'News' },
        { type: 'markRead', value: null },
      ],
    });

    expect(summarize(r, t)).toBe('From contains «news@example.org»: Move «News», Read');
  });

  it('joins several conditions with "and" or "or"', () => {
    const two = [
      { field: 'from', header: null, operator: 'contains', value: 'a' },
      { field: 'header', header: 'List-Id', operator: 'contains', value: 'b' },
    ];

    expect(summarize(rule({ conditions: two }), t)).toContain(' and ');
    expect(summarize(rule({ conditions: two, matchAll: false }), t)).toContain(' or ');
    expect(summarize(rule({ conditions: two }), t)).toContain('List-Id contains «b»');
  });
});

describe('the days of an automatic answer', () => {
  it('a day begins at local midnight and the period ends at the start of the day after its last day', () => {
    const start = startOfDay('2026-12-20')!;
    const end = startOfNextDay('2026-12-31')!;

    expect(new Date(start).getHours()).toBe(0);
    expect(dayOf(start)).toBe('2026-12-20');
    expect(lastDayOf(end)).toBe('2026-12-31');
    expect(new Date(end).getFullYear()).toBe(2027);
  });

  it('gives nothing for no date or a broken one', () => {
    expect(startOfDay('')).toBeNull();
    expect(startOfNextDay('20.12.2026')).toBeNull();
    expect(dayOf(null)).toBe('');
    expect(lastDayOf(undefined)).toBe('');
  });
});
