import { Eye, EyeOff } from 'lucide-react';
import { useQuery } from '@tanstack/react-query';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { useSearchParams } from 'react-router';
import { ApiError } from '@/shared/api/client';
import type { Translate } from '@/shared/api/describe-error';
import { getBranding, getEmbeddedAuthConfig } from '@/shared/lib/branding';
import { Button, Checkbox, IconButton, Logo, TextField } from '@/shared/ui';
import { fetchAuthConfig, logout, SSO_START_URL } from './api';
import { SecondFactorForm } from './SecondFactorForm';
import { useSession } from './session-context';
import { useDocumentTitle } from '@/shared/lib/document-title';

/** Maps an error of the sign-in call to a text for the user (no technical wording, see docs/design/DESIGN.md). */
function errorMessage(error: unknown, t: Translate) {
  if (error instanceof ApiError) {
    if (error.code === 'too_many_requests') {
      const minutes = Math.max(1, Math.ceil((error.retryAfterSeconds ?? 60) / 60));
      return t('login.errors.too_many_requests', { minutes });
    }
    if (
      error.code === 'invalid_credentials' ||
      error.code === 'mail_unavailable' ||
      error.code === 'shared_state_reset' ||
      error.code === 'validation_failed'
    ) {
      return t(`login.errors.${error.code}`);
    }
  }
  // fetch rejects with a TypeError when the browser cannot reach the application at all.
  if (error instanceof TypeError) return t('login.errors.network');
  return t('login.errors.unknown');
}

function LoginForm() {
  const { t } = useTranslation();
  const { signIn, finishSignIn, notice } = useSession();
  // Set when the password was right and the second step is asked for next.
  const [secondFactor, setSecondFactor] = useState<string[] | null>(null);
  const [address, setAddress] = useState('');
  const [password, setPassword] = useState('');
  const [rememberMe, setRememberMe] = useState(false);
  const [showPassword, setShowPassword] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [fieldErrors, setFieldErrors] = useState<{ address?: string; password?: string }>({});
  const [formError, setFormError] = useState<string | null>(null);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting) return;

    const errors = {
      address: address.trim() ? undefined : t('login.errors.addressRequired'),
      password: password ? undefined : t('login.errors.passwordRequired'),
    };
    setFieldErrors(errors);
    setFormError(null);
    if (errors.address || errors.password) return;

    setSubmitting(true);
    try {
      const result = await signIn(address.trim(), password, rememberMe);
      if (result) {
        setSecondFactor(result.secondFactorMethods);
        setSubmitting(false);
      }
      // Otherwise the session provider now knows the user and the route guard leaves this screen.
    } catch (error) {
      setFormError(errorMessage(error, t));
      setSubmitting(false);
    }
  }

  if (secondFactor) {
    return (
      <SecondFactorForm
        methods={secondFactor}
        onDone={(result) => finishSignIn(result.address)}
        onBack={(message) => {
          // The waiting sign-in is ended on the server too, instead of waiting for it to run out.
          void logout().catch(() => undefined);
          setSecondFactor(null);
          setPassword('');
          setFormError(message ?? null);
        }}
      />
    );
  }

  return (
    <form onSubmit={(event) => void onSubmit(event)} noValidate className="flex flex-col gap-5">
      <TextField
        label={t('login.address')}
        type="email"
        name="username"
        autoComplete="username"
        autoCapitalize="none"
        spellCheck={false}
        inputMode="email"
        autoFocus
        placeholder={t('login.addressPlaceholder')}
        value={address}
        onChange={(event) => setAddress(event.target.value)}
        error={fieldErrors.address}
      />
      <TextField
        label={t('login.password')}
        type={showPassword ? 'text' : 'password'}
        name="password"
        autoComplete="current-password"
        value={password}
        onChange={(event) => setPassword(event.target.value)}
        error={fieldErrors.password}
        endSlot={
          <IconButton
            aria-label={showPassword ? t('login.hidePassword') : t('login.showPassword')}
            onClick={() => setShowPassword((visible) => !visible)}
          >
            {showPassword ? (
              <EyeOff size={18} strokeWidth={1.8} />
            ) : (
              <Eye size={18} strokeWidth={1.8} />
            )}
          </IconButton>
        }
      />
      <Checkbox
        label={t('login.remember')}
        checked={rememberMe}
        onChange={(event) => setRememberMe(event.target.checked)}
      />

      {notice === 'sessionRevoked' && !formError && (
        <p
          role="status"
          className="rounded-sm bg-warning-bg px-3 py-2.5 text-secondary text-warning"
        >
          {t('errors.session_revoked')}
        </p>
      )}

      {formError && (
        <p
          role="alert"
          className="rounded-sm bg-warning-bg px-3 py-2.5 text-secondary text-warning"
        >
          {formError}
        </p>
      )}

      <Button type="submit" size="xl" fullWidth disabled={submitting} aria-busy={submitting}>
        {submitting ? t('login.submitting') : t('login.submit')}
      </Button>
    </form>
  );
}

const SSO_ERRORS = [
  'failed',
  'denied',
  'unavailable',
  'unverified',
  'subjectMismatch',
  'assurance',
  'reset',
  'stale',
] as const;

/**
 * Sign-in through the organization's identity provider (docs/design/DESIGN.md section 7): one button in place of the fields. The browser
 * leaves for the provider and comes back to this screen with `?sso=` when it did not work.
 */
function SsoSignIn({ displayName }: { displayName: string | null | undefined }) {
  const { t } = useTranslation();
  const [params] = useSearchParams();
  const [leaving, setLeaving] = useState(false);
  const reason = SSO_ERRORS.find((known) => known === params.get('sso'));

  return (
    <div className="flex flex-col gap-5">
      {reason && (
        <p
          role="alert"
          className="rounded-sm bg-warning-bg px-3 py-2.5 text-secondary text-warning"
        >
          {t(`login.ssoErrors.${reason}`)}
        </p>
      )}
      <Button
        type="button"
        size="xl"
        fullWidth
        disabled={leaving}
        aria-busy={leaving}
        onClick={() => {
          setLeaving(true);
          window.location.assign(SSO_START_URL);
        }}
      >
        {leaving
          ? t('login.ssoRedirecting')
          : displayName
            ? t('login.ssoNamed', { name: displayName })
            : t('login.sso')}
      </Button>
      <p className="text-meta text-muted">{t('login.ssoNote')}</p>
    </div>
  );
}

/** Where "Powered by Vinette" leads: the project's page. */
const POWERED_BY_URL = 'https://github.com/F1nn17/Vinette';

/**
 * The sign-in screen (docs/design/DESIGN.md section 7): a dark brand panel and the form card. The panel is left out on
 * narrow screens, where the logo moves above the card. Where people sign in through their organization the card holds
 * one button instead of the fields.
 */
export function LoginScreen() {
  const { t } = useTranslation();
  useDocumentTitle(t('login.title'));
  const { name, headline, tagline, poweredBy } = getBranding();
  // Which way to sign in. The server writes it into the page, so it is known at the first render; without that (the dev server) it is asked for,
  // and until the answer comes nothing is shown (no flash of the wrong form). A failed answer falls back to the password form.
  const authConfig = useQuery({
    queryKey: ['auth-config'],
    queryFn: ({ signal }) => fetchAuthConfig(signal),
    initialData: getEmbeddedAuthConfig() ?? undefined,
    staleTime: Infinity,
    retry: false,
  });
  const sso = authConfig.data?.mode === 'oidc';

  return (
    <div className="grid min-h-screen bg-bg md:grid-cols-[560px_1fr]">
      <aside className="hidden flex-col justify-between bg-panel px-14 py-12 text-panel-text md:flex">
        <Logo size={40} variant="dark" />
        <div className="flex flex-col gap-5">
          <p className="text-display leading-[1.15] font-bold tracking-[-0.02em] whitespace-pre-line">
            {headline?.trim() ? headline : t('login.headline')}
          </p>
          <p className="max-w-[44ch] text-lead leading-relaxed text-panel-text-2">
            {tagline?.trim() ? tagline : t('login.tagline')}
          </p>
        </div>
        <p className="text-secondary text-panel-text-3">© {name}</p>
      </aside>

      <main className="flex flex-col items-center justify-center gap-8 px-4 py-10">
        <Logo size={32} variant="light" className="md:hidden" />
        <div className="w-full max-w-[480px] rounded-2xl border border-line bg-surface p-10 max-sm:p-6">
          <h1 className="text-form font-bold text-ink">{t('login.title')}</h1>
          <p className="mt-1.5 mb-6 text-secondary text-muted">
            {sso ? t('login.ssoSubtitle') : t('login.subtitle')}
          </p>
          {authConfig.isPending ? null : sso ? (
            <SsoSignIn displayName={authConfig.data?.displayName} />
          ) : (
            <LoginForm />
          )}
        </div>
        {poweredBy && (
          <p className="text-secondary text-muted">
            <a
              href={POWERED_BY_URL}
              target="_blank"
              rel="noopener noreferrer"
              className="rounded-xs underline-offset-2 hover:underline"
            >
              {t('login.poweredBy')}
            </a>
          </p>
        )}
      </main>
    </div>
  );
}
