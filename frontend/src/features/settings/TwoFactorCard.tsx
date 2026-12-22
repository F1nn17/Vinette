import { Copy, KeyRound, Smartphone, Trash2 } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { ApiError } from '@/shared/api/client';
import { describeApiError, type Translate } from '@/shared/api/describe-error';
import { ForwardingNotice } from '@/features/filters/ForwardingNotice';
import { useCanUseAppTokens, useSecondFactorPolicy } from '@/features/auth';
import { useAppTokens } from './app-tokens';
import { TokensNotice } from './TokensNotice';
import { PasskeyError, createPasskey, passkeysSupported } from '@/shared/lib/webauthn';
import { Button, Checkbox, Dialog, IconButton, QrCode, TextField } from '@/shared/ui';
import {
  useOtherSessions,
  useTwoFactor,
  useTwoFactorActions,
  type AuthenticatorSetup,
  type OtherSessionsReason,
  type PasskeyInfo,
} from './two-factor';

type Flow =
  | { kind: 'setupAuthenticator' }
  | { kind: 'addPasskey' }
  | { kind: 'disableAuthenticator' }
  | { kind: 'newCodes' }
  | { kind: 'removePasskey'; passkey: PasskeyInfo }
  | { kind: 'codes'; codes: string[]; after: OtherSessionsReason }
  | { kind: 'others'; after: OtherSessionsReason };

/** A text for a failed change of the second factor. */
function failureText(error: unknown, t: Translate): string {
  if (error instanceof PasskeyError) return t(`settings.twoFactor.passkey_${error.reason}`);
  if (error instanceof ApiError) {
    if (
      [
        'wrong_password',
        'second_factor_invalid',
        'two_factor_conflict',
        'two_factor_unavailable',
      ].includes(error.code ?? '')
    ) {
      return t(`settings.twoFactor.errors.${error.code}`);
    }
  }
  return describeApiError(error, t);
}

/** The password, asked for again before a change (the server asks for it too). */
function PasswordField({
  value,
  onChange,
}: {
  value: string;
  onChange: (password: string) => void;
}) {
  const { t } = useTranslation();
  return (
    <TextField
      label={t('settings.twoFactor.password')}
      type="password"
      autoComplete="current-password"
      autoFocus
      value={value}
      onChange={(event) => onChange(event.target.value)}
    />
  );
}

function ErrorLine({ error }: { error: unknown }) {
  const { t } = useTranslation();
  if (!error) return null;
  return (
    <p role="alert" className="text-secondary text-warning">
      {failureText(error, t)}
    </p>
  );
}

/** "Enter your password to confirm", for the changes that need nothing else. */
function ConfirmDialog({
  title,
  body,
  confirm,
  pending,
  error,
  onConfirm,
  onClose,
}: {
  title: string;
  body: string;
  confirm: string;
  pending: boolean;
  error: unknown;
  onConfirm: (password: string) => void;
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const [password, setPassword] = useState('');
  function submit(event: FormEvent) {
    event.preventDefault();
    if (password && !pending) onConfirm(password);
  }
  return (
    <Dialog open onClose={onClose} title={title} closeLabel={t('common.close')}>
      <form onSubmit={submit} noValidate className="flex flex-col gap-4">
        <p className="text-base text-text-2">{body}</p>
        <PasswordField value={password} onChange={setPassword} />
        <ErrorLine error={error} />
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={!password || pending} aria-busy={pending}>
            {confirm}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

/** Adding the authenticator app: the password, then the key to put into the app and the first code it shows. */
function SetupAuthenticatorDialog({
  onClose,
  onDone,
}: {
  onClose: () => void;
  onDone: (codes: string[]) => void;
}) {
  const { t } = useTranslation();
  const { beginAuthenticator, enableAuthenticator } = useTwoFactorActions();
  const [password, setPassword] = useState('');
  const [setup, setSetup] = useState<AuthenticatorSetup | null>(null);
  const [code, setCode] = useState('');

  function begin(event: FormEvent) {
    event.preventDefault();
    if (password) beginAuthenticator.mutate(password, { onSuccess: setSetup });
  }

  function enable(event: FormEvent) {
    event.preventDefault();
    if (!setup || !code.trim()) return;
    enableAuthenticator.mutate(
      { ticket: setup.ticket, code: code.trim() },
      { onSuccess: (done) => onDone(done.recoveryCodes) },
    );
  }

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('settings.twoFactor.authenticator.setupTitle')}
      closeLabel={t('common.close')}
    >
      {setup ? (
        <form onSubmit={enable} noValidate className="flex flex-col gap-4">
          <p className="text-base text-text-2">
            {t('settings.twoFactor.authenticator.setupSteps')}
          </p>
          <div className="flex flex-col items-start gap-2">
            <QrCode value={setup.uri} label={t('settings.twoFactor.authenticator.qr')} />
            <p className="text-secondary text-muted">
              {t('settings.twoFactor.authenticator.qrHint')}
            </p>
          </div>
          <div className="flex flex-col gap-1">
            <p className="text-secondary text-muted">{t('settings.twoFactor.authenticator.key')}</p>
            <code
              data-testid="authenticator-key"
              className="rounded-sm bg-bg px-3 py-2 font-mono text-base tracking-wider break-all select-all"
            >
              {setup.secret.match(/.{1,4}/g)?.join(' ')}
            </code>
            <a
              href={setup.uri}
              className="w-fit text-secondary text-accent underline-offset-2 hover:underline"
            >
              {t('settings.twoFactor.authenticator.openInApp')}
            </a>
          </div>
          <TextField
            label={t('settings.twoFactor.authenticator.code')}
            hint={t('settings.twoFactor.authenticator.codeHint')}
            name="one-time-code"
            autoComplete="one-time-code"
            inputMode="numeric"
            autoFocus
            value={code}
            onChange={(event) => setCode(event.target.value)}
          />
          <ErrorLine error={enableAuthenticator.error} />
          <div className="flex justify-end gap-2">
            <Button type="button" variant="ghost" onClick={onClose}>
              {t('common.cancel')}
            </Button>
            <Button
              type="submit"
              disabled={!code.trim() || enableAuthenticator.isPending}
              aria-busy={enableAuthenticator.isPending}
            >
              {t('settings.twoFactor.authenticator.enable')}
            </Button>
          </div>
        </form>
      ) : (
        <form onSubmit={begin} noValidate className="flex flex-col gap-4">
          <p className="text-base text-text-2">
            {t('settings.twoFactor.authenticator.setupIntro')}
          </p>
          <PasswordField value={password} onChange={setPassword} />
          <ErrorLine error={beginAuthenticator.error} />
          <div className="flex justify-end gap-2">
            <Button type="button" variant="ghost" onClick={onClose}>
              {t('common.cancel')}
            </Button>
            <Button
              type="submit"
              disabled={!password || beginAuthenticator.isPending}
              aria-busy={beginAuthenticator.isPending}
            >
              {t('settings.twoFactor.next')}
            </Button>
          </div>
        </form>
      )}
    </Dialog>
  );
}

/** Adding a passkey: a name, the password; then the browser asks the person to confirm with the key, the phone or the computer's own unlock. */
function AddPasskeyDialog({
  onClose,
  onDone,
}: {
  onClose: () => void;
  onDone: (codes: string[]) => void;
}) {
  const { t } = useTranslation();
  const { beginPasskey, addPasskey } = useTwoFactorActions();
  const [name, setName] = useState('');
  const [password, setPassword] = useState('');
  const [failure, setFailure] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!name.trim() || !password || busy) return;
    setBusy(true);
    setFailure(null);
    try {
      const { options, ticket } = await beginPasskey.mutateAsync(password);
      const response = await createPasskey(options);
      const done = await addPasskey.mutateAsync({ ticket, name: name.trim(), response });
      onDone(done.recoveryCodes);
    } catch (error) {
      setFailure(error);
      setBusy(false);
    }
  }

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('settings.twoFactor.passkeys.addTitle')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={(event) => void submit(event)} noValidate className="flex flex-col gap-4">
        <p className="text-base text-text-2">{t('settings.twoFactor.passkeys.addIntro')}</p>
        <TextField
          label={t('settings.twoFactor.passkeys.name')}
          hint={t('settings.twoFactor.passkeys.nameHint')}
          maxLength={60}
          autoFocus
          value={name}
          onChange={(event) => setName(event.target.value)}
        />
        <TextField
          label={t('settings.twoFactor.password')}
          type="password"
          autoComplete="current-password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
        />
        <ErrorLine error={failure} />
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={!name.trim() || !password || busy} aria-busy={busy}>
            {t('settings.twoFactor.passkeys.add')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

/** After a change of the second step: end the other sessions or keep them (ASVS 7.4.3); closing the window keeps them. The server records the choice. */
function OtherSessionsDialog({
  after,
  onClose,
}: {
  after: OtherSessionsReason;
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const choose = useOtherSessions();
  const pick = (end: boolean) =>
    !choose.isPending &&
    choose.mutate({ end, after }, end ? { onSuccess: onClose } : { onSettled: onClose });
  return (
    <Dialog
      open
      onClose={() => pick(false)}
      title={t('settings.twoFactor.otherSessions.title')}
      closeLabel={t('common.close')}
    >
      <div className="flex flex-col gap-4">
        <p className="text-base text-text-2">{t('settings.twoFactor.otherSessions.body')}</p>
        <ErrorLine error={choose.error} />
        <div className="flex justify-end gap-2">
          <Button
            type="button"
            variant="ghost"
            disabled={choose.isPending}
            onClick={() => pick(false)}
          >
            {t('settings.twoFactor.otherSessions.keep')}
          </Button>
          <Button type="button" disabled={choose.isPending} onClick={() => pick(true)}>
            {t('settings.twoFactor.otherSessions.end')}
          </Button>
        </div>
      </div>
    </Dialog>
  );
}

/** The recovery codes, shown once: they are written down now or lost. */
function RecoveryCodesDialog({ codes, onClose }: { codes: string[]; onClose: () => void }) {
  const { t } = useTranslation();
  const [copied, setCopied] = useState(false);
  const [saved, setSaved] = useState(false);

  async function copy() {
    try {
      await navigator.clipboard.writeText(codes.join('\n'));
      setCopied(true);
    } catch {
      setCopied(false); // the codes are on the screen; copying is a convenience
    }
  }

  return (
    <Dialog
      open
      onClose={() => saved && onClose()}
      title={t('settings.twoFactor.codes.title')}
      closeLabel={t('common.close')}
    >
      <div className="flex flex-col gap-4">
        <p className="text-base text-text-2">{t('settings.twoFactor.codes.intro')}</p>
        <ul
          data-testid="recovery-codes"
          className="grid grid-cols-2 gap-x-4 gap-y-1 rounded-sm bg-bg px-4 py-3 font-mono text-base"
        >
          {codes.map((code) => (
            <li key={code}>{code}</li>
          ))}
        </ul>
        <div className="flex flex-wrap items-center gap-3">
          <Button type="button" variant="secondary" onClick={() => void copy()}>
            <Copy size={18} strokeWidth={1.8} aria-hidden="true" />
            {t('settings.twoFactor.codes.copy')}
          </Button>
          {copied && (
            <p role="status" className="text-secondary text-text-2">
              {t('settings.twoFactor.codes.copied')}
            </p>
          )}
        </div>
        <Checkbox
          label={t('settings.twoFactor.codes.saved')}
          checked={saved}
          onChange={(event) => setSaved(event.target.checked)}
        />
        <div className="flex justify-end">
          <Button type="button" disabled={!saved} onClick={onClose}>
            {t('settings.twoFactor.codes.done')}
          </Button>
        </div>
      </div>
    </Dialog>
  );
}

/**
 * The "Second step of sign-in" card of the settings (VIN-213): the authenticator app, passkeys and recovery codes. Every change asks for the password again.
 */
// eslint-disable-next-line complexity -- 33 when the limit of 25 was introduced (VIN-316).
export function TwoFactorCard() {
  const { t, i18n } = useTranslation();
  const status = useTwoFactor();
  const actions = useTwoFactorActions();
  const [flow, setFlow] = useState<Flow | null>(null);
  const [justTurnedOn, setJustTurnedOn] = useState(false);
  // Keys for scripts open the mailbox without the second step, so they are named when it is turned on (VIN-273).
  const canUseAppTokens = useCanUseAppTokens();
  const policy = useSecondFactorPolicy();
  const keys = useAppTokens(canUseAppTokens).data?.items ?? [];
  const close = () => setFlow(null);

  if (status.isPending) {
    return (
      <p role="status" className="text-muted">
        {t('common.loading')}
      </p>
    );
  }
  if (status.isError) {
    return (
      <p role="alert" className="text-text-2">
        {describeApiError(status.error, t)}
      </p>
    );
  }

  const data = status.data;
  const canPasskeys = data.passkeysAvailable && passkeysSupported();
  const anyFactor = data.authenticatorEnabled || data.passkeys.length > 0;
  // Where the administrator asks for the second step (VIN-305), the last way of taking it stays: the server refuses to remove it too.
  const keepAuthenticator = policy.required && data.passkeys.length === 0;
  const keepPasskey = policy.required && !data.authenticatorEnabled && data.passkeys.length <= 1;
  const dateOf = (iso: string) =>
    new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium' }).format(new Date(iso));

  return (
    <div className="flex flex-col gap-6">
      <div className="flex flex-col gap-2">
        <h3 className="flex items-center gap-2 text-base font-bold text-ink">
          <Smartphone size={18} strokeWidth={1.8} aria-hidden="true" />
          {t('settings.twoFactor.authenticator.title')}
        </h3>
        <p className="text-secondary text-muted">{t('settings.twoFactor.authenticator.hint')}</p>
        {data.authenticatorEnabled ? (
          <div className="flex flex-wrap items-center gap-3">
            <p role="status" className="text-secondary text-text-2">
              {t('settings.twoFactor.authenticator.on')}
            </p>
            <Button
              variant="secondary"
              disabled={keepAuthenticator}
              onClick={() => setFlow({ kind: 'disableAuthenticator' })}
            >
              {t('settings.twoFactor.authenticator.disable')}
            </Button>
          </div>
        ) : (
          <div>
            <Button variant="secondary" onClick={() => setFlow({ kind: 'setupAuthenticator' })}>
              {t('settings.twoFactor.authenticator.add')}
            </Button>
          </div>
        )}
      </div>

      {canPasskeys && (
        <div className="flex flex-col gap-2">
          <h3 className="flex items-center gap-2 text-base font-bold text-ink">
            <KeyRound size={18} strokeWidth={1.8} aria-hidden="true" />
            {t('settings.twoFactor.passkeys.title')}
          </h3>
          <p className="text-secondary text-muted">{t('settings.twoFactor.passkeys.hint')}</p>
          {data.passkeys.length > 0 && (
            <ul className="flex flex-col divide-y divide-line rounded-sm border border-line">
              {data.passkeys.map((passkey) => (
                <li key={passkey.id} className="flex items-center justify-between gap-3 px-3 py-2">
                  <div className="min-w-0">
                    <p className="truncate text-base font-medium text-ink">{passkey.name}</p>
                    <p className="text-secondary text-muted">
                      {passkey.lastUsedAt
                        ? t('settings.twoFactor.passkeys.lastUsed', {
                            date: dateOf(passkey.lastUsedAt),
                          })
                        : t('settings.twoFactor.passkeys.added', {
                            date: dateOf(passkey.createdAt),
                          })}
                    </p>
                  </div>
                  <IconButton
                    aria-label={t('settings.twoFactor.passkeys.remove', { name: passkey.name })}
                    disabled={keepPasskey}
                    onClick={() => setFlow({ kind: 'removePasskey', passkey })}
                  >
                    <Trash2 size={18} strokeWidth={1.8} />
                  </IconButton>
                </li>
              ))}
            </ul>
          )}
          <div>
            <Button variant="secondary" onClick={() => setFlow({ kind: 'addPasskey' })}>
              {t('settings.twoFactor.passkeys.add')}
            </Button>
          </div>
        </div>
      )}

      {anyFactor && (
        <div className="flex flex-col gap-2">
          <h3 className="text-base font-bold text-ink">{t('settings.twoFactor.codes.heading')}</h3>
          <p className="text-secondary text-muted">
            {t('settings.twoFactor.codes.left', { count: data.recoveryCodesLeft })}
          </p>
          <div>
            <Button variant="secondary" onClick={() => setFlow({ kind: 'newCodes' })}>
              {t('settings.twoFactor.codes.make')}
            </Button>
          </div>
        </div>
      )}

      {policy.required && anyFactor && (
        <p className="text-secondary text-muted">{t('settings.twoFactor.requiredNote')}</p>
      )}

      {justTurnedOn && canUseAppTokens && <TokensNotice tokens={keys} />}
      {justTurnedOn && <ForwardingNotice />}

      {flow?.kind === 'setupAuthenticator' && (
        <SetupAuthenticatorDialog
          onClose={close}
          onDone={(codes) => {
            setJustTurnedOn(true);
            setFlow(
              codes.length > 0
                ? { kind: 'codes', codes, after: 'authenticatorOn' }
                : { kind: 'others', after: 'authenticatorOn' },
            );
          }}
        />
      )}
      {flow?.kind === 'addPasskey' && (
        <AddPasskeyDialog
          onClose={close}
          onDone={(codes) => {
            setJustTurnedOn(true);
            setFlow(
              codes.length > 0
                ? { kind: 'codes', codes, after: 'passkeyAdded' }
                : { kind: 'others', after: 'passkeyAdded' },
            );
          }}
        />
      )}
      {flow?.kind === 'disableAuthenticator' && (
        <ConfirmDialog
          title={t('settings.twoFactor.authenticator.disableTitle')}
          body={t('settings.twoFactor.authenticator.disableBody')}
          confirm={t('settings.twoFactor.authenticator.disable')}
          pending={actions.disableAuthenticator.isPending}
          error={actions.disableAuthenticator.error}
          onConfirm={(password) =>
            actions.disableAuthenticator.mutate(password, {
              onSuccess: () => setFlow({ kind: 'others', after: 'authenticatorOff' }),
            })
          }
          onClose={close}
        />
      )}
      {flow?.kind === 'removePasskey' && (
        <ConfirmDialog
          title={t('settings.twoFactor.passkeys.removeTitle', { name: flow.passkey.name })}
          body={t('settings.twoFactor.passkeys.removeBody')}
          confirm={t('settings.twoFactor.passkeys.removeConfirm')}
          pending={actions.removePasskey.isPending}
          error={actions.removePasskey.error}
          onConfirm={(currentPassword) =>
            actions.removePasskey.mutate(
              { id: flow.passkey.id, currentPassword },
              { onSuccess: () => setFlow({ kind: 'others', after: 'passkeyRemoved' }) },
            )
          }
          onClose={close}
        />
      )}
      {flow?.kind === 'newCodes' && (
        <ConfirmDialog
          title={t('settings.twoFactor.codes.makeTitle')}
          body={t('settings.twoFactor.codes.makeBody')}
          confirm={t('settings.twoFactor.codes.make')}
          pending={actions.newRecoveryCodes.isPending}
          error={actions.newRecoveryCodes.error}
          onConfirm={(password) =>
            actions.newRecoveryCodes.mutate(password, {
              onSuccess: (made) =>
                setFlow({ kind: 'codes', codes: made.recoveryCodes, after: 'recoveryCodes' }),
            })
          }
          onClose={close}
        />
      )}
      {flow?.kind === 'codes' && (
        <RecoveryCodesDialog
          codes={flow.codes}
          onClose={() => setFlow({ kind: 'others', after: flow.after })}
        />
      )}
      {flow?.kind === 'others' && <OtherSessionsDialog after={flow.after} onClose={close} />}
    </div>
  );
}
