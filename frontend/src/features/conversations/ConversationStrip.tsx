import { ChevronDown } from 'lucide-react';
import { useId, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { useFolders } from '@/features/mailbox/api';
import { folderOfId } from '@/features/mailbox/batch';
import { folderLabel, folderSlug } from '@/features/mailbox/folder-label';
import { cn, formatListDate } from '@/shared/lib';
import { useConversation } from './api';

export interface ConversationStripProps {
  /** The open message. */
  messageId: string;
  /** The signed-in address: a message from it is shown as "You". */
  address?: string;
}

/**
 * "Conversation" above an open message (VIN-215): the other messages of its conversation from all folders, oldest first, each
 * a link that opens it. Nothing is shown for a message that is alone in its conversation.
 */
export function ConversationStrip({ messageId, address }: ConversationStripProps) {
  const { t, i18n } = useTranslation();
  const conversation = useConversation(messageId);
  const folders = useFolders();
  const [open, setOpen] = useState(true);
  const panel = useId();
  const items = conversation.data?.items ?? [];
  if (items.length < 2) return null;
  const now = new Date();

  return (
    <section aria-label={t('conversation.title')} className="rounded-md border border-line">
      <button
        type="button"
        aria-expanded={open}
        aria-controls={panel}
        onClick={() => setOpen((value) => !value)}
        className="flex min-h-10 w-full items-center gap-2 rounded-md px-3.5 text-left text-secondary font-medium text-text-2 max-md:min-h-11"
      >
        <span className="flex-1">
          {t('conversation.summary', { count: items.length })}
          {conversation.data?.truncated ? ` ${t('conversation.more')}` : ''}
        </span>
        <ChevronDown
          size={16}
          strokeWidth={1.8}
          aria-hidden
          className={cn('transition-transform', open && 'rotate-180')}
        />
      </button>
      {open && (
        <ul id={panel} className="max-h-56 overflow-y-auto border-t border-subtle">
          {items.map((item) => {
            const folder = folders.data?.find((f) => f.path === folderOfId(item.id));
            const mine = address !== undefined && item.from?.address === address;
            const who = mine
              ? t('conversation.you')
              : item.from
                ? item.from.name || item.from.address
                : t('list.noSender');
            const current = item.id === messageId;
            return (
              <li key={item.id}>
                <Link
                  to={`/mail/${encodeURIComponent(folder ? folderSlug(folder) : 'inbox')}/${item.id}`}
                  aria-current={current ? 'true' : undefined}
                  className={cn(
                    'flex min-h-10 items-center gap-3 px-3.5 py-1.5 text-secondary max-md:min-h-11',
                    current
                      ? 'bg-accent-soft font-semibold text-accent'
                      : 'text-text-2 hover:bg-bg',
                  )}
                >
                  <span className="min-w-0 flex-1 truncate">{who}</span>
                  {folder && (
                    <span className="shrink-0 text-meta text-muted">{folderLabel(folder, t)}</span>
                  )}
                  <time dateTime={item.date} className="shrink-0 text-meta text-muted">
                    {formatListDate(new Date(item.date), now, i18n.language, {
                      yesterday: t('list.yesterday'),
                    })}
                  </time>
                </Link>
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
