import type { components } from '@/shared/api/schema';

type Folder = components['schemas']['FolderDto'];
type Translate = (key: string) => string;

const SNOOZED_FOLDER = 'Snoozed';
const SPECIAL_ROLES = new Set(['inbox', 'drafts', 'sent', 'archive', 'junk', 'trash']);

/**
 * The name of a folder for the user: the special folders (inbox, drafts, sent, archive, spam, trash) get a name in the
 * interface language whatever the mail server calls them; the user's own folders keep their own name.
 */
export function folderLabel(
  folder: Pick<Folder, 'name' | 'role'> & { path?: string; scope?: string },
  t: Translate,
): string {
  // Another user's folder or a shared one (VIN-228): its name and, after it, whose it is (the path is "namespace", the owner and the folder, joined by the server's separator).
  if (folder.scope && folder.scope !== 'personal' && folder.path) {
    const parts = folder.path.split(folder.path.includes('/') ? '/' : '.');
    if (parts.length >= 3) return `${parts.slice(2).join('/')} (${parts[1]})`;
  }
  if (SPECIAL_ROLES.has(folder.role)) return t(`folders.${folder.role}`);
  // The folder of postponed messages is made by Vinette itself, under a fixed name (VIN-217).
  if (folder.name === SNOOZED_FOLDER) return t('folders.snoozed');
  return folder.name;
}

/**
 * The folder as it appears in the address (`/mail/<slug>`): the special folders by their role ("inbox", "sent"…), the
 * user's own by their path, as it is on the server.
 */
export function folderSlug(folder: Pick<Folder, 'path' | 'role'>): string {
  return SPECIAL_ROLES.has(folder.role) ? folder.role : folder.path;
}
