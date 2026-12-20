import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import type { AppToken } from './app-tokens';

/**
 * Shown after the password was changed with the keys kept, or after the second step was turned on: a key for a script keeps the mailbox open without the
 * password, and a web address attached to it keeps getting news of new mail, so a person who did this because of a stolen password sees what goes on
 * working and can end it (VIN-273). Nothing is shown without keys.
 */
export function TokensNotice({ tokens }: { tokens: readonly AppToken[] }) {
  const { t } = useTranslation();
  if (tokens.length === 0) return null;
  const sites = tokens.filter((token) => token.webhook && !token.webhook.disabled);

  return (
    <div role="alert" className="flex flex-col gap-2 rounded-md border border-subtle p-3">
      <p className="text-base text-text-2">
        {t('settings.tokensNotice.keys', { names: tokens.map((token) => token.name).join(', ') })}
      </p>
      {sites.length > 0 && (
        <p className="text-base text-text-2">
          {t('settings.tokensNotice.sites', {
            sites: sites.map((token) => token.webhook?.url).join(', '),
          })}
        </p>
      )}
      <p className="text-base text-text-2">
        <Link to="/settings#settings-apps" className="underline">
          {t('settings.tokensNotice.link')}
        </Link>
      </p>
    </div>
  );
}
