import { useTranslation } from 'react-i18next';
import { useSession } from '@/features/auth';
import { ContactsScreen } from '@/features/contacts/ContactsScreen';
import { AppShell, NavMenuButton, Sidebar, useLayout } from '@/features/mailbox';
import { useDocumentTitle } from '@/shared/lib/document-title';

/** `/contacts`: the address book in the wide area beside the folders (DESIGN.md, «Контакты»). */
export function ContactsPage() {
  const { t } = useTranslation();
  useDocumentTitle(t('contacts.title'));
  const { address, signOut } = useSession();
  const mobile = useLayout() === 'mobile';
  return (
    <AppShell
      messageOpen
      nav={
        <Sidebar
          address={address ?? ''}
          folderSlug=""
          contactsActive
          onSignOut={(everywhere) => void signOut(everywhere)}
        />
      }
      reader={
        <div className="h-full overflow-y-auto">
          <div className="mx-auto flex max-w-[1040px] flex-col gap-5 px-10 py-7 max-md:px-4 max-md:py-4">
            <div className="flex items-center gap-2">
              {mobile && <NavMenuButton />}
              <h1 className="text-heading font-bold text-ink">{t('contacts.title')}</h1>
            </div>
            <ContactsScreen />
          </div>
        </div>
      }
    />
  );
}
