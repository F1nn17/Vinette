import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { ApiError } from '@/shared/api/client';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, Dialog, Select, TextField } from '@/shared/ui';
import { useConnectAccount, type AccountsInfo, type ConnectedAccount } from './api';

export interface AddAccountDialogProps {
  /** The mail services the administrator lets people add a mailbox from. */
  servers: AccountsInfo['servers'];
  onClose: () => void;
  /** The mailbox was added (the password was right). */
  onAdded: (account: ConnectedAccount) => void;
}

/** The text of a refused connection: what happened and what to do, never where it went wrong (DESIGN.md §5, account switcher). */
function failureText(error: unknown, t: ReturnType<typeof useTranslation>['t']): string {
  if (error instanceof ApiError) {
    if (error.code === 'account_rejected') return t('accounts.errors.rejected');
    if (error.code === 'account_two_factor') return t('accounts.errors.secondStep');
    if (error.code === 'too_many_accounts') return t('accounts.errors.tooMany');
    if (error.code === 'conflict') return t('accounts.errors.already');
    if (error.code === 'bad_request' || error.code === 'validation_failed')
      return t('accounts.errors.check');
  }
  return describeApiError(error, t);
}

/**
 * The small window of "Add mailbox" (VIN-248): which of the allowed mail services, the address and the password of the other mailbox.
 * The password goes to the server once and is not kept here; the server checks it by signing in before it connects anything.
 */
export function AddAccountDialog({ servers, onClose, onAdded }: AddAccountDialogProps) {
  const { t } = useTranslation();
  const connect = useConnectAccount();
  const [serverId, setServerId] = useState(servers[0]?.id ?? '');
  const [login, setLogin] = useState('');
  const [password, setPassword] = useState('');
  const ready = serverId !== '' && login.trim() !== '' && password !== '';

  function submit(event: FormEvent) {
    event.preventDefault();
    if (!ready || connect.isPending) return;
    connect.mutate(
      { serverId, login: login.trim(), password },
      {
        onSuccess: (account) => {
          setPassword('');
          onAdded(account);
        },
        onError: () => setPassword(''),
      },
    );
  }

  return (
    <Dialog open onClose={onClose} title={t('accounts.add.title')} closeLabel={t('common.close')}>
      <form onSubmit={submit} noValidate className="flex flex-col gap-4">
        <p className="text-base text-text-2">{t('accounts.add.intro')}</p>
        {servers.length > 1 && (
          <Select
            label={t('accounts.add.service')}
            value={serverId}
            onChange={(event) => setServerId(event.target.value)}
          >
            {servers.map((server) => (
              <option key={server.id} value={server.id}>
                {server.name}
              </option>
            ))}
          </Select>
        )}
        <TextField
          label={t('accounts.add.address')}
          type="text"
          autoComplete="off"
          autoCapitalize="none"
          spellCheck={false}
          autoFocus
          value={login}
          onChange={(event) => setLogin(event.target.value)}
        />
        <TextField
          label={t('accounts.add.password')}
          type="password"
          autoComplete="off"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
        />
        {connect.error && (
          <p role="alert" className="text-secondary text-warning">
            {failureText(connect.error, t)}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            type="submit"
            disabled={!ready || connect.isPending}
            aria-busy={connect.isPending}
          >
            {t('accounts.add.submit')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
