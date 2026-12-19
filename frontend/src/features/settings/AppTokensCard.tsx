import { Trash2 } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { ApiError } from '@/shared/api/client';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, Checkbox, IconButton, Select, TextField } from '@/shared/ui';
import { useAppTokenActions, useAppTokens, type AppToken } from './app-tokens';

const DAYS = [30, 90, 365];

function useDate() {
  const { i18n } = useTranslation();
  return (iso: string) =>
    new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium' }).format(new Date(iso));
}

/** A text that is shown once: the key or the signing word. Selected on focus, so it can be copied by hand, and with a button. */
function Once({ label, value, note }: { label: string; value: string; note: string }) {
  const { t } = useTranslation();
  const [copied, setCopied] = useState(false);
  return (
    <div className="flex flex-col gap-2 rounded-md border border-line bg-bg p-3">
      <TextField
        label={label}
        readOnly
        value={value}
        onFocus={(event) => event.currentTarget.select()}
      />
      <p className="text-secondary text-muted">{note}</p>
      <div>
        <Button
          variant="secondary"
          size="sm"
          onClick={() => {
            void navigator.clipboard?.writeText(value).then(() => setCopied(true));
          }}
        >
          {copied ? t('settings.apps.copied') : t('settings.apps.copy')}
        </Button>
      </div>
    </div>
  );
}

function WebhookEditor({ token }: { token: AppToken }) {
  const { t } = useTranslation();
  const { setWebhook, removeWebhook } = useAppTokenActions();
  const [url, setUrl] = useState(token.webhook?.url ?? '');
  const [sender, setSender] = useState(token.webhook?.includeSender ?? false);
  const [subject, setSubject] = useState(token.webhook?.includeSubject ?? false);
  const error = setWebhook.error ?? removeWebhook.error;

  function submit(event: FormEvent) {
    event.preventDefault();
    setWebhook.mutate({
      id: token.id,
      url: url.trim(),
      includeSender: sender,
      includeSubject: subject,
    });
  }

  return (
    <form onSubmit={submit} noValidate className="flex flex-col gap-3 border-t border-subtle pt-3">
      <h4 className="text-base font-medium text-ink">{t('settings.apps.hook.title')}</h4>
      <p className="text-secondary text-muted">{t('settings.apps.hook.hint')}</p>
      {token.webhook?.disabled && (
        <p role="status" className="text-secondary text-warning">
          {t('settings.apps.hook.disabled')}
        </p>
      )}
      <TextField
        label={t('settings.apps.hook.address')}
        type="url"
        autoComplete="off"
        value={url}
        onChange={(event) => setUrl(event.target.value)}
      />
      <Checkbox
        label={t('settings.apps.hook.sender')}
        checked={sender}
        onChange={(event) => setSender(event.target.checked)}
      />
      <Checkbox
        label={t('settings.apps.hook.subject')}
        checked={subject}
        onChange={(event) => setSubject(event.target.checked)}
      />
      {setWebhook.data && (
        <Once
          label={t('settings.apps.hook.secret')}
          value={setWebhook.data.secret}
          note={t('settings.apps.hook.secretNote')}
        />
      )}
      {error && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(error, t)}
        </p>
      )}
      <div className="flex flex-wrap gap-3">
        <Button type="submit" size="sm" disabled={!url.trim() || setWebhook.isPending}>
          {t('settings.apps.hook.save')}
        </Button>
        {token.webhook && (
          <Button
            type="button"
            variant="ghost"
            size="sm"
            disabled={removeWebhook.isPending}
            onClick={() => removeWebhook.mutate(token.id)}
          >
            {t('settings.apps.hook.remove')}
          </Button>
        )}
      </div>
    </form>
  );
}

/**
 * The "Scripts and programs" card of the settings (VIN-234): keys that let a script or a program read the mailbox or send mail without the
 * password, with a name, what they may do and when they stop. A new key is shown once; it can be taken back at any time. Each key may also
 * announce new mail to a web address.
 */
export function AppTokensCard() {
  const { t } = useTranslation();
  const date = useDate();
  const tokens = useAppTokens();
  const { create, revoke } = useAppTokenActions();
  const [name, setName] = useState('');
  const [scope, setScope] = useState('read');
  const [days, setDays] = useState('90');
  const [password, setPassword] = useState('');
  const [empty, setEmpty] = useState(false);

  const maxDays = Number(tokens.data?.maxLifetimeDays ?? 365);
  const lifetimes = [
    ...DAYS.filter((d) => d <= maxDays),
    ...(DAYS.includes(maxDays) ? [] : [maxDays]),
  ];

  function submit(event: FormEvent) {
    event.preventDefault();
    if (!name.trim() || !password) return setEmpty(true);
    setEmpty(false);
    create.mutate(
      { name: name.trim(), scope, expiresInDays: Number(days), password },
      {
        onSuccess: () => {
          setName('');
          setPassword('');
        },
      },
    );
  }

  const failure =
    create.error instanceof ApiError &&
    ['wrong_password', 'too_many_tokens', 'token_rate_limited'].includes(create.error.code ?? '')
      ? t(`settings.apps.errors.${create.error.code}`)
      : create.isError
        ? describeApiError(create.error, t)
        : null;

  return (
    <div className="flex flex-col gap-5">
      <form onSubmit={submit} noValidate className="flex flex-col gap-4">
        <TextField
          label={t('settings.apps.name')}
          autoComplete="off"
          maxLength={60}
          value={name}
          onChange={(event) => setName(event.target.value)}
          error={empty && !name.trim() ? t('settings.apps.problems.name') : undefined}
        />
        <Select
          label={t('settings.apps.scope')}
          value={scope}
          onChange={(e) => setScope(e.target.value)}
        >
          <option value="read">{t('settings.apps.scopes.read')}</option>
          <option value="send">{t('settings.apps.scopes.send')}</option>
        </Select>
        <Select
          label={t('settings.apps.lifetime')}
          value={days}
          onChange={(e) => setDays(e.target.value)}
        >
          {lifetimes.map((d) => (
            <option key={d} value={d}>
              {t('settings.apps.days', { count: d })}
            </option>
          ))}
        </Select>
        <TextField
          label={t('settings.apps.password')}
          type="password"
          autoComplete="current-password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
          error={empty && !password ? t('settings.apps.problems.password') : undefined}
        />
        <p className="text-secondary text-muted">{t('settings.apps.storedNote')}</p>
        {failure && (
          <p role="alert" className="text-secondary text-warning">
            {failure}
          </p>
        )}
        <div>
          <Button type="submit" disabled={create.isPending} aria-busy={create.isPending}>
            {t('settings.apps.create')}
          </Button>
        </div>
      </form>

      {create.data && (
        <Once
          label={t('settings.apps.key')}
          value={create.data.token}
          note={t('settings.apps.keyNote')}
        />
      )}

      {tokens.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(tokens.error, t)}
        </p>
      )}
      {tokens.data && tokens.data.items.length === 0 && (
        <p className="text-secondary text-muted">{t('settings.apps.none')}</p>
      )}
      {tokens.data && tokens.data.items.length > 0 && (
        <ul aria-label={t('settings.apps.list')} className="flex flex-col gap-3">
          {tokens.data.items.map((token) => (
            <li key={token.id} className="flex flex-col gap-3 rounded-md border border-line p-3">
              <div className="flex items-start justify-between gap-3">
                <div className="flex min-w-0 flex-col gap-0.5">
                  <span className="truncate text-base font-medium text-ink">{token.name}</span>
                  <span className="text-secondary text-muted">
                    {t(`settings.apps.scopes.${token.scope === 'send' ? 'send' : 'read'}`)} ·{' '}
                    {t('settings.apps.until', { date: date(token.expiresAt) })} ·{' '}
                    {token.lastUsedAt
                      ? t('settings.apps.used', { date: date(token.lastUsedAt) })
                      : t('settings.apps.neverUsed')}
                  </span>
                </div>
                <IconButton
                  aria-label={t('settings.apps.revoke', { name: token.name })}
                  disabled={revoke.isPending}
                  onClick={() => revoke.mutate(token.id)}
                >
                  <Trash2 size={18} strokeWidth={1.8} aria-hidden />
                </IconButton>
              </div>
              {tokens.data.webhooksEnabled && <WebhookEditor token={token} />}
            </li>
          ))}
        </ul>
      )}
      {revoke.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(revoke.error, t)}
        </p>
      )}
    </div>
  );
}
