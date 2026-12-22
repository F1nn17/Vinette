import { Suspense, type ComponentType, type LazyExoticComponent } from 'react';
import { useTranslation } from 'react-i18next';
import { Outlet } from 'react-router';
import { useSecondFactorPolicy } from './password';

/**
 * Stands in front of the signed-in screens: a mailbox that must take a second step at sign-in and has none yet sees only the screen for setting
 * one up (the server refuses everything else until then). Everyone else passes straight through. The screen (`setup`) is loaded lazily by the
 * caller: it is needed only where the administrator has switched the profile on (VIN-305).
 */
export function SecondFactorGate({ setup: Setup }: { setup: LazyExoticComponent<ComponentType> }) {
  const { t } = useTranslation();
  const { setupRequired } = useSecondFactorPolicy();
  if (!setupRequired) return <Outlet />;
  return (
    <Suspense
      fallback={
        <div role="status" className="p-8 text-muted">
          {t('common.loading')}
        </div>
      }
    >
      <Setup />
    </Suspense>
  );
}
