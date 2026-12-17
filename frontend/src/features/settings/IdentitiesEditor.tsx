import { Plus, X } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, IconButton, TextField } from '@/shared/ui';
import { useIdentities, useSaveIdentities } from './identities';

const MAX_NAME = 100;
const MAX_IDENTITIES = 10;

interface Row {
  key: number;
  address: string;
  name: string;
}

/**
 * The addresses the user may send from besides the mailbox itself (VIN-209): an address and the name shown with it. The whole list is edited and
 * saved at once. Which domains are allowed is the administrator's choice; the server says so when an address is not.
 */
export function IdentitiesEditor() {
  const { t } = useTranslation();
  const save = useSaveIdentities();
  const saved = useIdentities();
  const [counter, setCounter] = useState(saved.length);
  const [rows, setRows] = useState<Row[]>(() =>
    saved.map((i, index) => ({ key: index, address: i.address, name: i.name })),
  );
  const [done, setDone] = useState(false);
  const incomplete = rows.some((r) => !/^[^\s@<>]+@[^\s@<>]+$/.test(r.address.trim()));

  const change = (key: number, patch: Partial<Row>) => {
    setDone(false);
    setRows((all) => all.map((r) => (r.key === key ? { ...r, ...patch } : r)));
  };

  return (
    <div className="flex flex-col gap-4">
      {rows.length === 0 && <p className="text-secondary text-muted">{t('identities.none')}</p>}
      <ul aria-label={t('identities.title')} className="flex flex-col gap-4">
        {rows.map((r, index) => (
          <li key={r.key} className="flex items-end gap-2 max-md:flex-col max-md:items-stretch">
            <TextField
              label={t('identities.address')}
              type="email"
              autoComplete="off"
              value={r.address}
              onChange={(e) => change(r.key, { address: e.target.value })}
              className="flex-1"
            />
            <TextField
              label={t('identities.name')}
              autoComplete="off"
              value={r.name}
              maxLength={MAX_NAME}
              onChange={(e) => change(r.key, { name: e.target.value })}
              className="flex-1"
            />
            <IconButton
              aria-label={t('identities.remove', { number: index + 1 })}
              onClick={() => {
                setDone(false);
                setRows((all) => all.filter((x) => x.key !== r.key));
              }}
            >
              <X size={18} strokeWidth={1.8} aria-hidden />
            </IconButton>
          </li>
        ))}
      </ul>
      <div>
        <Button
          variant="secondary"
          size="sm"
          className="max-md:h-11"
          disabled={rows.length >= MAX_IDENTITIES}
          icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
          onClick={() => {
            setDone(false);
            setRows((all) => [...all, { key: counter, address: '', name: '' }]);
            setCounter(counter + 1);
          }}
        >
          {t('identities.add')}
        </Button>
      </div>
      {save.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(save.error, t)}
        </p>
      )}
      {done && (
        <p role="status" className="text-secondary text-text-2">
          {t('identities.saved')}
        </p>
      )}
      {incomplete && rows.length > 0 && (
        <p className="text-meta text-muted">{t('identities.addressNeeded')}</p>
      )}
      <div className="flex justify-end">
        <Button
          disabled={save.isPending || incomplete}
          onClick={() =>
            save.mutate(
              rows.map((r) => ({ address: r.address.trim(), name: r.name.trim() })),
              { onSuccess: () => setDone(true) },
            )
          }
        >
          {t('identities.save')}
        </Button>
      </div>
    </div>
  );
}
