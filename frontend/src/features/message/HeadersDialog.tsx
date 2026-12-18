import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, Dialog } from '@/shared/ui';
import { useMessageHeaders } from './api';

export interface HeadersDialogProps {
  messageId: string;
  open: boolean;
  onClose: () => void;
}

/**
 * "All headers" (VIN-216): the lines the mail carries, as plain text (never as markup), for the reader who wants to see where a message
 * really came from. Nothing in it is run or opened; the lines are asked for only while the window is open.
 */
export function HeadersDialog({ messageId, open, onClose }: HeadersDialogProps) {
  const { t } = useTranslation();
  const query = useMessageHeaders(messageId, open);

  return (
    <Dialog
      open={open}
      onClose={onClose}
      title={t('reader.headers.title')}
      closeLabel={t('common.close')}
      className="max-w-3xl"
    >
      {query.isPending && (
        <p role="status" className="text-muted">
          {t('common.loading')}
        </p>
      )}
      {query.isError && (
        <div role="alert" className="flex flex-col items-start gap-3 text-text-2">
          <p>{describeApiError(query.error, t)}</p>
          <Button variant="secondary" size="sm" onClick={() => void query.refetch()}>
            {t('common.retry')}
          </Button>
        </div>
      )}
      {query.data && query.data.length === 0 && (
        <p className="text-muted">{t('reader.headers.none')}</p>
      )}
      {query.data && query.data.length > 0 && (
        <dl
          tabIndex={0}
          aria-label={t('reader.headers.title')}
          className="max-h-[60vh] overflow-y-auto rounded-md bg-bg p-3 text-secondary focus-visible:outline-2 focus-visible:outline-accent"
        >
          {query.data.map((header, index) => (
            <div key={index} className="border-b border-subtle py-1.5 last:border-b-0">
              <dt className="font-semibold text-ink">{header.name}</dt>
              <dd className="break-all whitespace-pre-wrap text-text-2">{header.value}</dd>
            </div>
          ))}
        </dl>
      )}
    </Dialog>
  );
}
