import type { FilterRule } from './api';

type Translate = (key: string) => string;

/** A rule in one line for the list: "From contains news@…: move to News, mark as read". */
export function summarize(rule: FilterRule, t: Translate): string {
  const when = rule.conditions
    .map((c) => {
      const field = c.field === 'header' ? (c.header ?? '') : t(`filters.field.${c.field}`);
      return `${field} ${t(`filters.operator.${c.operator}`)} «${c.value}»`;
    })
    .join(rule.matchAll ? ` ${t('filters.and')} ` : ` ${t('filters.or')} `);
  const then = rule.actions
    .map((a) => {
      const label = t(`filters.action.${a.type}`);
      return a.value ? `${label} «${a.value}»` : label;
    })
    .join(', ');
  return `${when}: ${then}`;
}

/** Whether a rule can be saved as it is (the server checks again). */
export function ruleProblem(rule: FilterRule): 'name' | 'condition' | 'action' | null {
  if (rule.name.trim().length === 0) return 'name';
  for (const c of rule.conditions) {
    if (c.value.trim().length === 0) return 'condition';
    if (c.field === 'header' && !/^[A-Za-z0-9-]{1,64}$/.test((c.header ?? '').trim()))
      return 'condition';
  }
  for (const a of rule.actions) {
    if (a.type === 'moveTo' && !(a.value ?? '').trim()) return 'action';
    if (a.type === 'reject' && !(a.value ?? '').trim()) return 'action';
    if (a.type === 'forwardCopy' && !/^[^\s@<>]+@[^\s@<>]+$/.test((a.value ?? '').trim()))
      return 'action';
  }
  return null;
}

export const EMPTY_RULE: FilterRule = {
  name: '',
  enabled: true,
  matchAll: true,
  conditions: [{ field: 'from', header: null, operator: 'contains', value: '' }],
  actions: [{ type: 'moveTo', value: '' }],
  stop: false,
};
