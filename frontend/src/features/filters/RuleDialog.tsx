import { Plus, X } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Checkbox, Dialog, IconButton, Select, TextField } from '@/shared/ui';
import { useFolders } from '@/features/mailbox/api';
import {
  ACTIONS,
  FIELDS,
  OPERATORS,
  type FilterAction,
  type FilterCondition,
  type FilterRule,
} from './api';
import { ruleProblem } from './rule-summary';

const MAX_CONDITIONS = 10;
const MAX_ACTIONS = 10;

const needsValue = (type: string) =>
  type === 'moveTo' || type === 'forwardCopy' || type === 'reject';

/**
 * The window of one rule (VIN-211): a name, "all / any of these", the conditions, the actions. No Sieve is shown or typed: the server makes the
 * script. Forwarding a copy is not offered where the administrator forbids it.
 */
export function RuleDialog({
  initial,
  allowForwarding,
  saving,
  error,
  onSave,
  onClose,
}: {
  initial: FilterRule;
  allowForwarding: boolean;
  saving: boolean;
  error: string | null;
  onSave: (rule: FilterRule) => void;
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const folders = useFolders();
  const [rule, setRule] = useState<FilterRule>(initial);
  const [touched, setTouched] = useState(false);
  const problem = ruleProblem(rule);
  const actionTypes = ACTIONS.filter((a) => allowForwarding || a !== 'forwardCopy');
  const ownFolders = (folders.data ?? []).filter((f) => f.canContainMessages);

  const setCondition = (index: number, patch: Partial<FilterCondition>) =>
    setRule((r) => ({
      ...r,
      conditions: r.conditions.map((c, i) => (i === index ? { ...c, ...patch } : c)),
    }));
  const setAction = (index: number, patch: Partial<FilterAction>) =>
    setRule((r) => ({
      ...r,
      actions: r.actions.map((a, i) => (i === index ? { ...a, ...patch } : a)),
    }));

  const submit = (event: FormEvent) => {
    event.preventDefault();
    setTouched(true);
    if (problem) return;
    onSave({
      ...rule,
      name: rule.name.trim(),
      conditions: rule.conditions.map((c) => ({
        ...c,
        header: c.field === 'header' ? (c.header ?? '').trim() : null,
      })),
      actions: rule.actions.map((a) => ({
        ...a,
        value: needsValue(a.type) ? (a.value ?? '') : null,
      })),
    });
  };

  return (
    <Dialog
      open
      onClose={onClose}
      title={initial.name ? t('filters.rule.editTitle') : t('filters.rule.newTitle')}
      closeLabel={t('common.close')}
      className="max-w-[640px]"
    >
      <form onSubmit={submit} className="flex flex-col gap-5">
        <TextField
          label={t('filters.rule.name')}
          autoComplete="off"
          maxLength={100}
          value={rule.name}
          onChange={(e) => setRule({ ...rule, name: e.target.value })}
          error={touched && problem === 'name' ? t('filters.rule.problem.name') : undefined}
        />

        <fieldset className="flex flex-col gap-3">
          <legend className="mb-1 text-secondary font-medium text-text-2">
            {t('filters.rule.conditions')}
          </legend>
          <Select
            label={t('filters.rule.match')}
            value={rule.matchAll ? 'all' : 'any'}
            onChange={(e) => setRule({ ...rule, matchAll: e.target.value === 'all' })}
            className="max-w-xs"
          >
            <option value="all">{t('filters.rule.matchAll')}</option>
            <option value="any">{t('filters.rule.matchAny')}</option>
          </Select>
          <ul className="flex flex-col gap-3">
            {rule.conditions.map((c, index) => (
              <li key={index} className="flex flex-wrap items-end gap-2">
                <Select
                  label={t('filters.rule.field')}
                  value={c.field}
                  onChange={(e) => setCondition(index, { field: e.target.value })}
                >
                  {FIELDS.map((f) => (
                    <option key={f} value={f}>
                      {t(`filters.field.${f}`)}
                    </option>
                  ))}
                </Select>
                {c.field === 'header' && (
                  <TextField
                    label={t('filters.rule.header')}
                    autoComplete="off"
                    maxLength={64}
                    value={c.header ?? ''}
                    onChange={(e) => setCondition(index, { header: e.target.value })}
                    className="w-40"
                  />
                )}
                <Select
                  label={t('filters.rule.operator')}
                  value={c.operator}
                  onChange={(e) => setCondition(index, { operator: e.target.value })}
                >
                  {OPERATORS.map((o) => (
                    <option key={o} value={o}>
                      {t(`filters.operator.${o}`)}
                    </option>
                  ))}
                </Select>
                <TextField
                  label={t('filters.rule.value')}
                  autoComplete="off"
                  maxLength={500}
                  value={c.value}
                  onChange={(e) => setCondition(index, { value: e.target.value })}
                  className="min-w-40 flex-1"
                />
                <IconButton
                  aria-label={t('filters.rule.removeCondition', { number: index + 1 })}
                  disabled={rule.conditions.length === 1}
                  onClick={() =>
                    setRule((r) => ({
                      ...r,
                      conditions: r.conditions.filter((_, i) => i !== index),
                    }))
                  }
                >
                  <X size={18} strokeWidth={1.8} aria-hidden />
                </IconButton>
              </li>
            ))}
          </ul>
          {touched && problem === 'condition' && (
            <p role="alert" className="text-secondary text-warning">
              {t('filters.rule.problem.condition')}
            </p>
          )}
          <div>
            <Button
              variant="secondary"
              size="sm"
              disabled={rule.conditions.length >= MAX_CONDITIONS}
              icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
              onClick={() =>
                setRule((r) => ({
                  ...r,
                  conditions: [
                    ...r.conditions,
                    { field: 'from', header: null, operator: 'contains', value: '' },
                  ],
                }))
              }
            >
              {t('filters.rule.addCondition')}
            </Button>
          </div>
        </fieldset>

        <fieldset className="flex flex-col gap-3">
          <legend className="mb-1 text-secondary font-medium text-text-2">
            {t('filters.rule.actions')}
          </legend>
          <ul className="flex flex-col gap-3">
            {rule.actions.map((a, index) => (
              <li key={index} className="flex flex-wrap items-end gap-2">
                <Select
                  label={t('filters.rule.action')}
                  value={a.type}
                  onChange={(e) => setAction(index, { type: e.target.value, value: '' })}
                >
                  {actionTypes.map((type) => (
                    <option key={type} value={type}>
                      {t(`filters.action.${type}`)}
                    </option>
                  ))}
                </Select>
                {a.type === 'moveTo' && (
                  <Select
                    label={t('filters.rule.folder')}
                    value={a.value ?? ''}
                    onChange={(e) => setAction(index, { value: e.target.value })}
                    className="min-w-40 flex-1"
                  >
                    <option value="">{t('filters.rule.chooseFolder')}</option>
                    {ownFolders.map((f) => (
                      <option key={f.path} value={f.path}>
                        {f.path}
                      </option>
                    ))}
                  </Select>
                )}
                {a.type === 'forwardCopy' && (
                  <TextField
                    label={t('filters.rule.address')}
                    type="email"
                    autoComplete="off"
                    value={a.value ?? ''}
                    onChange={(e) => setAction(index, { value: e.target.value })}
                    className="min-w-40 flex-1"
                  />
                )}
                {a.type === 'reject' && (
                  <TextField
                    label={t('filters.rule.reason')}
                    autoComplete="off"
                    maxLength={500}
                    value={a.value ?? ''}
                    onChange={(e) => setAction(index, { value: e.target.value })}
                    className="min-w-40 flex-1"
                  />
                )}
                <IconButton
                  aria-label={t('filters.rule.removeAction', { number: index + 1 })}
                  disabled={rule.actions.length === 1}
                  onClick={() =>
                    setRule((r) => ({ ...r, actions: r.actions.filter((_, i) => i !== index) }))
                  }
                >
                  <X size={18} strokeWidth={1.8} aria-hidden />
                </IconButton>
              </li>
            ))}
          </ul>
          {touched && problem === 'action' && (
            <p role="alert" className="text-secondary text-warning">
              {t('filters.rule.problem.action')}
            </p>
          )}
          <div>
            <Button
              variant="secondary"
              size="sm"
              disabled={rule.actions.length >= MAX_ACTIONS}
              icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
              onClick={() =>
                setRule((r) => ({
                  ...r,
                  actions: [...r.actions, { type: 'markRead', value: null }],
                }))
              }
            >
              {t('filters.rule.addAction')}
            </Button>
          </div>
        </fieldset>

        <Checkbox
          label={t('filters.rule.stop')}
          checked={rule.stop}
          onChange={(e) => setRule({ ...rule, stop: e.target.checked })}
        />

        {error && (
          <p role="alert" className="text-secondary text-warning">
            {error}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={saving}>
            {t('filters.rule.save')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
