import { BellOff } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { useToast } from '@/shared/toast';
import { Button, Dialog } from '@/shared/ui';
import { useUnsubscribe, type MessageDetail } from './api';

/**
 * "Unsubscribe" (VIN-218) above the text of a mailing-list message: the sender says how a reader can leave the list. Nothing happens
 * until the reader confirms: then the application asks the site of the list (or writes to its address, in the reader's name) itself; the
 * browser never contacts the sender. When the sender offers only a page, it is a plain link that opens in a new tab.
 */
export function UnsubscribeNotice({ message }: { message: MessageDetail }) {
  const offer = message.unsubscribe;
  return offer ? <Offer key={message.id} message={message} /> : null;
}

function Offer({ message }: { message: MessageDetail }) {
  const { t } = useTranslation();
  const toast = useToast();
  const offer = message.unsubscribe!;
  const unsubscribe = useUnsubscribe(message.id);
  const [asking, setAsking] = useState(false);
  const done = unsubscribe.isSuccess;

  const confirm = () =>
    unsubscribe.mutate(undefined, {
      onSuccess: (result) => {
        setAsking(false);
        // A copy in "Sent" that could not be kept is said, as for any message that is sent.
        const noCopy = result.copy === 'failed' || result.copy === 'no_sent_folder';
        toast.show({
          message: t(noCopy ? 'reader.unsubscribe.doneNoCopy' : 'reader.unsubscribe.doneToast'),
        });
      },
    });

  return (
    <section
      aria-label={t('reader.unsubscribe.title')}
      className="flex flex-wrap items-center gap-3 rounded-md bg-bg px-4 py-3 text-secondary text-text-2"
    >
      <BellOff size={18} strokeWidth={1.8} aria-hidden className="shrink-0 text-muted" />
      <p className="min-w-0 flex-1">
        {done ? t('reader.unsubscribe.done') : t('reader.unsubscribe.hint')}
      </p>
      {!done && offer.method === 'link' && offer.link && (
        <a
          href={offer.link}
          target="_blank"
          rel="noopener noreferrer"
          className="inline-flex h-8 items-center rounded-sm border border-line bg-surface px-3 text-secondary font-medium text-ink hover:bg-bg focus-visible:outline-2 focus-visible:outline-accent max-md:h-11"
        >
          {t('reader.unsubscribe.openPage')}
        </a>
      )}
      {!done && offer.method !== 'link' && (
        <Button
          variant="secondary"
          size="sm"
          className="max-md:h-11"
          onClick={() => setAsking(true)}
        >
          {t('reader.unsubscribe.button')}
        </Button>
      )}
      <Dialog
        open={asking}
        onClose={() => setAsking(false)}
        title={t('reader.unsubscribe.confirmTitle')}
        closeLabel={t('common.close')}
      >
        <div className="flex flex-col gap-4">
          <p className="text-text-2">
            {t(
              offer.method === 'mail'
                ? 'reader.unsubscribe.confirmMail'
                : 'reader.unsubscribe.confirmSite',
              {
                target: offer.target,
              },
            )}
          </p>
          {unsubscribe.isError && (
            <p role="alert" className="text-warning">
              {describeApiError(unsubscribe.error, t)}
            </p>
          )}
          <div className="flex justify-end gap-2">
            <Button variant="ghost" onClick={() => setAsking(false)}>
              {t('common.cancel')}
            </Button>
            <Button disabled={unsubscribe.isPending} onClick={confirm}>
              {t('reader.unsubscribe.confirm')}
            </Button>
          </div>
        </div>
      </Dialog>
    </section>
  );
}
