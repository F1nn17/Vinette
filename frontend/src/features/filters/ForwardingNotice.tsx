import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Button } from '@/shared/ui';
import { useFilters, useSaveForwarding } from './api';

/**
 * Shown after the password was changed or a second step was turned on: mail that is sent on to another address keeps being sent after both, so a person
 * who did this because of a stolen password sees where their mail goes and can stop it. Nothing is shown when the forwarding is off or filters are not here.
 */
export function ForwardingNotice() {
  const { t } = useTranslation();
  const filters = useFilters();
  const save = useSaveForwarding();
  const forwarding = filters.data?.forwarding;
  if (!forwarding?.enabled) return null;

  return (
    <div role="alert" className="flex flex-col gap-2 rounded-md border border-subtle p-3">
      <p className="text-base text-text-2">
        {t('filters.notice.body', { address: forwarding.address })}
      </p>
      {save.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(save.error, t)}
        </p>
      )}
      <div>
        <Button
          variant="secondary"
          disabled={save.isPending}
          onClick={() =>
            save.mutate({
              enabled: false,
              address: forwarding.address,
              keepCopy: forwarding.keepCopy,
              confirmed: true,
            })
          }
        >
          {t('filters.notice.off')}
        </Button>
      </div>
    </div>
  );
}
