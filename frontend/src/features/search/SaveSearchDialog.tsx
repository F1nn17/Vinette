import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Dialog, TextField } from '@/shared/ui';

export interface SaveSearchDialogProps {
  open: boolean;
  onClose: () => void;
  onSave: (name: string) => void;
  saving?: boolean;
}

/** Asks for the name a search is saved under. */
export function SaveSearchDialog({ open, onClose, onSave, saving = false }: SaveSearchDialogProps) {
  const { t } = useTranslation();
  const [name, setName] = useState('');
  if (!open) return null;
  const text = name.trim();
  return (
    <Dialog open onClose={onClose} title={t('search.saveTitle')} closeLabel={t('common.close')}>
      <form
        className="flex flex-col gap-4"
        onSubmit={(event) => {
          event.preventDefault();
          if (text !== '') onSave(text);
        }}
      >
        <TextField
          label={t('search.name')}
          value={name}
          maxLength={60}
          onChange={(event) => setName(event.target.value)}
        />
        <div className="flex justify-end gap-2">
          <Button type="button" variant="secondary" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={text === '' || saving}>
            {t('search.saveSubmit')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
