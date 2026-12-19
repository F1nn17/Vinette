import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import {
  pushSupported,
  thisDeviceId,
  usePushState,
  useRemovePushDevice,
  useSubscribePush,
} from './push';

/**
 * Notifications about new mail while the application is closed (VIN-250). It works only while the session of the mailbox
 * lives, and the notification carries no mail data: the text says so. Shown only when the server has it switched on.
 */
export function PushSection() {
  const { t } = useTranslation();
  const state = usePushState();
  const subscribe = useSubscribePush();
  const remove = useRemovePushDevice();

  if (!pushSupported() || !state.data?.enabled || !state.data.publicKey) return null;
  const { publicKey, devices } = state.data;
  const mine = thisDeviceId();
  const hasThis = mine !== null && devices.some((device) => device.id === mine);
  const failed = subscribe.isError || remove.isError;

  return (
    <section aria-labelledby="push-title" className="flex flex-col gap-2">
      <h3 id="push-title" className="font-medium text-body">
        {t('notifications.push.title')}
      </h3>
      <p className="text-secondary text-muted">{t('notifications.push.hint')}</p>
      {!hasThis && (
        <div>
          <Button
            variant="secondary"
            disabled={subscribe.isPending}
            onClick={() => subscribe.mutate(publicKey)}
          >
            {t('notifications.push.turnOn')}
          </Button>
        </div>
      )}
      {devices.length > 0 && (
        <ul className="flex flex-col gap-2" aria-label={t('notifications.push.devices')}>
          {devices.map((device) => (
            <li key={device.id} className="flex flex-wrap items-center gap-3">
              <span>
                {device.label || t('notifications.push.unnamed')}
                {device.id === mine ? ` · ${t('notifications.push.thisDevice')}` : ''}
              </span>
              <Button
                variant="secondary"
                aria-label={t('notifications.push.removeNamed', {
                  name: device.label || t('notifications.push.unnamed'),
                })}
                onClick={() => remove.mutate(device.id)}
              >
                {t('notifications.push.remove')}
              </Button>
            </li>
          ))}
        </ul>
      )}
      {failed && (
        <p role="alert" className="text-secondary text-warning">
          {t('notifications.push.failed')}
        </p>
      )}
    </section>
  );
}
