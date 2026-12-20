import { useState } from 'react';
import { Navigate, useLocation, useNavigate, useParams } from 'react-router';
import { useSession } from '@/features/auth';
import {
  AppShell,
  folderOfId,
  folderSlug,
  MessageListPane,
  Sidebar,
  useFolders,
  useLayout,
  useMessageBatch,
  usePurge,
} from '@/features/mailbox';
import { labelPath } from '@/features/labels';
import { NEW_SEARCH, searchPath } from '@/features/search';
import { useSettings } from '@/features/settings/api';
// Not from the barrel of the feature: that would pull the editor (ProseMirror, about 300 KB) into the first load; only the compose screen needs it.
import { QuickReply } from '@/features/compose/QuickReply';
import { ReadingPane } from '@/features/message';
import { useWakeDue } from '@/features/snooze';

/**
 * The mailbox screen: `/mail/:folder` and `/mail/:folder/:messageId`, or, for the messages of a label from all folders,
 * `/mail/@label/:name` and `/mail/@label/:name/:messageId`. Sidebar, list and reading area.
 */
export function MailboxPage() {
  const params = useParams();
  const labelName = params.name;
  const searchId = params.searchId;
  const virtual = labelName !== undefined || searchId !== undefined;
  const folder = !virtual ? (params.folder ?? 'inbox') : '';
  const { messageId } = params;
  const navigate = useNavigate();
  const { search } = useLocation();
  const settings = useSettings();
  // A new search is the parameters in the address; a saved one is looked up by its id.
  const saved = settings.data?.savedSearches?.find((x) => x.id === searchId);
  const searchView =
    searchId === undefined
      ? undefined
      : {
          id: searchId,
          query: searchId === NEW_SEARCH ? search.replace(/^\?/, '') : (saved?.query ?? ''),
        };
  const { address, signOut } = useSession();
  const layout = useLayout();
  const folders = useFolders();
  // A label's list holds messages of several folders: the open message says which folder it is in.
  const openFolder = messageId === undefined ? null : folderOfId(messageId);
  const openedFolder = folders.data?.find((f) =>
    virtual ? f.path === openFolder : folderSlug(f) === folder,
  );
  const role = openedFolder?.role;
  // A shared folder whose rights do not allow changes (VIN-256): the reader offers no action that would fail.
  const readOnly = openedFolder?.canWrite === false;
  useWakeDue(); // what was put off and is due comes back to the inbox
  const batch = useMessageBatch();
  const purge = usePurge();
  const [labelsFor, setLabelsFor] = useState<string | null>(null); // the message whose "Labels" panel is open
  const base =
    searchId !== undefined
      ? searchPath(searchId)
      : labelName === undefined
        ? `/mail/${encodeURIComponent(folder)}`
        : labelPath(labelName);
  const toList = `${base}${search}`;
  // A saved search that is gone (deleted elsewhere): back to the inbox.
  if (searchId !== undefined && searchId !== NEW_SEARCH && settings.isSuccess && !saved)
    return <Navigate to="/mail/inbox" replace />;

  return (
    <>
      {purge.dialog}
      <AppShell
        messageOpen={messageId !== undefined}
        nav={
          <Sidebar
            address={address ?? ''}
            folderSlug={folder}
            labelName={labelName}
            searchId={searchId}
            onSignOut={(everywhere) => void signOut(everywhere)}
          />
        }
        list={
          <MessageListPane
            folderSlug={folder}
            labelName={labelName}
            searchView={searchView}
            messageId={messageId}
            address={address ?? undefined}
            onOpenLabels={setLabelsFor}
          />
        }
        reader={
          <ReadingPane
            messageId={messageId}
            address={address ?? undefined}
            onBack={layout === 'mobile' ? () => void navigate(toList) : undefined}
            folderRole={role}
            readOnly={readOnly}
            labelsFor={labelsFor}
            onLabelsForChange={setLabelsFor}
            quickReply={(message) => (
              <QuickReply
                messageId={message.id}
                senderName={message.senderName}
                address={address ?? ''}
                from={message.from}
                answerGoesTo={message.answerGoesTo}
              />
            )}
            onEdit={() => {
              if (messageId !== undefined)
                void navigate(`/compose?draft=${encodeURIComponent(messageId)}`);
            }}
            onCompose={(mode) => {
              if (messageId !== undefined)
                void navigate(`/compose?${mode}=${encodeURIComponent(messageId)}`);
            }}
            onPostponed={(kind) => {
              // A message put off leaves this list; one that is only awaited an answer to stays.
              if (kind === 'snooze') void navigate(toList);
            }}
            onAction={(action) => {
              if (messageId === undefined) return;
              if (action === 'delete') {
                // for good: asked first; the screen goes back to the list when it is confirmed
                purge.ask([messageId], () => void navigate(toList));
                return;
              }
              // The screen follows at once (see `useMessageBatch`): the message is no longer in this list afterwards (or is
              // unread again), so back to the list; if the server refuses, the list gets it back and a toast says so.
              batch.mutate({ ids: [messageId], action });
              void navigate(toList);
            }}
          />
        }
      />
    </>
  );
}
