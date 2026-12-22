import {
  AlertCircle,
  Archive,
  BookUser,
  CalendarDays,
  Clock,
  FileText,
  Flag,
  ListFilter,
  Folder as FolderIcon,
  Inbox,
  Pencil,
  PanelLeft,
  Send,
  Users,
  Trash2,
  type LucideIcon,
} from 'lucide-react';
import type { ReactNode } from 'react';
import { useActiveAccount } from '@/shared/api/active-account';
import { useAccountSwitcher } from '@/features/accounts/useAccountSwitcher';
import { AccountMenu } from './AccountMenu';
import { useTranslation } from 'react-i18next';
import { Link, useLocation, useNavigate } from 'react-router';
import { describeApiError } from '@/shared/api/describe-error';
import { cn, formatBytes } from '@/shared/lib';
import { Button, IconButton, Logo, ProgressBar } from '@/shared/ui';
import { SidebarLabels } from '@/features/labels';
import { SidebarSavedSearches } from '@/features/search';
import { useCanUseCalendar, useCanUseContacts, useCanUseFilters } from '@/features/auth';
import { summaryOf, useScheduled } from '@/features/scheduled/api';
import { useUnreadInTitle } from '@/shared/lib/document-title';
import { useFolders, useQuota, type Folder } from './api';
import { folderLabel, folderSlug } from './folder-label';
import { useShell } from './shell-context';

const ICONS: Record<string, LucideIcon> = {
  inbox: Inbox,
  drafts: FileText,
  sent: Send,
  archive: Archive,
  junk: AlertCircle,
  trash: Trash2,
};

/** How many folders of the list are above this one (its parent, the parent's parent…). */
function depthOf(folder: Folder, list: readonly Folder[]): number {
  let depth = 0;
  let up = folder.parentPath;
  while (up && depth < 16) {
    const parent = list.find((f) => f.path === up);
    if (!parent) break;
    depth++;
    up = parent.parentPath;
  }
  return depth;
}

/** Drafts show how many there are; the other folders show how many are unread. */
function counterOf(folder: Folder): number {
  return Number(folder.role === 'drafts' ? folder.total : folder.unread);
}

interface RowProps {
  to: string;
  active: boolean;
  icon: LucideIcon;
  label: string;
  count?: number;
  /** Something needs attention here: a dot of the warning color beside the counter. */
  warn?: string;
  rail: boolean;
  /** How deep the folder is inside others: its row is indented. */
  depth?: number;
  onNavigate: () => void;
}

function NavRow({
  to,
  active,
  icon: Icon,
  label,
  count,
  warn,
  rail,
  depth = 0,
  onNavigate,
}: RowProps) {
  return (
    <Link
      to={to}
      onClick={onNavigate}
      aria-current={active ? 'page' : undefined}
      title={rail ? label : undefined}
      style={!rail && depth > 0 ? { paddingInlineStart: `${12 + depth * 16}px` } : undefined}
      className={cn(
        'flex h-10 items-center gap-3 rounded-sm px-3 text-base transition-colors max-md:h-11',
        rail && 'justify-center px-0',
        active ? 'bg-accent-soft font-semibold text-accent' : 'text-text-2 hover:bg-surface',
      )}
    >
      <Icon size={18} strokeWidth={1.8} aria-hidden className="shrink-0" />
      <span className={rail ? 'sr-only' : 'min-w-0 flex-1 truncate'}>{label}</span>
      {count !== undefined && count > 0 && (
        <span
          className={cn(
            'text-secondary tabular-nums',
            rail ? 'sr-only' : active ? 'font-semibold' : 'text-muted',
          )}
        >
          {count}
        </span>
      )}
      {warn && (
        <span
          role="img"
          aria-label={warn}
          className="bg-warning-text size-2 shrink-0 rounded-full"
        />
      )}
    </Link>
  );
}

export interface SidebarProps {
  /** The signed-in mailbox address, shown on the (for now static) account switcher. */
  address: string;
  /** The folder in the address (`/mail/<slug>`), see `folderSlug`. */
  folderSlug: string;
  /** The label whose list is open (`/mail/@label/<name>`), if any: then no folder is the current one. */
  labelName?: string;
  /** The id of the saved search whose results are open, if any. */
  searchId?: string;
  /** The list of the messages put off is open (`/mail/@scheduled`): then no folder is the current one. */
  scheduledActive?: boolean;
  /** The address book is open (`/contacts`): then no folder is the current one. */
  contactsActive?: boolean;
  /** The calendar is open (`/calendar`): then no folder is the current one. */
  calendarActive?: boolean;
  /** The filters are open (`/filters`): then no folder is the current one. */
  filtersActive?: boolean;
  /** Ends the session ("Sign out" in the account menu); without it the menu has none. */
  onSignOut?: (everywhere?: boolean) => void;
}

/**
 * The folder panel (DESIGN.md §5): logo, account, "Compose", folders with counters, labels, storage. On a tablet it is a
 * rail of icons; on mobile the same content sits in a drawer.
 */
// eslint-disable-next-line complexity -- 29 when the limit of 25 was introduced (VIN-316).
export function Sidebar({
  address,
  folderSlug: current,
  labelName,
  searchId,
  scheduledActive = false,
  contactsActive = false,
  calendarActive = false,
  filtersActive = false,
  onSignOut,
}: SidebarProps) {
  const { t, i18n } = useTranslation();
  const navigate = useNavigate();
  const { search } = useLocation();
  const { layout, rail, collapsed, toggleCollapsed, closeNav } = useShell();
  const folders = useFolders();
  useUnreadInTitle(Number(folders.data?.find((f) => f.role === 'inbox')?.unread) || 0);
  const quota = useQuota();
  const { waiting, failed } = summaryOf(useScheduled().data);
  const { switcher, dialog: accountDialog } = useAccountSwitcher();
  const shownAccount = useActiveAccount() !== null;
  const canUseContacts = useCanUseContacts();
  const canUseCalendar = useCanUseCalendar();
  const canUseFilters = useCanUseFilters();
  const flaggedView = new URLSearchParams(search).get('filter') === 'flagged';

  const shown = (folders.data ?? []).filter((f) => f.canContainMessages && f.subscribed);
  const rows: { key: string; node: ReactNode }[] = shown.map((f) => ({
    key: f.path,
    node: (
      <NavRow
        to={`/mail/${encodeURIComponent(folderSlug(f))}`}
        active={
          folderSlug(f) === current &&
          !flaggedView &&
          !scheduledActive &&
          !contactsActive &&
          !calendarActive &&
          !filtersActive
        }
        icon={f.scope !== 'personal' ? Users : (ICONS[f.role] ?? FolderIcon)}
        label={folderLabel(f, t)}
        count={counterOf(f)}
        rail={rail}
        depth={depthOf(f, shown)}
        onNavigate={closeNav}
      />
    ),
  }));
  // "Flagged" is not a folder but a view of the inbox; it sits right after it, as in the design.
  const flagged = {
    key: '\u0000flagged',
    node: (
      <NavRow
        to="/mail/inbox?filter=flagged"
        active={current === 'inbox' && flaggedView}
        icon={Flag}
        label={t('folders.flagged')}
        rail={rail}
        onNavigate={closeNav}
      />
    ),
  };
  const inboxAt = shown.findIndex((f) => f.role === 'inbox');
  rows.splice(inboxAt + 1, 0, flagged);
  // "Scheduled" is not a folder of the mailbox but the queue of the application; it sits right after the drafts (DESIGN.md §5).
  const scheduled = {
    key: '\u0000scheduled',
    node: (
      <NavRow
        to="/mail/@scheduled"
        active={scheduledActive}
        icon={Clock}
        label={t('folders.scheduled')}
        count={waiting}
        warn={failed > 0 ? t('scheduled.hasFailed') : undefined}
        rail={rail}
        onNavigate={closeNav}
      />
    ),
  };
  const draftsRow = rows.findIndex((r) => r.key === shown.find((f) => f.role === 'drafts')?.path);
  // A connected mailbox has no queue: "Send later" is for the mailbox the user signed in with.
  if (!shownAccount) rows.splice(draftsRow < 0 ? rows.length : draftsRow + 1, 0, scheduled);

  // "Contacts" is the address book on the administrator's server (VIN-223): a row after the folders, only where it is set up.
  if (canUseContacts) {
    rows.push({
      key: '\u0000contacts',
      node: (
        <NavRow
          to="/contacts"
          active={contactsActive}
          icon={BookUser}
          label={t('folders.contacts')}
          rail={rail}
          onNavigate={closeNav}
        />
      ),
    });
  }

  // "Calendar" (VIN-225) is the calendar on the administrator's server: a row after the contacts, only where it is set up.
  if (canUseCalendar) {
    rows.push({
      key: '\u0000calendar',
      node: (
        <NavRow
          to="/calendar"
          active={calendarActive}
          icon={CalendarDays}
          label={t('folders.calendar')}
          rail={rail}
          onNavigate={closeNav}
        />
      ),
    });
  }

  // "Filters" (VIN-211, VIN-212): rules, automatic answer, forwarding kept on the mail server; a row only where it is set up.
  if (canUseFilters) {
    rows.push({
      key: '\u0000filters',
      node: (
        <NavRow
          to="/filters"
          active={filtersActive}
          icon={ListFilter}
          label={t('folders.filters')}
          rail={rail}
          onNavigate={closeNav}
        />
      ),
    });
  }

  const storage = quota.data?.storage;

  return (
    <div
      className={cn('flex min-h-full flex-col gap-4 py-5', rail ? 'items-center px-2' : 'px-3.5')}
    >
      <div className={cn('flex items-center', rail ? 'flex-col gap-3' : 'justify-between px-1.5')}>
        <Logo size={32} showName={!rail} />
        {layout === 'desktop' && (
          <IconButton
            aria-label={collapsed ? t('sidebar.expand') : t('sidebar.collapse')}
            aria-expanded={!collapsed}
            onClick={toggleCollapsed}
          >
            <PanelLeft size={18} strokeWidth={1.8} aria-hidden />
          </IconButton>
        )}
      </div>

      <AccountMenu
        address={address}
        onSignOut={onSignOut}
        variant={rail ? 'rail' : 'wide'}
        onNavigate={closeNav}
        switcher={switcher}
      />
      {accountDialog}

      {rail ? (
        <Button
          size="lg"
          className="size-11 shrink-0 px-0"
          aria-label={t('sidebar.compose')}
          title={t('sidebar.compose')}
          onClick={() => void navigate('/compose')}
        >
          <Pencil size={20} strokeWidth={2} aria-hidden className="shrink-0" />
        </Button>
      ) : (
        <Button
          size="lg"
          fullWidth
          icon={<Pencil size={16} strokeWidth={1.8} aria-hidden />}
          onClick={() => {
            closeNav();
            void navigate('/compose');
          }}
        >
          {t('sidebar.compose')}
        </Button>
      )}

      <div className={cn('flex flex-col gap-0.5', rail && 'w-full')}>
        {folders.isPending && (
          <div role="status" aria-label={t('common.loading')} className="flex flex-col gap-0.5">
            {Array.from({ length: 6 }, (_, i) => (
              <div key={i} className="h-10 animate-pulse rounded-sm bg-line/60" />
            ))}
          </div>
        )}
        {folders.isError && (
          <div role="alert" className="px-1.5 text-secondary text-text-2">
            <p>{describeApiError(folders.error, t)}</p>
            <Button variant="ghost" size="sm" onClick={() => void folders.refetch()}>
              {t('common.retry')}
            </Button>
          </div>
        )}
        {folders.isSuccess && rows.map((row) => <div key={row.key}>{row.node}</div>)}
      </div>

      <SidebarLabels activeLabel={labelName} onNavigate={closeNav} rail={rail} />
      <SidebarSavedSearches activeId={searchId} onNavigate={closeNav} rail={rail} />

      {!rail && storage && (
        <div className="mt-auto flex flex-col gap-2 px-1.5">
          <p className="text-meta text-text-2">
            {t('sidebar.storage', {
              used: formatBytes(Number(storage.usedBytes), i18n.language),
              limit: formatBytes(Number(storage.limitBytes), i18n.language),
            })}
          </p>
          <ProgressBar
            aria-label={t('sidebar.storageBar')}
            value={Number(storage.usedBytes)}
            max={Number(storage.limitBytes)}
            tone="ink"
          />
        </div>
      )}
    </div>
  );
}
