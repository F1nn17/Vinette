import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { useToast } from '@/shared/toast';
import { applyUpdate, useUpdateReady } from './service-worker';

/**
 * Says that a new version of the application is ready and lets the user move to it when it suits them. Renders nothing itself:
 * the message is a toast that stays until it is answered or closed.
 */
export function UpdatePrompt() {
  const { t } = useTranslation();
  const toast = useToast();
  const ready = useUpdateReady();

  useEffect(() => {
    if (!ready) return;
    const id = toast.show({
      message: t('pwa.updateReady'),
      duration: 0,
      action: { label: t('pwa.update'), onSelect: applyUpdate },
    });
    return () => toast.dismiss(id);
    // the toast is shown once per version that is ready, not again when the language changes
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [ready]);

  return null;
}
