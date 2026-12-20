import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { ApiError } from '@/shared/api/client';
import { describeApiError } from '@/shared/api/describe-error';
import { useQueryClient } from '@tanstack/react-query';
import { Button, Checkbox, TextField } from '@/shared/ui';
import { useCanUseAppTokens, useChangePassword } from '@/features/auth';
import { APP_TOKENS_KEY, useAppTokens, type AppToken } from './app-tokens';
import { TokensNotice } from './TokensNotice';
import { ForwardingNotice } from '@/features/filters/ForwardingNotice';

type Problem = 'repeat' | 'same' | 'empty' | null;

/**
 * The "Password" card of the settings (VIN-208): the current password, the new one twice. The server asks the administrator's service to
 * change it, ends the other sessions and keeps this one; what could not be done is said in plain words.
 */
export function PasswordCard() {
  const { t } = useTranslation();
  const change = useChangePassword();
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const [repeat, setRepeat] = useState('');
  const [problem, setProblem] = useState<Problem>(null);
  const [done, setDone] = useState(false);
  // By default a password change ends the keys for scripts (VIN-273); the box keeps them. What was on the list when the form was sent is what the
  // answer talks about, because the list is empty by then.
  const canUseAppTokens = useCanUseAppTokens();
  const keys = useAppTokens(canUseAppTokens).data?.items ?? [];
  const queryClient = useQueryClient();
  const [keep, setKeep] = useState(false);
  const [outcome, setOutcome] = useState<{ kept: boolean; tokens: AppToken[] } | null>(null);

  function submit(event: FormEvent) {
    event.preventDefault();
    setDone(false);
    if (!current || !next) return setProblem('empty');
    if (next !== repeat) return setProblem('repeat');
    if (next === current) return setProblem('same');
    setProblem(null);
    const hadKeys = canUseAppTokens ? keys : [];
    const kept = keep && hadKeys.length > 0;
    change.mutate(
      { currentPassword: current, newPassword: next, ...(kept ? { keepAppTokens: true } : {}) },
      {
        onSuccess: () => {
          setOutcome({ kept, tokens: hadKeys });
          void queryClient.invalidateQueries({ queryKey: APP_TOKENS_KEY });
          setCurrent('');
          setNext('');
          setRepeat('');
          setDone(true);
        },
      },
    );
  }

  const failure =
    change.isError &&
    (change.error instanceof ApiError &&
    [
      'wrong_password',
      'password_too_weak',
      'password_refused',
      'password_change_unavailable',
    ].includes(change.error.code ?? '')
      ? t(`settings.password.errors.${change.error.code}`)
      : describeApiError(change.error, t));

  return (
    <form onSubmit={submit} noValidate className="flex flex-col gap-4">
      <TextField
        label={t('settings.password.current')}
        type="password"
        autoComplete="current-password"
        value={current}
        onChange={(event) => setCurrent(event.target.value)}
      />
      <TextField
        label={t('settings.password.next')}
        type="password"
        autoComplete="new-password"
        value={next}
        onChange={(event) => setNext(event.target.value)}
      />
      <TextField
        label={t('settings.password.repeat')}
        type="password"
        autoComplete="new-password"
        value={repeat}
        onChange={(event) => setRepeat(event.target.value)}
        error={problem ? t(`settings.password.problems.${problem}`) : undefined}
      />
      {keys.length > 0 && canUseAppTokens && (
        <div className="flex flex-col gap-1">
          <Checkbox
            label={t('settings.password.keepKeys.label')}
            checked={keep}
            onChange={(event) => setKeep(event.target.checked)}
          />
          <p className="text-secondary text-muted">
            {t('settings.password.keepKeys.hint', {
              names: keys.map((key) => key.name).join(', '),
            })}
          </p>
        </div>
      )}
      {failure && (
        <p role="alert" className="text-secondary text-warning">
          {failure}
        </p>
      )}
      {done && (
        <p role="status" className="text-secondary text-text-2">
          {t('settings.password.done')}
        </p>
      )}
      {done && outcome && outcome.tokens.length > 0 && !outcome.kept && (
        <p role="status" className="text-secondary text-text-2">
          {t('settings.password.keysEnded', {
            names: outcome.tokens.map((token) => token.name).join(', '),
          })}
        </p>
      )}
      {done && outcome?.kept && <TokensNotice tokens={outcome.tokens} />}
      {done && <ForwardingNotice />}
      <div>
        <Button type="submit" disabled={change.isPending} aria-busy={change.isPending}>
          {change.isPending ? t('settings.password.saving') : t('settings.password.submit')}
        </Button>
      </div>
    </form>
  );
}
