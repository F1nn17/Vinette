import { ImageOff, MailOpen } from 'lucide-react';
import { lazy, Suspense, useEffect, useRef, useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { MessageLabelsMenu } from '@/features/labels';
import { useSettings } from '@/features/settings';
import { describeApiError, type Translate } from '@/shared/api/describe-error';
import {
  answersGoElsewhere,
  cn,
  formatMessageDate,
  labelColor,
  looksLikeAddress,
  replyTargets,
} from '@/shared/lib';
import { Avatar, Button, LabelTag } from '@/shared/ui';
import { messageSourceHref, useMessage, verdictOf, type MessageDetail } from './api';
import { AttachmentList } from './AttachmentList';
import { useSetFlags } from './flags';
import { HeadersDialog } from './HeadersDialog';
import { ImageTrust } from './ImageTrust';
import { PrintView } from './PrintView';
import { UnsubscribeNotice } from './UnsubscribeNotice';
import { useSenderLists } from '@/features/filters';
import { LazySnoozeDialog } from '@/features/snooze';
import { useToast } from '@/shared/toast';
import { ConversationStrip } from '@/features/conversations';
import { ReceiptRequest } from './ReceiptRequest';
import { MessageFrame } from './MessageFrame';
import { ReaderActionBar, type ComposeFrom, type ReaderAction } from './ReaderActionBar';
import { SenderCheckBadge } from './SenderCheckBadge';
import { useDocumentTitle } from '@/shared/lib/document-title';
import { useResolvedTheme } from '@/shared/theme';

// The meeting card is rare and brings its own code: loaded only for a message that has an invitation.
const PgpNotice = lazy(() =>
  import('@/features/pgp/PgpNotice').then((m) => ({ default: m.PgpNotice })),
);
const SmimeNotice = lazy(() =>
  import('@/features/pgp/PgpNotice').then((m) => ({ default: m.SmimeNotice })),
);
const InvitationCard = lazy(() =>
  import('./InvitationCard').then((m) => ({ default: m.InvitationCard })),
);

export interface ReadingPaneProps {
  /** The open message; none shows a hint. */
  messageId?: string;
  /** The signed-in address: "To: you" is written when the message is addressed to it. */
  address?: string;
  /** On a phone the message fills the screen; this is what the "back" button does. Absent where the list is beside it. */
  onBack?: () => void;
  /** The kind of folder the message is in (inbox, archive, ...): the action that would leave it there is not offered. */
  folderRole?: string;
  /** Archives, marks as spam, deletes or marks as unread the open message; the screen decides where to go afterwards. */
  onAction?: (action: ReaderAction) => void;
  /** The open message was put off or is awaited an answer to (VIN-221); the screen goes back to the list for a put-off one. */
  onPostponed?: (kind: 'snooze' | 'remind') => void;
  /** Starts an answer or a forward of the open message; the screen decides where the editor opens. */
  onCompose?: (mode: ComposeFrom) => void;
  /** Opens the open draft in the editor (only in the drafts folder). */
  onEdit?: () => void;
  /** The quick reply shown under the message (not in the drafts folder); the screen supplies it, so that this pane knows nothing of how it answers. */
  quickReply?: (message: {
    id: string;
    senderName: string;
    /** The sender, and where an answer would go (Reply-To, else the sender): for the card to show the real recipient. */
    from: { name: string; address: string } | null;
    answerGoesTo: { name: string; address: string }[];
  }) => ReactNode;
  /** The message whose "Labels" panel is open, when the screen holds that state (the key `l` opens it from the list); absent: the pane holds it itself. */
  labelsFor?: string | null;
  onLabelsForChange?: (id: string | null) => void;
}

function EmptyState() {
  const { t } = useTranslation();
  return (
    <div className="flex h-full flex-col items-center justify-center gap-3 p-8 text-center text-muted">
      <MailOpen size={40} strokeWidth={1.4} aria-hidden />
      <p>{t('mailbox.noMessage')}</p>
    </div>
  );
}

function Skeleton() {
  const { t } = useTranslation();
  return (
    <div
      role="status"
      aria-label={t('common.loading')}
      className="mx-auto w-full max-w-[760px] px-10 py-7"
    >
      <div className="h-7 w-2/3 animate-pulse rounded-xs bg-line" />
      <div className="mt-6 flex items-center gap-3">
        <div className="size-[42px] animate-pulse rounded-full bg-line" />
        <div className="flex-1 space-y-2">
          <div className="h-4 w-1/3 animate-pulse rounded-xs bg-line" />
          <div className="h-3 w-1/2 animate-pulse rounded-xs bg-line/70" />
        </div>
      </div>
      <div className="mt-8 space-y-3">
        {[100, 92, 96, 70].map((width) => (
          <div
            key={width}
            className="h-4 animate-pulse rounded-xs bg-line/60"
            style={{ width: `${width}%` }}
          />
        ))}
      </div>
    </div>
  );
}

function recipients(message: MessageDetail, address: string | undefined, t: Translate): string {
  const to = message.to;
  if (to.length === 0) return t('reader.noRecipients');
  const mine = address?.toLowerCase();
  if (to.length === 1 && mine !== undefined && to[0]?.address.toLowerCase() === mine) {
    return t('reader.toYou', { address: to[0].address });
  }
  const names = to.slice(0, 3).map((a) => a.name || a.address);
  const more = to.length - names.length;
  return more > 0
    ? t('reader.toMany', { names: names.join(', '), count: more })
    : t('reader.to', { names: names.join(', ') });
}

interface HeaderProps {
  message: MessageDetail;
  address?: string;
  /** The reader asked for the pictures of this message. */
  imagesAsked: boolean;
  /** The pictures are being fetched. */
  imagesLoading: boolean;
  onShowImages: () => void;
}

function Header({ message, address, imagesAsked, imagesLoading, onShowImages }: HeaderProps) {
  const { t, i18n } = useTranslation();
  const labelColors = useSettings().data?.labelColors; // the colors the user chose for labels
  const sender = message.from;
  const name = sender ? sender.name || sender.address : t('list.noSender');
  const when = message.date
    ? formatMessageDate(new Date(message.date), new Date(), i18n.language)
    : null;
  const verdict = verdictOf(message);
  // Where an answer would go when the sender asked for it elsewhere (Reply-To): shown, as an answer sent there leaves the sender's own address.
  const answerGoes = message.replyTo.filter(
    (p) => p.address.toLowerCase() !== sender?.address.toLowerCase(),
  );
  const elsewhere = answersGoElsewhere(sender ?? null, answerGoes);
  const blocked = Number(message.blockedExternalResources);
  // the open message names the tab with its subject; the folder under it names it otherwise
  useDocumentTitle(message.subject || t('list.noSubject'), 1);
  return (
    <header className="flex flex-col gap-4">
      <div>
        <h1 id="reader-subject" className="text-subject font-bold text-ink">
          {message.subject || t('list.noSubject')}
        </h1>
        {message.labels.length > 0 && (
          <div className="mt-2 flex flex-wrap gap-1.5">
            {message.labels.map((label) => (
              <LabelTag key={label} color={labelColor(label, labelColors)}>
                {label}
              </LabelTag>
            ))}
          </div>
        )}
      </div>

      <div className="flex items-start gap-3">
        <span aria-hidden="true">
          <Avatar name={name} size={42} />
        </span>
        <div className="min-w-0 flex-1">
          {/* The whole address, never cut: it is what tells a real sender from one that only looks like it. */}
          <p className="break-words">
            <span className="text-message font-semibold text-ink">{name}</span>
            {sender && sender.name && (
              <span className="ml-2 text-secondary break-all text-muted">{sender.address}</span>
            )}
          </p>
          {sender && looksLikeAddress(sender.name) && (
            <p role="note" className="mt-1 text-secondary text-warning">
              {t('reader.nameLooksLikeAddress', { address: sender.address })}
            </p>
          )}
          <p className="truncate text-secondary text-muted">{recipients(message, address, t)}</p>
        </div>
        {when && (
          <time dateTime={message.date ?? undefined} className="shrink-0 text-secondary text-muted">
            {when}
          </time>
        )}
      </div>

      <SenderCheckBadge verdict={verdict} domain={message.sender.domain} />

      {answerGoes.length > 0 && (
        <p role="note" className={cn('text-secondary', elsewhere ? 'text-warning' : 'text-muted')}>
          {t(elsewhere ? 'reader.repliesGoElsewhere' : 'reader.repliesGoTo', {
            address: answerGoes.map((p) => p.address).join(', '),
          })}
        </p>
      )}

      <ReceiptRequest message={message} />

      {message.invitation && (
        <Suspense fallback={null}>
          <InvitationCard message={message} />
        </Suspense>
      )}

      <UnsubscribeNotice message={message} />

      <ConversationStrip messageId={message.id} address={address} />

      {blocked > 0 && (
        <div className="flex flex-wrap items-center gap-3 rounded-md bg-bg px-4 py-3 text-secondary text-text-2">
          <ImageOff size={18} strokeWidth={1.8} aria-hidden className="shrink-0 text-muted" />
          <p className="min-w-0 flex-1">
            {imagesAsked ? t('reader.imagesSomeMissing') : t('reader.imagesBlocked')}
          </p>
          {message.canShowImages && !imagesAsked && (
            <Button variant="secondary" size="sm" className="max-md:h-11" onClick={onShowImages}>
              {t('reader.showImages')}
            </Button>
          )}
          {imagesLoading && (
            <span role="status" className="text-muted">
              {t('common.loading')}
            </span>
          )}
        </div>
      )}

      <ImageTrust message={message} />
    </header>
  );
}

/**
 * The reading area (DESIGN.md §5): the action bar, then subject, labels, sender, the sender check, the notice about hidden
 * pictures and the body in its sandboxed frame. The attachments come before the body, so they are seen at once; the quick reply (VIN-103) follows it.
 */
export function ReadingPane({
  messageId,
  address,
  onBack,
  folderRole,
  onAction,
  onPostponed,
  onCompose,
  onEdit,
  quickReply,
  labelsFor: labelsForProp,
  onLabelsForChange,
}: ReadingPaneProps) {
  const { t } = useTranslation();
  const [fullFor, setFullFor] = useState<string | null>(null); // the message whose whole body was asked for
  const full = messageId !== undefined && fullFor === messageId;
  const dark = useResolvedTheme() === 'dark';
  const [originalFor, setOriginalFor] = useState<string | null>(null); // the message shown as it was written (dark theme only)
  const original = messageId !== undefined && originalFor === messageId;
  // The text of an OpenPGP message opened in this browser (VIN-226), as escaped HTML for the sandboxed frame; it never goes back to the server.
  const [pgpOpened, setPgpOpened] = useState<{ id: string; html: string } | null>(null);
  const [headersFor, setHeadersFor] = useState<string | null>(null); // the message whose headers are shown
  const [printing, setPrinting] = useState(false);
  const [imagesFor, setImagesFor] = useState<string | null>(null); // the message whose pictures were asked for
  const images = messageId !== undefined && imagesFor === messageId;
  const query = useMessage(messageId, { full, images });
  const [postponing, setPostponing] = useState<'snooze' | 'remind' | null>(null);
  const toast = useToast();
  const senderLists = useSenderLists(query.data?.from?.address);
  const flags = useSetFlags(messageId);
  const markedRead = useRef<string | null>(null);
  const [failedFor, setFailedFor] = useState<string | null>(null); // the message whose flag could not be saved
  const flagFailed = failedFor === messageId;
  const [ownLabelsFor, setOwnLabelsFor] = useState<string | null>(null);
  const labelsFor = labelsForProp !== undefined ? labelsForProp : ownLabelsFor;
  const setLabelsFor = onLabelsForChange ?? setOwnLabelsFor;
  const labelsOpen = messageId !== undefined && labelsFor === messageId;

  // Printing: the application's own screens are hidden (see `printing-message` in global.css), the printable copy of the message is the page, and the
  // browser's print window opens; when it closes, everything is back.
  useEffect(() => {
    if (!printing) return;
    document.body.classList.add('printing-message');
    const done = () => setPrinting(false);
    window.addEventListener('afterprint', done);
    const frame = requestAnimationFrame(() => window.print());
    return () => {
      cancelAnimationFrame(frame);
      window.removeEventListener('afterprint', done);
      document.body.classList.remove('printing-message');
    };
  }, [printing]);

  // Opening an unread message reads it. Decided once per message, when it is first shown: a message that was read when it
  // opened is not read again if it is marked unread while it is open ("Mark as unread", or a mark made elsewhere), and if the
  // server refuses, the mark goes back and is not forced again.
  const opened = query.data;
  const { mutate } = flags;
  useEffect(() => {
    if (messageId === undefined || !opened || markedRead.current === messageId) return;
    markedRead.current = messageId;
    if (!opened.seen) mutate({ seen: true });
  }, [messageId, opened, mutate]);

  if (messageId === undefined) return <EmptyState />;

  if (query.isPending) {
    return (
      <div className="flex h-full flex-col">
        <ReaderActionBar flagged={false} onBack={onBack} />
        <Skeleton />
      </div>
    );
  }

  if (query.isError) {
    return (
      <div className="flex h-full flex-col">
        <ReaderActionBar flagged={false} onBack={onBack} />
        <div
          role="alert"
          className="mx-auto flex w-full max-w-[760px] flex-col items-start gap-3 px-10 py-7 text-text-2"
        >
          <p>{describeApiError(query.error, t)}</p>
          <Button variant="secondary" size="sm" onClick={() => void query.refetch()}>
            {t('common.retry')}
          </Button>
        </div>
      </div>
    );
  }

  const message = query.data;
  return (
    <article aria-labelledby="reader-subject" className="flex h-full flex-col">
      <LazySnoozeDialog
        open={postponing !== null}
        mode={postponing ?? 'snooze'}
        ids={[messageId]}
        onClose={() => setPostponing(null)}
        onDone={() => {
          if (postponing) onPostponed?.(postponing);
        }}
      />
      <ReaderActionBar
        onBack={onBack}
        folderRole={folderRole}
        onAction={onAction}
        onCompose={onCompose}
        onEdit={onEdit}
        flagged={message.flagged}
        postpone={{
          onSnooze: () => setPostponing('snooze'),
          onRemind: folderRole === 'sent' ? () => setPostponing('remind') : undefined,
        }}
        senderLists={
          senderLists.available
            ? {
                onBlock: () => {
                  senderLists.add('block').then(
                    () => toast.show({ message: t('reader.senderBlocked') }),
                    (error: unknown) =>
                      toast.show({ tone: 'error', message: describeApiError(error, t) }),
                  );
                },
                onAllow: () => {
                  senderLists.add('allow').then(
                    () => toast.show({ message: t('reader.senderAllowed') }),
                    (error: unknown) =>
                      toast.show({ tone: 'error', message: describeApiError(error, t) }),
                  );
                },
              }
            : undefined
        }
        tools={{
          onHeaders: () => setHeadersFor(messageId),
          onDownloadSource: () => window.location.assign(messageSourceHref(messageId)),
          onPrint: () => setPrinting(true),
        }}
        labels={{
          open: labelsOpen,
          onToggle: () => setLabelsFor(labelsOpen ? null : messageId),
          menu: (
            <MessageLabelsMenu
              ids={[messageId]}
              labelsOfMessages={[message.labels]}
              onClose={() => setLabelsFor(null)}
            />
          ),
        }}
        onToggleFlag={() =>
          flags.mutate(
            { flagged: !message.flagged },
            { onSuccess: () => setFailedFor(null), onError: () => setFailedFor(messageId) },
          )
        }
      />
      <HeadersDialog
        messageId={messageId}
        open={headersFor === messageId}
        onClose={() => setHeadersFor(null)}
      />
      {printing && <PrintView message={message} />}
      {flagFailed && (
        <p
          role="alert"
          className="shrink-0 bg-warning-bg px-7 py-2 text-secondary text-warning max-md:px-4"
        >
          {t('reader.flagFailed')}
        </p>
      )}
      <div className="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto px-6 py-5 max-md:px-4">
        {/* Everything above and below the text stays put; only the text (the frame) scrolls. A very tall head (many attachments) gets its own scrollbar instead of squeezing the text out. Only a window too small for the head, a readable strip of text and the reply together scrolls as a whole. */}
        <div className="flex max-h-[45%] shrink-0 flex-col gap-5 overflow-y-auto">
          <Header
            message={message}
            address={address}
            imagesAsked={images}
            imagesLoading={images && query.isFetching}
            onShowImages={() => setImagesFor(messageId)}
          />
          {message.truncated && (
            <div className="flex flex-wrap items-center gap-3 rounded-md bg-bg px-4 py-3 text-secondary text-text-2">
              <p className="min-w-0 flex-1">{t('reader.truncated')}</p>
              {message.canShowFull && (
                <Button
                  variant="secondary"
                  size="sm"
                  className="max-md:h-11"
                  disabled={query.isFetching}
                  onClick={() => setFullFor(messageId)}
                >
                  {query.isFetching ? t('common.loading') : t('reader.showFull')}
                </Button>
              )}
            </div>
          )}
          <AttachmentList messageId={message.id} attachments={message.attachments} />
        </div>
        <div className="flex min-h-60 min-w-0 flex-1 flex-col gap-2">
          {message.pgp && (
            <Suspense fallback={null}>
              <PgpNotice
                key={message.id}
                message={message}
                onOpened={(html) => setPgpOpened(html === null ? null : { id: message.id, html })}
              />
            </Suspense>
          )}
          {message.signature && (
            <Suspense fallback={null}>
              <SmimeNotice message={message} />
            </Suspense>
          )}
          {dark && message.bodyFormat !== 'empty' && (
            <div className="flex shrink-0 justify-end">
              <Button
                variant="ghost"
                size="sm"
                className="max-md:h-11"
                aria-pressed={original}
                onClick={() => setOriginalFor(original ? null : messageId)}
              >
                {t(original ? 'reader.showDark' : 'reader.showAsIs')}
              </Button>
            </div>
          )}
          {pgpOpened?.id === message.id ? (
            <MessageFrame
              title={message.subject || t('list.noSubject')}
              body={pgpOpened.html}
              format="text"
              original={original}
            />
          ) : message.bodyFormat === 'empty' ? (
            <p className="text-muted">{t('reader.emptyBody')}</p>
          ) : (
            <MessageFrame
              title={message.subject || t('list.noSubject')}
              body={message.body}
              format={message.bodyFormat === 'text' ? 'text' : 'html'}
              original={original}
            />
          )}
        </div>
        {folderRole !== 'drafts' && (
          <div className="w-full max-w-[640px] shrink-0">
            {quickReply?.({
              id: message.id,
              senderName: message.from?.name || message.from?.address || '',
              from: message.from,
              answerGoesTo: replyTargets(message, address ?? ''),
            })}
          </div>
        )}
      </div>
    </article>
  );
}
