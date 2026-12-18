import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useNavigate } from 'react-router';
import { useFolders } from '@/features/mailbox/api';
import { folderLabel } from '@/features/mailbox/folder-label';
import { Button, Checkbox, Dialog, Select, TextField } from '@/shared/ui';
import { EMPTY_FORM, formToQuery, queryToForm, type SearchForm, type SearchIn } from './form';
import { NEW_SEARCH, searchPath } from './search-path';

export interface SearchDialogProps {
  open: boolean;
  onClose: () => void;
  /** The parameters of the search to change; without them the form starts empty. */
  initialQuery?: string;
  /** Called after the search is opened (the drawer of a phone closes). */
  onSearch?: () => void;
}

const WHERE: SearchIn[] = ['all', 'from', 'subject', 'body'];

/** The window of the advanced search (VIN-217): words, sender, dates, size, folder and what the message has. */
export function SearchDialog({ open, onClose, initialQuery = '', onSearch }: SearchDialogProps) {
  const { t } = useTranslation();
  if (!open) return null;
  return (
    <Dialog open onClose={onClose} title={t('search.title')} closeLabel={t('common.close')}>
      <Form
        // The form starts anew each time it opens, with the search it was opened for.
        initial={initialQuery === '' ? EMPTY_FORM : queryToForm(initialQuery)}
        onClose={onClose}
        onSearch={onSearch}
      />
    </Dialog>
  );
}

function Form({
  initial,
  onClose,
  onSearch,
}: {
  initial: SearchForm;
  onClose: () => void;
  onSearch?: () => void;
}) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const folders = useFolders();
  const [form, setForm] = useState(initial);
  const set = <K extends keyof SearchForm>(key: K, value: SearchForm[K]) =>
    setForm((current) => ({ ...current, [key]: value }));
  const query = formToQuery(form);

  return (
    <form
      className="flex flex-col gap-4"
      onSubmit={(event) => {
        event.preventDefault();
        if (query === '') return;
        onClose();
        onSearch?.();
        void navigate(`${searchPath(NEW_SEARCH)}?${query}`);
      }}
    >
      <TextField
        label={t('search.words')}
        value={form.q}
        maxLength={200}
        onChange={(event) => set('q', event.target.value)}
      />
      <Select
        label={t('search.in')}
        value={form.in}
        onChange={(event) => set('in', event.target.value as SearchIn)}
      >
        {WHERE.map((where) => (
          <option key={where} value={where}>
            {t(`search.where.${where}`)}
          </option>
        ))}
      </Select>
      <TextField
        label={t('search.from')}
        value={form.from}
        maxLength={100}
        onChange={(event) => set('from', event.target.value)}
      />
      <Select
        label={t('search.folder')}
        value={form.folder}
        onChange={(event) => set('folder', event.target.value)}
      >
        <option value="">{t('search.everywhere')}</option>
        {folders.data?.map((folder) => (
          <option key={folder.path} value={folder.path}>
            {folderLabel(folder, t)}
          </option>
        ))}
      </Select>
      <div className="grid grid-cols-2 gap-3">
        <TextField
          label={t('search.since')}
          type="date"
          value={form.since}
          onChange={(event) => set('since', event.target.value)}
        />
        <TextField
          label={t('search.before')}
          type="date"
          value={form.before}
          onChange={(event) => set('before', event.target.value)}
        />
        <TextField
          label={t('search.minSize')}
          inputMode="decimal"
          value={form.minSizeMb}
          onChange={(event) => set('minSizeMb', event.target.value)}
        />
        <TextField
          label={t('search.maxSize')}
          inputMode="decimal"
          value={form.maxSizeMb}
          onChange={(event) => set('maxSizeMb', event.target.value)}
        />
      </div>
      <div className="flex flex-col">
        <Checkbox
          label={t('search.attachment')}
          checked={form.attachment}
          onChange={(event) => set('attachment', event.target.checked)}
        />
        <Checkbox
          label={t('search.unread')}
          checked={form.unread}
          onChange={(event) => set('unread', event.target.checked)}
        />
        <Checkbox
          label={t('search.flagged')}
          checked={form.flagged}
          onChange={(event) => set('flagged', event.target.checked)}
        />
      </div>
      <div className="flex justify-end gap-2">
        <Button type="button" variant="secondary" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button type="submit" disabled={query === ''}>
          {t('search.submit')}
        </Button>
      </div>
    </form>
  );
}
