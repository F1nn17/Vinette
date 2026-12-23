/** The folders whose new mail is announced until the user chooses others (VIN-337). */
export const DEFAULT_FOLDERS: readonly string[] = ['INBOX'];

const isInbox = (path: string) => path.toUpperCase() === 'INBOX';

/** Whether two paths name one folder: the inbox is named without regard to case, other folders exactly. */
export function isSameFolder(a: string, b: string): boolean {
  return isInbox(a) ? isInbox(b) : a === b;
}
