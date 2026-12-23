import { useTranslation } from 'react-i18next';
import { folderLabel } from '@/features/mailbox/folder-label';
import { useFolders, type Folder } from '@/features/mailbox/api';
import { useSettings, useUpdateSettings } from '@/features/settings/api';
import { useActiveAccount } from '@/shared/api/active-account';
import { Checkbox } from '@/shared/ui';
import { DEFAULT_FOLDERS, isSameFolder } from './folders';

/** The most folders that can be chosen (the server refuses more). */
export const MAX_FOLDERS = 10;

/** Mail the user wrote is not news. */
const OWN_ROLES = new Set(['drafts', 'sent']);

/**
 * The folders whose new mail is announced (VIN-337): the inbox unless the user chooses otherwise. It is a setting of the
 * mailbox, the same for the open application and for push on every device. A connected mailbox has no live channel, so there
 * is nothing to choose while one is on screen.
 */
export function FolderChoice() {
  const { t } = useTranslation();
  const account = useActiveAccount();
  const folders = useFolders(account === null);
  const settings = useSettings();
  const update = useUpdateSettings();

  if (account !== null || !folders.data || !settings.data) return null;
  const offered = folders.data.filter(
    (folder) => folder.canContainMessages && !OWN_ROLES.has(folder.role),
  );
  if (offered.length === 0) return null;
  const chosen = settings.data.notificationFolders ?? DEFAULT_FOLDERS;
  // A folder that was renamed or deleted since is dropped, so that it does not take one of the places.
  const known = chosen.filter((path) => offered.some((f) => isSameFolder(f.path, path)));
  const full = known.length >= MAX_FOLDERS;

  // Below another folder two folders may have the same name: the whole path tells them apart.
  const label = (folder: Folder) =>
    folder.role === 'other' && folder.scope === 'personal' && folder.parentPath
      ? folder.path
      : folderLabel(folder, t);

  // One change at a time, so that answers cannot arrive out of order. The boxes are not disabled for it: a disabled box
  // loses the keyboard focus.
  const toggle = (path: string, on: boolean) => {
    if (update.isPending) return;
    update.mutate({
      notificationFolders: on ? [...known, path] : known.filter((p) => !isSameFolder(p, path)),
    });
  };

  return (
    <fieldset className="flex flex-col gap-1">
      <legend className="font-medium text-body">{t('notifications.folders.title')}</legend>
      <p className="text-secondary text-muted">{t('notifications.folders.hint')}</p>
      {offered.map((folder) => {
        const checked = known.some((path) => isSameFolder(folder.path, path));
        return (
          <Checkbox
            key={folder.path}
            label={label(folder)}
            checked={checked}
            disabled={full && !checked}
            onChange={(event) => toggle(folder.path, event.target.checked)}
          />
        );
      })}
      {full && (
        <p role="status" className="text-secondary text-muted">
          {t('notifications.folders.limit', { max: MAX_FOLDERS })}
        </p>
      )}
      {update.isError && (
        <p role="alert" className="text-secondary text-warning">
          {t('notifications.folders.failed')}
        </p>
      )}
    </fieldset>
  );
}
