import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, ProgressBar, Select } from '@/shared/ui';
import { folderLabel } from '@/features/mailbox/folder-label';
import { useFolders } from '@/features/mailbox/api';
import { exportUrl, useImportMail } from './transfer';

const LINK =
  'inline-flex h-10 items-center rounded-md border border-control bg-surface px-4 text-base font-medium text-text-2 hover:bg-bg focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent';

/**
 * The "Import and export" card of the settings (VIN-232): a folder as one file or as a zip of messages, and mail from such a file into a folder.
 * The result of an import is told in numbers: how many messages came in, were skipped (already there) or could not be read.
 */
export function TransferCard() {
  const { t } = useTranslation();
  const folders = useFolders();
  const choices = (folders.data ?? []).filter((f) => f.canContainMessages);
  const [path, setPath] = useState('INBOX');
  const [progress, setProgress] = useState<number | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const importMail = useImportMail();
  const folder = choices.find((f) => f.path === path) ?? choices[0];
  const target = folder?.path ?? path;

  function pick(file: File | undefined) {
    if (!file || !folder) return;
    setProgress(0);
    importMail.mutate(
      { folder: target, file, onProgress: setProgress },
      {
        onSettled: () => {
          setProgress(null);
          if (input.current) input.current.value = '';
        },
      },
    );
  }

  const result = importMail.data;
  return (
    <div className="flex flex-col gap-4">
      <Select
        label={t('settings.transfer.folder')}
        value={target}
        onChange={(event) => setPath(event.target.value)}
      >
        {choices.map((f) => (
          <option key={f.path} value={f.path}>
            {folderLabel(f, t)}
          </option>
        ))}
      </Select>

      <div className="flex flex-wrap gap-3">
        <a className={LINK} href={exportUrl(target, 'mbox')} download>
          {t('settings.transfer.exportMbox')}
        </a>
        <a className={LINK} href={exportUrl(target, 'zip')} download>
          {t('settings.transfer.exportZip')}
        </a>
      </div>
      <p className="text-secondary text-muted">{t('settings.transfer.exportHint')}</p>

      <div className="flex flex-col gap-2">
        <input
          ref={input}
          type="file"
          accept=".mbox,.mbx,.eml,.zip"
          className="sr-only"
          tabIndex={-1}
          aria-hidden="true"
          onChange={(event) => pick(event.target.files?.[0])}
        />
        <div>
          <Button
            variant="secondary"
            disabled={importMail.isPending || !folder?.canWrite}
            aria-busy={importMail.isPending}
            onClick={() => input.current?.click()}
          >
            {importMail.isPending
              ? t('settings.transfer.importing')
              : t('settings.transfer.import')}
          </Button>
        </div>
        <p className="text-secondary text-muted">{t('settings.transfer.importHint')}</p>
        {progress !== null && (
          <ProgressBar
            aria-label={t('settings.transfer.progress')}
            value={Math.round(progress * 100)}
          />
        )}
      </div>

      {result && (
        <div role="status" className="flex flex-col gap-1 text-secondary text-text-2">
          <p>
            {t('settings.transfer.result', {
              imported: Number(result.imported),
              skipped: Number(result.skipped),
              failed: Number(result.failed),
            })}
            {Number(result.duplicates ?? 0) > 0 &&
              ` ${t('settings.transfer.resultDuplicates', { duplicates: Number(result.duplicates) })}`}
          </p>
          {result.stopped && <p className="text-warning">{stoppedText(result.stopped, t)}</p>}
        </div>
      )}
      {importMail.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(importMail.error, t)}
        </p>
      )}
    </div>
  );
}

/** Why an import ended before the end of the file, in words (the reasons are those of the server's `stopped`). */
function stoppedText(reason: string, t: (key: string) => string): string {
  switch (reason) {
    case 'timeout':
      return t('settings.transfer.stoppedTimeout');
    case 'unpacked_limit':
      return t('settings.transfer.stoppedUnpacked');
    default:
      return t('settings.transfer.stoppedUnreadable');
  }
}
