import { useTranslation } from 'react-i18next';
import { useSession } from '@/features/auth';
import { CalendarScreen } from '@/features/calendar';
import { AppShell, NavMenuButton, Sidebar, useLayout } from '@/features/mailbox';
import { useDocumentTitle } from '@/shared/lib/document-title';

/** `/calendar`: the calendar in the wide area beside the folders (DESIGN.md, «Календарь»). Loaded lazily, see `routes.tsx`. */
export function CalendarPage() {
  const { t } = useTranslation();
  useDocumentTitle(t('calendar.title'));
  const { address, signOut } = useSession();
  const mobile = useLayout() === 'mobile';
  return (
    <AppShell
      messageOpen
      nav={
        <Sidebar
          address={address ?? ''}
          folderSlug=""
          calendarActive
          onSignOut={(everywhere) => void signOut(everywhere)}
        />
      }
      reader={
        <div className="flex h-full min-h-0 flex-col gap-4 px-8 py-6 max-md:px-3 max-md:py-4">
          <div className="flex shrink-0 items-center gap-2">
            {mobile && <NavMenuButton />}
            <h1 className="text-heading font-bold text-ink">{t('calendar.title')}</h1>
          </div>
          <CalendarScreen />
        </div>
      }
    />
  );
}
