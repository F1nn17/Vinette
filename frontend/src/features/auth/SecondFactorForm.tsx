import { KeyRound } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { ApiError } from '@/shared/api/client';
import type { Translate } from '@/shared/api/describe-error';
import { PasskeyError, passkeysSupported, signWithPasskey } from '@/shared/lib/webauthn';
import { Button, TextField } from '@/shared/ui';
import {
  fetchPasskeySignInOptions,
  verifySecondFactorCode,
  verifySecondFactorPasskey,
  type LoginResult,
} from './api';

type Mode = 'code' | 'recovery';

/** A text for the user for a failed second step (no technical wording, see docs/design/DESIGN.md). */
function stepError(error: unknown, t: Translate): { text: string; expired: boolean } {
  if (error instanceof PasskeyError) {
    return { text: t(`login.secondStep.passkey_${error.reason}`), expired: false };
  }
  if (error instanceof ApiError) {
    if (error.code === 'too_many_requests') {
      const minutes = Math.max(1, Math.ceil((error.retryAfterSeconds ?? 60) / 60));
      return { text: t('login.errors.too_many_requests', { minutes }), expired: false };
    }
    if (error.code === 'second_factor_invalid') {
      return { text: t('login.secondStep.errors.second_factor_invalid'), expired: false };
    }
    // The waiting sign-in has run out (or was ended): start again from the password.
    if (error.code === 'unauthorized') {
      return { text: t('login.secondStep.errors.expired'), expired: true };
    }
    if (error.code === 'shared_state_reset') {
      return { text: t('login.errors.shared_state_reset'), expired: false };
    }
    if (error.code === 'two_factor_unavailable') {
      return { text: t('login.secondStep.errors.two_factor_unavailable'), expired: false };
    }
  }
  if (error instanceof TypeError) return { text: t('login.errors.network'), expired: false };
  return { text: t('login.secondStep.errors.unknown'), expired: false };
}

/**
 * The second step of signing in (VIN-213): the password was right; now the code of the authenticator app, a recovery code, or a passkey. Nothing
 * is signed in until this passes. "Back" returns to the password.
 */
export function SecondFactorForm({
  methods,
  onDone,
  onBack,
}: {
  methods: readonly string[];
  onDone: (result: LoginResult) => void;
  /** Back to the password; `message` says why when the step ended by itself. */
  onBack: (message?: string) => void;
}) {
  const { t } = useTranslation();
  const hasAuthenticator = methods.includes('authenticator');
  const hasPasskey = methods.includes('passkey') && passkeysSupported();
  const [mode, setMode] = useState<Mode>(hasAuthenticator ? 'code' : 'recovery');
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function run(action: () => Promise<LoginResult>) {
    setBusy(true);
    setError(null);
    try {
      onDone(await action());
    } catch (failure) {
      const { text, expired } = stepError(failure, t);
      if (expired) return onBack(text);
      setError(text);
      setBusy(false);
    }
  }

  function submit(event: FormEvent) {
    event.preventDefault();
    if (busy) return;
    if (!code.trim()) return setError(t('login.secondStep.errors.empty'));
    void run(() => verifySecondFactorCode(code.trim()));
  }

  function withPasskey() {
    if (busy) return;
    void run(async () => {
      const { options, ticket } = await fetchPasskeySignInOptions();
      return verifySecondFactorPasskey(ticket, await signWithPasskey(options));
    });
  }

  return (
    <div className="flex flex-col gap-5">
      <p className="text-secondary text-text-2">{t('login.secondStep.lead')}</p>
      <form onSubmit={submit} noValidate className="flex flex-col gap-5">
        <TextField
          key={mode}
          label={t(`login.secondStep.${mode}.label`)}
          hint={t(`login.secondStep.${mode}.hint`)}
          name="one-time-code"
          autoComplete="one-time-code"
          autoCapitalize="none"
          spellCheck={false}
          inputMode={mode === 'code' ? 'numeric' : 'text'}
          autoFocus
          value={code}
          onChange={(event) => setCode(event.target.value)}
        />

        {error && (
          <p
            role="alert"
            className="rounded-sm bg-warning-bg px-3 py-2.5 text-secondary text-warning"
          >
            {error}
          </p>
        )}

        <Button type="submit" size="xl" fullWidth disabled={busy} aria-busy={busy}>
          {busy ? t('login.secondStep.submitting') : t('login.secondStep.submit')}
        </Button>
      </form>

      {hasPasskey && (
        <Button
          type="button"
          variant="secondary"
          size="xl"
          fullWidth
          disabled={busy}
          onClick={withPasskey}
        >
          <KeyRound size={18} strokeWidth={1.8} aria-hidden="true" />
          {t('login.secondStep.passkey')}
        </Button>
      )}

      <div className="flex flex-wrap justify-between gap-3 text-secondary">
        {hasAuthenticator && (
          <button
            type="button"
            className="rounded-xs text-accent underline-offset-2 hover:underline"
            onClick={() => {
              setMode(mode === 'code' ? 'recovery' : 'code');
              setCode('');
              setError(null);
            }}
          >
            {mode === 'code' ? t('login.secondStep.useRecovery') : t('login.secondStep.useCode')}
          </button>
        )}
        <button
          type="button"
          className="rounded-xs text-muted underline-offset-2 hover:underline"
          onClick={() => onBack()}
        >
          {t('login.secondStep.back')}
        </button>
      </div>
    </div>
  );
}
