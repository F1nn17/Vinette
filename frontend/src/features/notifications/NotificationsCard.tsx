import { Bell } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Checkbox } from '@/shared/ui';
import { FolderChoice } from './FolderChoice';
import { notificationAccess, requestNotificationAccess, type NotificationAccess } from './notify';
import { PushSection } from './PushSection';
import { setNotificationPreferences, useNotificationPreferences } from './preferences';

/**
 * The notifications block of the settings (VIN-230). The browser's permission is asked only here, when the user presses the
 * button, never on its own. Turning them off needs no permission; what the notification shows is a separate choice.
 */
export function NotificationsCard() {
  const { t } = useTranslation();
  const preferences = useNotificationPreferences();
  const [access, setAccess] = useState<NotificationAccess>(notificationAccess);

  const turnOn = async () => {
    const result = await requestNotificationAccess();
    setAccess(result);
    if (result === 'granted') setNotificationPreferences({ enabled: true });
  };

  if (access === 'unsupported') {
    return <p className="text-secondary text-muted">{t('notifications.unsupported')}</p>;
  }
  if (access === 'denied') {
    return (
      <p role="status" className="text-secondary text-muted">
        {t('notifications.denied')}
      </p>
    );
  }

  const on = preferences.enabled && access === 'granted';
  return (
    <div className="flex flex-col gap-3">
      <div className="flex flex-wrap items-center gap-3">
        {on ? (
          <Button
            variant="secondary"
            onClick={() => setNotificationPreferences({ enabled: false })}
          >
            {t('notifications.turnOff')}
          </Button>
        ) : (
          <Button icon={<Bell size={18} strokeWidth={1.8} />} onClick={() => void turnOn()}>
            {t('notifications.turnOn')}
          </Button>
        )}
        <span role="status" className="text-secondary text-muted">
          {on ? t('notifications.isOn') : t('notifications.isOff')}
        </span>
      </div>
      {on && (
        <>
          <Checkbox
            label={t('notifications.details')}
            checked={preferences.details}
            onChange={(event) => setNotificationPreferences({ details: event.target.checked })}
          />
          <p className="text-secondary text-muted">{t('notifications.detailsHint')}</p>
        </>
      )}
      {access === 'granted' && <FolderChoice />}
      {access === 'granted' && <PushSection />}
    </div>
  );
}
