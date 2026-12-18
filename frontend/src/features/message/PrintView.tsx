import { createPortal } from 'react-dom';
import { useTranslation } from 'react-i18next';
import { bodyToPrintText } from './print-text';
import type { MessageDetail } from './api';

function names(people: { name: string; address: string }[]): string {
  return people.map((p) => (p.name ? `${p.name} <${p.address}>` : p.address)).join(', ');
}

/**
 * The message as it is printed (VIN-216): the lines of the header, the names of the attachments and the text of the body, on a plain page. It
 * exists only while the browser prints (the application's own screens are hidden then), and it is made of text alone: the page of the message
 * stays in its isolated frame, which a browser cannot print in full.
 */
export function PrintView({ message }: { message: MessageDetail }) {
  const { t } = useTranslation();
  const body = bodyToPrintText(message.body, message.bodyFormat === 'text' ? 'text' : 'html');
  const row = (label: string, value: string | undefined) =>
    value ? (
      <p>
        <span className="font-semibold">{label}: </span>
        {value}
      </p>
    ) : null;

  return createPortal(
    <div data-print-root className="p-6 text-base text-ink">
      <h1 className="mb-3 text-xl font-semibold">{message.subject || t('list.noSubject')}</h1>
      <div className="mb-4 border-b border-line pb-3">
        {row(t('reader.printed.from'), message.from ? names([message.from]) : undefined)}
        {row(t('reader.printed.to'), names(message.to))}
        {row(t('reader.printed.cc'), names(message.cc))}
        {row(
          t('reader.printed.date'),
          message.date ? new Date(message.date).toLocaleString() : undefined,
        )}
        {row(
          t('reader.printed.attachments'),
          message.attachments.map((a) => a.fileName).join(', '),
        )}
      </div>
      <pre className="font-sans whitespace-pre-wrap">{body}</pre>
    </div>,
    document.body,
  );
}
