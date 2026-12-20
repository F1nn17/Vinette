import { useTranslation } from 'react-i18next';
import { useSession } from '@/features/auth';
import { FiltersScreen } from '@/features/filters/FiltersScreen';
import { AppShell, NavMenuButton, Sidebar, useLayout } from '@/features/mailbox';
import { useDocumentTitle } from '@/shared/lib/document-title';

/** `/filters`: the rules, the automatic answer and the forwarding in the wide area beside the folders (DESIGN.md, «Фильтры»). */
export function FiltersPage() {
  const { t } = useTranslation();
  useDocumentTitle(t('filters.title'));
  const { address, signOut } = useSession();
  const mobile = useLayout() === 'mobile';
  return (
    <AppShell
      messageOpen
      nav={
        <Sidebar
          address={address ?? ''}
          folderSlug=""
          filtersActive
          onSignOut={(everywhere) => void signOut(everywhere)}
        />
      }
      reader={
        <div className="h-full overflow-y-auto">
          <div className="mx-auto flex max-w-[720px] flex-col gap-5 px-10 py-7 max-md:px-4 max-md:py-4">
            <div className="flex items-center gap-2">
              {mobile && <NavMenuButton />}
              <h1 className="text-heading font-bold text-ink">{t('filters.title')}</h1>
            </div>
            <FiltersScreen />
          </div>
        </div>
      }
    />
  );
}
