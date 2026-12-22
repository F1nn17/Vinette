import { X } from 'lucide-react';
import { lazy, Suspense, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Chip, IconButton, Select } from '@/shared/ui';
import { LANGUAGES, normaliseLanguage } from '@/shared/i18n/language';
import { setThemePreference, THEME_PREFERENCES, useThemePreference } from '@/shared/theme';
import {
  UNDO_SEND_CHOICES,
  useSettings,
  useUntrustImageSender,
  useUpdateSettings,
  type ListDensity,
} from './api';
import {
  useCanChangePassword,
  useCanTransfer,
  useCanUseAppTokens,
  useCanUseTwoFactor,
} from '@/features/auth';
import { FoldersEditor } from '@/features/mailbox/FoldersEditor';
import { NotificationsCard } from '@/features/notifications/NotificationsCard';
import { IdentitiesEditor } from './IdentitiesEditor';
import { PasswordCard } from './PasswordCard';
import { SessionsCard } from './SessionsCard';

import { SignaturesEditor } from './SignaturesEditor';
import { TemplatesEditor } from './TemplatesEditor';
import { TwoFactorCard } from './TwoFactorCard';

// The keys of mail encryption bring their own code: loaded when the section is shown, not with the first page.
const SmimeCard = lazy(() =>
  import('@/features/smime/SmimeCard').then((m) => ({ default: m.SmimeCard })),
);
const PgpCard = lazy(() => import('@/features/pgp/PgpCard').then((m) => ({ default: m.PgpCard })));

// Taking a folder out and the keys for scripts are rarely used: loaded when the section is shown.
const UserDataCard = lazy(() =>
  import('./UserDataCard').then((m) => ({ default: m.UserDataCard })),
);
const TransferCard = lazy(() =>
  import('./TransferCard').then((m) => ({ default: m.TransferCard })),
);
const AppTokensCard = lazy(() =>
  import('./AppTokensCard').then((m) => ({ default: m.AppTokensCard })),
);

const DENSITIES: ListDensity[] = ['comfortable', 'compact'];

function Section({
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

/**
 * The settings (DESIGN.md §5, "Настройки", decided by the owner in VIN-112): the look of the list, the language, the signatures and the senders
 * whose pictures are shown without asking. Every change is saved on the server at once and shown at once, there is no "Save" button
 * (only the signatures are a form of their own, as a whole list is edited there).
 */
export function SettingsScreen() {
  const { t } = useTranslation();
  const settings = useSettings();
  const update = useUpdateSettings();
  const untrust = useUntrustImageSender();
  const canChangePassword = useCanChangePassword();
  const canUseTwoFactor = useCanUseTwoFactor();
  const canTransfer = useCanTransfer();
  const canUseAppTokens = useCanUseAppTokens();
  const theme = useThemePreference();

  if (settings.isPending) {
    return (
      <p role="status" className="p-6 text-muted">
        {t('common.loading')}
      </p>
    );
  }
  if (settings.isError) {
    return (
      <p role="alert" className="p-6 text-text-2">
        {describeApiError(settings.error, t)}
      </p>
    );
  }

  const data = settings.data;
  const language = normaliseLanguage(data.language) ?? '';
  const senders = data.trustedImageSenders;

  return (
    <div className="flex flex-col gap-5">
      <Section id="settings-look" title={t('settings.look.title')}>
        <div role="group" aria-labelledby="settings-density" className="flex flex-col gap-2">
          <p id="settings-density" className="text-secondary font-medium text-text-2">
            {t('settings.density.title')}
          </p>
          <div className="flex flex-wrap gap-2">
            {DENSITIES.map((d) => (
              <Chip
                key={d}
                pressed={data.density === d}
                onClick={() => update.mutate({ density: d })}
              >
                {t(`settings.density.${d}`)}
              </Chip>
            ))}
          </div>
          <p className="text-secondary text-muted">{t('settings.density.hint')}</p>
        </div>
        <div role="group" aria-labelledby="settings-conversations" className="flex flex-col gap-2">
          <p id="settings-conversations" className="text-secondary font-medium text-text-2">
            {t('settings.conversations.title')}
          </p>
          <div className="flex flex-wrap gap-2">
            {[false, true].map((on) => (
              <Chip
                key={String(on)}
                pressed={data.groupConversations === on}
                onClick={() => update.mutate({ groupConversations: on })}
              >
                {t(on ? 'settings.conversations.on' : 'settings.conversations.off')}
              </Chip>
            ))}
          </div>
          <p className="text-secondary text-muted">{t('settings.conversations.hint')}</p>
        </div>
        <div role="group" aria-labelledby="settings-theme" className="flex flex-col gap-2">
          <p id="settings-theme" className="text-secondary font-medium text-text-2">
            {t('settings.theme.title')}
          </p>
          <div className="flex flex-wrap gap-2">
            {THEME_PREFERENCES.map((preference) => (
              <Chip
                key={preference}
                pressed={theme === preference}
                onClick={() => setThemePreference(preference)}
              >
                {t(`settings.theme.${preference}`)}
              </Chip>
            ))}
          </div>
          <p className="text-secondary text-muted">{t('settings.theme.hint')}</p>
        </div>
        <Select
          label={t('settings.language.title')}
          value={language}
          onChange={(event) => update.mutate({ language: event.target.value })}
          className="max-w-xs"
        >
          <option value="">{t('settings.language.browser')}</option>
          {LANGUAGES.map((l) => (
            <option key={l} value={l}>
              {t(`settings.language.${l}`)}
            </option>
          ))}
        </Select>
        {update.isError && (
          <p role="alert" className="text-secondary text-warning">
            {describeApiError(update.error, t)}
          </p>
        )}
      </Section>

      <Section
        id="settings-folders"
        title={t('settings.folders.title')}
        hint={t('settings.folders.hint')}
      >
        <FoldersEditor />
      </Section>

      <Section
        id="settings-signatures"
        title={t('signatures.title')}
        hint={t('settings.signatures.hint')}
      >
        <SignaturesEditor />
      </Section>

      <Section
        id="settings-templates"
        title={t('templates.title')}
        hint={t('settings.templates.hint')}
      >
        <TemplatesEditor />
      </Section>

      <Section id="settings-sending" title={t('settings.sending.title')}>
        <div role="group" aria-labelledby="settings-undo" className="flex flex-col gap-2">
          <p id="settings-undo" className="text-secondary font-medium text-text-2">
            {t('settings.undo.title')}
          </p>
          <div className="flex flex-wrap gap-2">
            {UNDO_SEND_CHOICES.map((seconds) => (
              <Chip
                key={seconds}
                pressed={Number(data.undoSendSeconds) === seconds}
                onClick={() => update.mutate({ undoSendSeconds: seconds })}
              >
                {seconds === 0 ? t('settings.undo.off') : t('settings.undo.seconds', { seconds })}
              </Chip>
            ))}
          </div>
          <p className="text-secondary text-muted">{t('settings.undo.hint')}</p>
        </div>
      </Section>

      <Section
        id="settings-identities"
        title={t('identities.title')}
        hint={t('settings.identities.hint')}
      >
        <IdentitiesEditor />
      </Section>

      <Section
        id="settings-images"
        title={t('settings.images.title')}
        hint={t('settings.images.hint')}
      >
        {senders.length === 0 ? (
          <p className="text-muted">{t('settings.images.none')}</p>
        ) : (
          <ul
            aria-label={t('settings.images.title')}
            className="flex flex-col divide-y divide-subtle"
          >
            {senders.map((address) => (
              <li key={address} className="flex items-center justify-between gap-3 py-2">
                <span className="min-w-0 truncate text-base text-ink">{address}</span>
                <IconButton
                  aria-label={t('settings.images.remove', { address })}
                  disabled={untrust.isPending}
                  onClick={() => untrust.mutate(address)}
                >
                  <X size={18} strokeWidth={1.8} aria-hidden />
                </IconButton>
              </li>
            ))}
          </ul>
        )}
        {untrust.isError && (
          <p role="alert" className="text-secondary text-warning">
            {describeApiError(untrust.error, t)}
          </p>
        )}
      </Section>

      <Section
        id="settings-notifications"
        title={t('notifications.title')}
        hint={t('notifications.hint')}
      >
        <NotificationsCard />
      </Section>

      <Section id="settings-pgp" title={t('settings.pgp.title')} hint={t('settings.pgp.hint')}>
        <Suspense fallback={null}>
          <PgpCard />
        </Suspense>
      </Section>

      <Section
        id="settings-smime"
        title={t('settings.smime.title')}
        hint={t('settings.smime.hint')}
      >
        <Suspense fallback={null}>
          <SmimeCard />
        </Suspense>
      </Section>

      <Section
        id="settings-transfer"
        title={canTransfer ? t('settings.transfer.title') : t('settings.userData.title')}
        hint={canTransfer ? t('settings.transfer.hint') : t('settings.userData.hint')}
      >
        <Suspense fallback={null}>
          {canTransfer && <TransferCard />}
          <UserDataCard withHeading={canTransfer} />
        </Suspense>
      </Section>

      {canUseAppTokens && (
        <Section id="settings-apps" title={t('settings.apps.title')} hint={t('settings.apps.hint')}>
          <Suspense fallback={null}>
            <AppTokensCard />
          </Suspense>
        </Section>
      )}

      {canChangePassword && (
        <Section
          id="settings-password"
          title={t('settings.password.title')}
          hint={t('settings.password.hint')}
        >
          <PasswordCard />
        </Section>
      )}

      {canUseTwoFactor && (
        <Section
          id="settings-two-factor"
          title={t('settings.twoFactor.title')}
          hint={t('settings.twoFactor.hint')}
        >
          <TwoFactorCard />
        </Section>
      )}

      <Section
        id="settings-sessions"
        title={t('settings.sessions.title')}
        hint={t('settings.sessions.hint')}
      >
        <SessionsCard />
      </Section>
    </div>
  );
}
