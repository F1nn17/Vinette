import { useId, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Checkbox, Dialog } from '@/shared/ui';

export interface SignOutDialogProps {
  /** The mailbox whose keys this browser holds. */
  address: string;
  /** "Sign out on all devices" was chosen. */
  everywhere: boolean;
  onCancel: () => void;
  /** Signs out; rejects when the keys could not be deleted (the person is then still signed in). */
  onConfirm: (deleteKeys: boolean) => Promise<void>;
}

/** The question of signing out in a browser that holds keys (DESIGN.md §5, VIN-352). The keys stay unless the box is ticked. */
export function SignOutDialog({ address, everywhere, onCancel, onConfirm }: SignOutDialogProps) {
  const { t } = useTranslation();
  const [deleteKeys, setDeleteKeys] = useState(false);
  const [failed, setFailed] = useState(false);
  const [busy, setBusy] = useState(false);
  const warningId = useId();

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setFailed(false);
    try {
      await onConfirm(deleteKeys);
    } catch {
      setFailed(true);
      setBusy(false);
    }
  }

  return (
    <Dialog
      open
      onClose={onCancel}
      title={t(everywhere ? 'signOutDialog.titleEverywhere' : 'signOutDialog.title')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={(e) => void submit(e)} className="flex flex-col gap-4">
        <p className="text-base break-words text-text-2">
          {t('signOutDialog.text', { address })}
        </p>
        <div className="flex flex-col gap-1">
          <Checkbox
            label={t('signOutDialog.deleteKeys')}
            checked={deleteKeys}
            onChange={(e) => setDeleteKeys(e.target.checked)}
            aria-describedby={warningId}
          />
          <p id={warningId} className="text-secondary text-muted">
            {t('signOutDialog.warning')}
            {everywhere && ` ${t('signOutDialog.everywhereNote')}`}
          </p>
        </div>
        {failed && (
          <p role="alert" className="text-secondary text-warning">
            {t('signOutDialog.failed')}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onCancel}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={busy} aria-busy={busy}>
            {t('signOutDialog.confirm')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
