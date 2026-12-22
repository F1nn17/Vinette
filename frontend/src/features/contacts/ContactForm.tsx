import { Plus, X } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { cn } from '@/shared/lib/cn';
import { Button, IconButton, TextArea, TextField } from '@/shared/ui';
import { Confirm } from '@/features/mailbox/Confirm';
import { useDeleteContact, useSaveContact, type Contact } from './api';

const EMAIL_TYPES = ['', 'work', 'home', 'other'] as const;
const PHONE_TYPES = ['', 'cell', 'work', 'home', 'fax', 'other'] as const;
const MAX_ITEMS = 20;

interface Row {
  key: number;
  value: string;
  type: string;
}

const selectClass =
  'h-11 rounded-sm border border-field bg-surface px-2 text-base text-ink focus:border-accent focus:outline-2 focus:outline-accent';

export interface ContactFormProps {
  /** The contact being changed; null for a new one. */
  contact: Contact | null;
  /** Called with the saved contact. */
  onSaved: (contact: Contact) => void;
  /** Called once the contact is deleted. */
  onDeleted: () => void;
  /** Called when the user gives up (new contact) or wants the list back (a narrow screen). */
  onClose: () => void;
}

/**
 * A contact being made or changed (DESIGN.md, «Контакты»): name, company, addresses and numbers with their kind, groups (separated by commas) and a
 * note. The card is saved as a whole; the version it was opened at goes with it, so a change made meanwhile is reported, not overwritten.
 */
// eslint-disable-next-line complexity -- 26 when the limit of 25 was introduced (VIN-316).
export function ContactForm({ contact, onSaved, onDeleted, onClose }: ContactFormProps) {
  const { t } = useTranslation();
  const save = useSaveContact();
  const remove = useDeleteContact();
  const [name, setName] = useState(contact?.name ?? '');
  const [organization, setOrganization] = useState(contact?.organization ?? '');
  const [note, setNote] = useState(contact?.note ?? '');
  const [groups, setGroups] = useState((contact?.groups ?? []).join(', '));
  const [counter, setCounter] = useState(100);
  const [emails, setEmails] = useState<Row[]>(
    (contact?.emails ?? []).map((e, i) => ({ key: i, value: e.value, type: e.type ?? '' })),
  );
  const [phones, setPhones] = useState<Row[]>(
    (contact?.phones ?? []).map((p, i) => ({ key: i + 50, value: p.value, type: p.type ?? '' })),
  );
  const [asking, setAsking] = useState(false);

  const badEmail = emails.some((e) => !/^[^\s@<>]+@[^\s@<>]+$/.test(e.value.trim()));
  const invalid = name.trim() === '' || badEmail || phones.some((p) => p.value.trim() === '');

  const change = (set: typeof setEmails, key: number, patch: Partial<Row>) =>
    set((all) => all.map((r) => (r.key === key ? { ...r, ...patch } : r)));

  const submit = (event: React.SyntheticEvent) => {
    event.preventDefault();
    if (invalid || save.isPending) return;
    save.mutate(
      {
        id: contact?.id ?? null,
        body: {
          name: name.trim(),
          emails: emails.map((e) => ({ value: e.value.trim(), type: e.type || null })),
          phones: phones.map((p) => ({ value: p.value.trim(), type: p.type || null })),
          organization: organization.trim(),
          note,
          groups: groups
            .split(',')
            .map((g) => g.trim())
            .filter(Boolean),
          eTag: contact?.eTag ?? null,
        },
      },
      { onSuccess: onSaved },
    );
  };

  const list = (
    title: string,
    add: string,
    remove_: string,
    valueLabel: string,
    typeLabel: string,
    rows: Row[],
    set: typeof setEmails,
    types: readonly string[],
    typeKey: string,
    inputType: string,
  ) => (
    <fieldset className="flex flex-col gap-2">
      <legend className="mb-1 text-secondary font-medium text-text-2">{title}</legend>
      {rows.map((r, index) => (
        <div key={r.key} className="flex items-end gap-2">
          <TextField
            label={`${valueLabel} ${index + 1}`}
            type={inputType}
            autoComplete="off"
            value={r.value}
            onChange={(e) => change(set, r.key, { value: e.target.value })}
            className="min-w-0 flex-1"
          />
          <select
            aria-label={`${typeLabel} ${index + 1}`}
            value={r.type}
            onChange={(e) => change(set, r.key, { type: e.target.value })}
            className={selectClass}
          >
            {types.map((k) => (
              <option key={k} value={k}>
                {k === '' ? t('contacts.type.none') : t(`contacts.${typeKey}.${k}`)}
              </option>
            ))}
          </select>
          <IconButton
            aria-label={`${remove_} ${index + 1}`}
            onClick={() => set((all) => all.filter((x) => x.key !== r.key))}
          >
            <X size={18} strokeWidth={1.8} aria-hidden />
          </IconButton>
        </div>
      ))}
      <div>
        <Button
          variant="secondary"
          size="sm"
          className="max-md:h-11"
          disabled={rows.length >= MAX_ITEMS}
          icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
          onClick={() => {
            set((all) => [...all, { key: counter, value: '', type: '' }]);
            setCounter(counter + 1);
          }}
        >
          {add}
        </Button>
      </div>
    </fieldset>
  );

  const failure =
    save.isError || remove.isError ? describeApiError(save.error ?? remove.error, t) : null;

  return (
    <form
      onSubmit={submit}
      noValidate
      aria-label={contact ? t('contacts.form.edit') : t('contacts.form.new')}
      className="flex flex-col gap-5"
    >
      <TextField
        label={t('contacts.form.name')}
        value={name}
        maxLength={200}
        autoComplete="off"
        onChange={(e) => setName(e.target.value)}
      />
      <TextField
        label={t('contacts.form.organization')}
        value={organization}
        maxLength={200}
        autoComplete="off"
        onChange={(e) => setOrganization(e.target.value)}
      />
      {list(
        t('contacts.form.emails'),
        t('contacts.form.addEmail'),
        t('contacts.form.removeEmail'),
        t('contacts.form.email'),
        t('contacts.form.emailType'),
        emails,
        setEmails,
        EMAIL_TYPES,
        'emailType',
        'email',
      )}
      {badEmail && (
        <p className="-mt-3 text-meta text-warning">{t('contacts.form.emailInvalid')}</p>
      )}
      {list(
        t('contacts.form.phones'),
        t('contacts.form.addPhone'),
        t('contacts.form.removePhone'),
        t('contacts.form.phone'),
        t('contacts.form.phoneType'),
        phones,
        setPhones,
        PHONE_TYPES,
        'phoneType',
        'tel',
      )}
      <TextField
        label={t('contacts.form.groups')}
        hint={t('contacts.form.groupsHint')}
        value={groups}
        autoComplete="off"
        onChange={(e) => setGroups(e.target.value)}
      />
      <TextArea
        label={t('contacts.form.note')}
        rows={4}
        maxLength={4000}
        value={note}
        onChange={(e) => setNote(e.target.value)}
      />
      {failure && (
        <p role="alert" className="text-secondary text-warning">
          {failure}
        </p>
      )}
      <div className={cn('flex flex-wrap items-center gap-2', contact && 'justify-between')}>
        {contact && (
          <Button variant="ghost" className="max-md:h-11" onClick={() => setAsking(true)}>
            {t('contacts.form.delete')}
          </Button>
        )}
        <div className="flex gap-2">
          <Button variant="secondary" className="max-md:h-11" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" className="max-md:h-11" disabled={invalid || save.isPending}>
            {t('contacts.form.save')}
          </Button>
        </div>
      </div>
      {asking && contact && (
        <Confirm
          title={t('contacts.delete.title')}
          text={t('contacts.delete.text', { name: contact.name })}
          confirm={t('contacts.delete.confirm')}
          onClose={() => setAsking(false)}
          onConfirm={() => {
            setAsking(false);
            remove.mutate({ id: contact.id, etag: contact.eTag ?? null }, { onSuccess: onDeleted });
          }}
        />
      )}
    </form>
  );
}
