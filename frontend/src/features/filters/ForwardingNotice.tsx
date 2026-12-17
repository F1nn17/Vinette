import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { describeApiError } from '@/shared/api/describe-error';
import { Button } from '@/shared/ui';
import { useFilters, useSaveForwarding } from './api';

/**
 * Shown after the password was changed or a second step was turned on: mail that is sent on to another address keeps being sent after both, so a person
 * who did this because of a stolen password sees where their mail goes and can stop it. The rules "send a copy to" send mail on in the same way and also
 * outlive both, so their addresses are named too (with a link to the rules; only the forwarding has a button here). Nothing is shown when there is neither,
 * or when filters are not here.
 */
export function ForwardingNotice() {
  const { t } = useTranslation();
  const filters = useFilters();
  const save = useSaveForwarding();
  const forwarding = filters.data?.forwarding;
  const forwarded = forwarding?.enabled ? forwarding : null;
  const seen = new Set(forwarded ? [forwarded.address.trim().toLowerCase()] : []);
  const copies: string[] = [];
  for (const rule of filters.data?.rules ?? []) {
    if (!rule.enabled) continue;
    for (const action of rule.actions) {
      const address = (action.value ?? '').trim();
      if (action.type !== 'forwardCopy' || address === '' || seen.has(address.toLowerCase()))
        continue;
      seen.add(address.toLowerCase());
      copies.push(address);
    }
  }
  if (!forwarded && copies.length === 0) return null;

  return (
    <div role="alert" className="flex flex-col gap-2 rounded-md border border-subtle p-3">
      {forwarded && (
        <p className="text-base text-text-2">
          {t('filters.notice.body', { address: forwarded.address })}
        </p>
      )}
      {copies.length > 0 && (
        <p className="text-base text-text-2">
          {t('filters.notice.rules', { addresses: copies.join(', ') })}{' '}
          <Link to="/filters" className="underline">
            {t('filters.notice.rulesLink')}
          </Link>
        </p>
      )}
      {save.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(save.error, t)}
        </p>
      )}
      {forwarded && (
        <div>
          <Button
            variant="secondary"
            disabled={save.isPending}
            onClick={() =>
              save.mutate({
                enabled: false,
                address: forwarded.address,
                keepCopy: forwarded.keepCopy,
                confirmed: true,
              })
            }
          >
            {t('filters.notice.off')}
          </Button>
        </div>
      )}
    </div>
  );
}
