import { useTranslation } from 'react-i18next';

const LINK =
  'inline-flex h-10 items-center rounded-md border border-control bg-surface px-4 text-base font-medium text-text-2 hover:bg-bg focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent';

/** The address that gives the user's own settings, labels, signatures and the list of access keys as one file (VIN-254). */
export const USER_DATA_URL = '/api/v1/settings/export';

/**
 * "My settings as a file" (VIN-254): what Vinette keeps about the user, in one file to keep or to carry over. With a heading when it sits under the folder transfer;
 * without it when it is the only thing in its section.
 */
export function UserDataCard({ withHeading = false }: { withHeading?: boolean }) {
  const { t } = useTranslation();
  return (
    <div
      className={
        withHeading ? 'flex flex-col gap-3 border-t border-line pt-4' : 'flex flex-col gap-3'
      }
    >
      {withHeading && (
        <h3 className="text-base font-bold text-ink">{t('settings.userData.heading')}</h3>
      )}
      <div>
        <a className={LINK} href={USER_DATA_URL} download>
          {t('settings.userData.download')}
        </a>
      </div>
      <p className="text-secondary text-muted">{t('settings.userData.note')}</p>
    </div>
  );
}
