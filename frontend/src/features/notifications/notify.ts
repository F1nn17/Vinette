import i18n from '@/shared/i18n';
import type { MailEvent } from '@/features/realtime/events';
import { DEFAULT_FOLDERS, isSameFolder } from './folders';
import { notificationPreferences } from './preferences';
import { thisDeviceId } from './push';

/** The browser's state of the permission, or `unsupported` where the browser has no notifications. */
export type NotificationAccess = 'unsupported' | 'default' | 'granted' | 'denied';

export function notificationAccess(): NotificationAccess {
  return typeof Notification === 'undefined' ? 'unsupported' : Notification.permission;
}

/** Asks the browser for the permission. Only ever called from the button in the settings, never on its own. */
export async function requestNotificationAccess(): Promise<NotificationAccess> {
  if (typeof Notification === 'undefined') return 'unsupported';
  try {
    return await Notification.requestPermission();
  } catch {
    return notificationAccess();
  }
}

/** How long arrivals are gathered into one notification (a burst of mail makes one, not twenty). */
export const GATHER_MS = 2000;

/** The tag that makes a newer notification replace an older one instead of piling up. */
export const NOTIFICATION_TAG = 'vinette-new-mail';

interface Arrival {
  from: string;
  subject: string;
}

let pending: Arrival[] = [];
let timer: ReturnType<typeof setTimeout> | undefined;

/** The application is open but not what the user is looking at: another tab, another window, a minimized one. */
const isInBackground = () => document.hidden || !document.hasFocus();

/**
 * Called for every event of the real-time channel. Announces new mail (a message that arrived unread in one of the chosen
 * folders, the inbox unless the user chose otherwise, VIN-337) with a system notification when the user turned that on, the browser allows it and the application is in the background. What the
 * notification says is chosen by the user: by default only "New message" or "New messages: N", the sender and the subject
 * only when the user asked for them. Nothing about the message is kept or logged.
 */
export function notifyNewMail(
  event: MailEvent,
  folders: readonly string[] = DEFAULT_FOLDERS,
): void {
  if (event.type !== 'arrived' || event.message.seen) return;
  if (!folders.some((folder) => isSameFolder(folder, event.folder))) return;
  const { enabled } = notificationPreferences();
  if (!enabled || notificationAccess() !== 'granted' || !isInBackground()) return;
  // This browser gets the same news as a push from the server: showing it here as well would make two notifications.
  if (thisDeviceId()) return;
  pending.push({
    from: event.message.from.name || event.message.from.address,
    subject: event.message.subject,
  });
  timer ??= setTimeout(flush, GATHER_MS);
}

function flush() {
  const arrivals = pending;
  pending = [];
  timer = undefined;
  if (arrivals.length === 0 || notificationAccess() !== 'granted') return;
  const { details } = notificationPreferences();
  const t = i18n.t.bind(i18n);
  const one = arrivals.length === 1 ? arrivals[0] : undefined;
  const title = t('notifications.new', { count: arrivals.length });
  const options: NotificationOptions = {
    tag: NOTIFICATION_TAG,
    icon: '/icons/icon-192.png',
    lang: i18n.language,
    ...(details && one ? { body: `${one.from}: ${one.subject}` } : {}),
  };
  try {
    const notification = new Notification(title, options);
    notification.onclick = () => {
      window.focus();
      notification.close();
    };
  } catch {
    // a browser that refuses (some phones need a service worker for it): the news is on the screen anyway
  }
}

/** For tests. */
export function resetNotificationsForTests(): void {
  pending = [];
  if (timer !== undefined) clearTimeout(timer);
  timer = undefined;
}
