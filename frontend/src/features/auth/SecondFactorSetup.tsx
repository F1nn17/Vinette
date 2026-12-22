import { useQueryClient } from '@tanstack/react-query';
import { useTranslation } from 'react-i18next';
import { TwoFactorCard } from '@/features/settings/TwoFactorCard';
import { TWO_FACTOR_KEY, useTwoFactor } from '@/features/settings/two-factor';
import { useDocumentTitle } from '@/shared/lib/document-title';
import { Button } from '@/shared/ui';
import { ME_KEY, useSession } from './session-context';

/**
 * The only screen of a mailbox without a second step where the administrator asks for one (VIN-305). It is the card of the settings, so every
 * change asks for the password and the recovery codes are shown as usual; "Continue" is enabled once there is a way to take the step, and asks
 * the server again whether the mailbox is open now.
 */
export default function SecondFactorSetup() {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const { signOut } = useSession();
  const status = useTwoFactor();
  useDocumentTitle(t('twoFactorGate.title'));

  const ready =
    status.data !== undefined &&
    (status.data.authenticatorEnabled || status.data.passkeys.length > 0);
  const proceed = () => {
    void queryClient.invalidateQueries({ queryKey: TWO_FACTOR_KEY });
    void queryClient.invalidateQueries({ queryKey: ME_KEY });
  };

  return (
    <main className="mx-auto flex min-h-screen max-w-xl flex-col gap-6 p-6">
      <h1 className="text-xl font-bold text-ink">{t('twoFactorGate.title')}</h1>
      <p className="text-base text-text-2">{t('twoFactorGate.intro')}</p>
      <p className="text-base text-text-2">{t('twoFactorGate.steps')}</p>
      <TwoFactorCard />
      <div className="flex flex-wrap items-center justify-between gap-3">
        <Button variant="ghost" onClick={() => void signOut()}>
          {t('twoFactorGate.signOut')}
        </Button>
        <div className="flex items-center gap-3">
          {!ready && <p className="text-secondary text-muted">{t('twoFactorGate.waiting')}</p>}
          <Button disabled={!ready} onClick={proceed}>
            {t('twoFactorGate.continue')}
          </Button>
        </div>
      </div>
    </main>
  );
}
