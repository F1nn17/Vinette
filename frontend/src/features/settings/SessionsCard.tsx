import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Button } from '@/shared/ui';
import { useEndSession, useOwnSessions, type OwnSession } from './sessions';

/**
 * The "Where you are signed in" card of the settings (VIN-331, DESIGN.md §5): each device with its browser and system, when it signed in and
 * was last active, and a button that ends the sign-in of another one. This device leaves with "Sign out" of the account menu.
 */
export function SessionsCard() {
  const { t, i18n } = useTranslation();
  const sessions = useOwnSessions();
  const end = useEndSession();

  if (sessions.isPending) {
    return (
      <p role="status" className="text-muted">
        {t('common.loading')}
      </p>
    );
  }
  if (sessions.isError) {
    return (
      <p role="alert" className="text-secondary text-warning">
        {describeApiError(sessions.error, t)}
      </p>
    );
  }

  const format = new Intl.DateTimeFormat(i18n.language, {
    dateStyle: 'medium',
    timeStyle: 'short',
  });
  const date = (iso: string) => format.format(new Date(iso));
  const device = (s: OwnSession) =>
    [s.browser, s.system].filter(Boolean).join(', ') || t('settings.sessions.unknown');

  return (
    <div className="flex flex-col gap-3">
      <ul
        aria-label={t('settings.sessions.title')}
        className="flex flex-col divide-y divide-subtle"
      >
        {sessions.data.items.map((s) => (
          <li key={s.id} className="flex flex-wrap items-center justify-between gap-3 py-3">
            <div className="flex min-w-0 flex-col gap-1">
              <p className="text-base font-medium text-ink">{device(s)}</p>
              {s.current && (
                <p className="text-secondary text-text-2">{t('settings.sessions.current')}</p>
              )}
              <p className="text-secondary text-muted">
                {t('settings.sessions.signedIn', { date: date(s.signedInAt) })}
              </p>
              <p className="text-secondary text-muted">
                {t('settings.sessions.active', { date: date(s.lastActiveAt) })}
              </p>
            </div>
            {!s.current && (
              <Button
                variant="secondary"
                size="sm"
                aria-label={`${t('settings.sessions.end')}: ${device(s)}, ${date(s.signedInAt)}`}
                disabled={end.isPending}
                onClick={() => end.mutate(s.id)}
              >
                {t('settings.sessions.end')}
              </Button>
            )}
          </li>
        ))}
      </ul>
      {end.isSuccess && (
        <p role="status" className="text-secondary text-muted">
          {t('settings.sessions.ended')}
        </p>
      )}
      {end.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(end.error, t)}
        </p>
      )}
    </div>
  );
}
