import { ArrowDown, ArrowUp, Pencil, Plus, Trash2 } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { ApiError } from '@/shared/api/client';
import { describeApiError, type Translate } from '@/shared/api/describe-error';
import { Button, Checkbox, Dialog, IconButton, TextArea, TextField } from '@/shared/ui';
import {
  dayOf,
  lastDayOf,
  startOfDay,
  startOfNextDay,
  useFilters,
  useSaveForwarding,
  useSaveRules,
  useSaveVacation,
  type FilterRule,
  type Filters,
} from './api';
import { PasswordConfirmDialog } from './PasswordConfirmDialog';
import { RuleDialog } from './RuleDialog';
import { EMPTY_RULE, summarize } from './rule-summary';

/** The words for a refusal; a wrong password has its own, the rest are the common ones. */
function failureText(error: unknown, t: Translate): string {
  if (error instanceof ApiError && error.code === 'wrong_password') {
    return t('filters.password.wrong');
  }
  return describeApiError(error, t);
}

/** Whether the new list sends mail on to an address the saved list does not (the server then asks for the password). */
function addsForwardAddress(current: FilterRule[], next: FilterRule[]): boolean {
  const addresses = (rules: FilterRule[]) =>
    new Set(
      rules.flatMap((r) =>
        r.actions
          .filter((a) => a.type === 'forwardCopy' && (a.value ?? '').trim() !== '')
          .map((a) => (a.value ?? '').trim().toLowerCase()),
      ),
    );
  const known = addresses(current);
  return [...addresses(next)].some((a) => !known.has(a));
}

function Card({
  id,
  title,
  hint,
  children,
}: {
  id: string;
  title: string;
  hint?: string;
  children: ReactNode;
}) {
  return (
    <section
      aria-labelledby={id}
      className="flex flex-col gap-4 rounded-lg border border-line bg-surface p-5 max-md:p-4"
    >
      <div className="flex flex-col gap-1">
        <h2 id={id} className="text-lead font-bold text-ink">
          {title}
        </h2>
        {hint && <p className="text-secondary text-muted">{hint}</p>}
      </div>
      {children}
    </section>
  );
}

function RulesCard({ filters }: { filters: Filters }) {
  const { t } = useTranslation();
  const save = useSaveRules();
  const [editing, setEditing] = useState<{ index: number | null; rule: FilterRule } | null>(null);
  const [removing, setRemoving] = useState<number | null>(null);
  const [asking, setAsking] = useState<{ next: FilterRule[]; then?: () => void } | null>(null);
  const rules = filters.rules;

  // Mail sent on to a new address outlives the session, so the server wants the password for it.
  const put = (next: FilterRule[], then?: () => void) => {
    if (addsForwardAddress(rules, next)) {
      save.reset();
      setAsking({ next, then });
      return;
    }
    save.mutate({ rules: next }, { onSuccess: then });
  };

  const move = (index: number, by: -1 | 1) => {
    const next = [...rules];
    const [item] = next.splice(index, 1);
    next.splice(index + by, 0, item!);
    put(next);
  };

  return (
    <Card id="filters-rules" title={t('filters.rules.title')} hint={t('filters.rules.hint')}>
      {rules.length === 0 ? (
        <p className="text-muted">{t('filters.rules.none')}</p>
      ) : (
        <ol aria-label={t('filters.rules.title')} className="flex flex-col divide-y divide-subtle">
          {rules.map((rule, index) => (
            <li key={index} className="flex items-center gap-2 py-2">
              <Checkbox
                label={rule.name}
                checked={rule.enabled}
                disabled={save.isPending}
                onChange={(e) =>
                  put(rules.map((r, i) => (i === index ? { ...r, enabled: e.target.checked } : r)))
                }
                className="min-w-0 shrink-0 basis-40 [&_label]:truncate [&_label]:font-semibold"
              />
              <span
                className="min-w-0 flex-1 truncate text-secondary text-muted"
                title={summarize(rule, t)}
              >
                {summarize(rule, t)}
              </span>
              <IconButton
                aria-label={t('filters.rules.up', { name: rule.name })}
                disabled={index === 0 || save.isPending}
                onClick={() => move(index, -1)}
              >
                <ArrowUp size={18} strokeWidth={1.8} aria-hidden />
              </IconButton>
              <IconButton
                aria-label={t('filters.rules.down', { name: rule.name })}
                disabled={index === rules.length - 1 || save.isPending}
                onClick={() => move(index, 1)}
              >
                <ArrowDown size={18} strokeWidth={1.8} aria-hidden />
              </IconButton>
              <IconButton
                aria-label={t('filters.rules.edit', { name: rule.name })}
                onClick={() => {
                  save.reset();
                  setEditing({ index, rule });
                }}
              >
                <Pencil size={18} strokeWidth={1.8} aria-hidden />
              </IconButton>
              <IconButton
                aria-label={t('filters.rules.remove', { name: rule.name })}
                onClick={() => {
                  save.reset();
                  setRemoving(index);
                }}
              >
                <Trash2 size={18} strokeWidth={1.8} aria-hidden />
              </IconButton>
            </li>
          ))}
        </ol>
      )}
      {save.isError && editing === null && removing === null && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(save.error, t)}
        </p>
      )}
      <div>
        <Button
          variant="secondary"
          size="sm"
          className="max-md:h-11"
          icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
          onClick={() => {
            save.reset();
            setEditing({ index: null, rule: EMPTY_RULE });
          }}
        >
          {t('filters.rules.add')}
        </Button>
      </div>

      {editing && (
        <RuleDialog
          initial={editing.rule}
          allowForwarding={filters.allowForwarding}
          saving={save.isPending}
          error={save.isError && !asking ? describeApiError(save.error, t) : null}
          onClose={() => setEditing(null)}
          onSave={(rule) =>
            put(
              editing.index === null
                ? [...rules, rule]
                : rules.map((r, i) => (i === editing.index ? rule : r)),
              () => setEditing(null),
            )
          }
        />
      )}
      {asking && (
        <PasswordConfirmDialog
          title={t('filters.rules.passwordTitle')}
          body={t('filters.rules.passwordBody')}
          confirm={t('filters.rules.passwordConfirm')}
          pending={save.isPending}
          error={save.isError ? failureText(save.error, t) : null}
          onClose={() => setAsking(null)}
          onConfirm={(currentPassword) =>
            save.mutate(
              { rules: asking.next, currentPassword },
              {
                onSuccess: () => {
                  setAsking(null);
                  asking.then?.();
                },
              },
            )
          }
        />
      )}
      {removing !== null && rules[removing] && (
        <Dialog
          open
          onClose={() => setRemoving(null)}
          title={t('filters.rules.removeTitle', { name: rules[removing].name })}
          closeLabel={t('common.close')}
        >
          <div className="flex flex-col gap-4">
            <p className="text-base text-text-2">{t('filters.rules.removeBody')}</p>
            {save.isError && (
              <p role="alert" className="text-secondary text-warning">
                {describeApiError(save.error, t)}
              </p>
            )}
            <div className="flex justify-end gap-2">
              <Button variant="ghost" onClick={() => setRemoving(null)}>
                {t('common.cancel')}
              </Button>
              <Button
                disabled={save.isPending}
                onClick={() =>
                  put(
                    rules.filter((_, i) => i !== removing),
                    () => setRemoving(null),
                  )
                }
              >
                {t('filters.rules.removeConfirm')}
              </Button>
            </div>
          </div>
        </Dialog>
      )}
    </Card>
  );
}

function VacationCard({ filters }: { filters: Filters }) {
  const { t } = useTranslation();
  const save = useSaveVacation();
  const v = filters.vacation;
  const [enabled, setEnabled] = useState(v.enabled);
  const [subject, setSubject] = useState(v.subject);
  const [text, setText] = useState(v.text);
  const [days, setDays] = useState(String(v.days));
  const [from, setFrom] = useState(dayOf(v.startsAt));
  const [to, setTo] = useState(lastDayOf(v.endsAt));
  const [done, setDone] = useState(false);
  const daysNumber = Number(days);
  const badDays = !Number.isInteger(daysNumber) || daysNumber < 1 || daysNumber > 30;
  const badPeriod = from !== '' && to !== '' && to < from;
  const noText = enabled && text.trim().length === 0;
  const invalid = badDays || badPeriod || noText;
  const touch = () => setDone(false);

  return (
    <Card
      id="filters-vacation"
      title={t('filters.vacation.title')}
      hint={t('filters.vacation.hint')}
    >
      <Checkbox
        label={t('filters.vacation.enabled')}
        checked={enabled}
        onChange={(e) => {
          touch();
          setEnabled(e.target.checked);
        }}
      />
      <TextField
        label={t('filters.vacation.subject')}
        hint={t('filters.vacation.subjectHint')}
        autoComplete="off"
        maxLength={200}
        value={subject}
        onChange={(e) => {
          touch();
          setSubject(e.target.value);
        }}
      />
      <TextArea
        label={t('filters.vacation.text')}
        rows={5}
        maxLength={5000}
        value={text}
        onChange={(e) => {
          touch();
          setText(e.target.value);
        }}
        error={noText ? t('filters.vacation.textNeeded') : undefined}
      />
      <div className="flex flex-wrap gap-3">
        <TextField
          label={t('filters.vacation.from')}
          type="date"
          value={from}
          onChange={(e) => {
            touch();
            setFrom(e.target.value);
          }}
        />
        <TextField
          label={t('filters.vacation.to')}
          type="date"
          value={to}
          onChange={(e) => {
            touch();
            setTo(e.target.value);
          }}
          error={badPeriod ? t('filters.vacation.periodBad') : undefined}
        />
        <TextField
          label={t('filters.vacation.days')}
          type="number"
          min={1}
          max={30}
          value={days}
          onChange={(e) => {
            touch();
            setDays(e.target.value);
          }}
          error={badDays ? t('filters.vacation.daysBad') : undefined}
          className="w-40"
        />
      </div>
      <p className="text-meta text-muted">{t('filters.vacation.periodHint')}</p>
      {save.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(save.error, t)}
        </p>
      )}
      {done && (
        <p role="status" className="text-secondary text-text-2">
          {t('filters.vacation.saved')}
        </p>
      )}
      <div className="flex justify-end">
        <Button
          disabled={save.isPending || invalid}
          onClick={() =>
            save.mutate(
              {
                enabled,
                subject: subject.trim(),
                text,
                days: daysNumber,
                startsAt: from ? startOfDay(from) : null,
                endsAt: to ? startOfNextDay(to) : null,
              },
              { onSuccess: () => setDone(true) },
            )
          }
        >
          {t('filters.vacation.save')}
        </Button>
      </div>
    </Card>
  );
}

function ForwardingCard({ filters }: { filters: Filters }) {
  const { t } = useTranslation();
  const save = useSaveForwarding();
  const f = filters.forwarding;
  const [enabled, setEnabled] = useState(f.enabled);
  const [address, setAddress] = useState(f.address);
  const [keepCopy, setKeepCopy] = useState(f.keepCopy);
  const [confirming, setConfirming] = useState(false);
  const [done, setDone] = useState(false);
  const valid = /^[^\s@<>]+@[^\s@<>]+$/.test(address.trim());
  const touch = () => setDone(false);
  const unchanged =
    enabled === f.enabled && address.trim() === f.address && keepCopy === f.keepCopy;

  const send = (confirmed: boolean, currentPassword?: string) =>
    save.mutate(
      { enabled, address: address.trim(), keepCopy, confirmed, currentPassword },
      {
        onSuccess: () => {
          setDone(true);
          setConfirming(false);
        },
      },
    );

  return (
    <Card
      id="filters-forwarding"
      title={t('filters.forwarding.title')}
      hint={t('filters.forwarding.hint')}
    >
      {!filters.allowForwarding ? (
        <p className="text-muted">{t('filters.forwarding.forbidden')}</p>
      ) : (
        <>
          <Checkbox
            label={t('filters.forwarding.enabled')}
            checked={enabled}
            onChange={(e) => {
              touch();
              setEnabled(e.target.checked);
            }}
          />
          <TextField
            label={t('filters.forwarding.address')}
            type="email"
            autoComplete="off"
            value={address}
            onChange={(e) => {
              touch();
              setAddress(e.target.value);
            }}
            error={enabled && !valid ? t('filters.forwarding.addressBad') : undefined}
          />
          <Checkbox
            label={t('filters.forwarding.keepCopy')}
            checked={keepCopy}
            onChange={(e) => {
              touch();
              setKeepCopy(e.target.checked);
            }}
          />
          {save.isError && !confirming && (
            <p role="alert" className="text-secondary text-warning">
              {failureText(save.error, t)}
            </p>
          )}
          {done && (
            <p role="status" className="text-secondary text-text-2">
              {t('filters.forwarding.saved')}
            </p>
          )}
          <div className="flex justify-end">
            <Button
              disabled={save.isPending || (enabled && !valid) || unchanged}
              onClick={() => {
                save.reset();
                if (enabled) setConfirming(true);
                else send(false);
              }}
            >
              {t('filters.forwarding.save')}
            </Button>
          </div>
          {confirming && (
            <PasswordConfirmDialog
              title={t('filters.forwarding.confirmTitle')}
              body={
                <>
                  <p className="text-base text-text-2">
                    {t('filters.forwarding.confirmBody', { address: address.trim() })}
                  </p>
                  <p className="text-secondary text-muted">
                    {keepCopy
                      ? t('filters.forwarding.confirmKeep')
                      : t('filters.forwarding.confirmMove')}
                  </p>
                </>
              }
              hint={t('filters.password.hint')}
              confirm={t('filters.forwarding.confirm')}
              pending={save.isPending}
              error={save.isError ? failureText(save.error, t) : null}
              onClose={() => setConfirming(false)}
              onConfirm={(password) => send(true, password)}
            />
          )}
        </>
      )}
    </Card>
  );
}

/**
 * Filters (VIN-211, VIN-212, DESIGN.md, «Фильтры»): the rules, the automatic answer and the forwarding, kept on the mail server. A script of the
 * mailbox that Vinette did not write is only shown.
 */
export function FiltersScreen() {
  const { t } = useTranslation();
  const filters = useFilters();

  if (filters.isPending) {
    return (
      <p role="status" className="text-muted">
        {t('common.loading')}
      </p>
    );
  }
  if (filters.isError) {
    return (
      <div role="alert" className="flex flex-col items-start gap-2 text-text-2">
        <p>{describeApiError(filters.error, t)}</p>
        <Button variant="secondary" size="sm" onClick={() => void filters.refetch()}>
          {t('common.retry')}
        </Button>
      </div>
    );
  }

  const data = filters.data;
  if (data.foreign) {
    return (
      <Card
        id="filters-foreign"
        title={t('filters.foreign.title')}
        hint={t('filters.foreign.hint', { name: data.foreign.name })}
      >
        <pre
          aria-label={t('filters.foreign.script')}
          tabIndex={0}
          className="max-h-[480px] overflow-auto rounded-md border border-line bg-bg p-3 text-secondary whitespace-pre-wrap text-text-2"
        >
          {data.foreign.text}
        </pre>
      </Card>
    );
  }

  return (
    <div className="flex flex-col gap-5">
      <RulesCard filters={data} />
      <VacationCard filters={data} />
      <ForwardingCard filters={data} />
    </div>
  );
}
