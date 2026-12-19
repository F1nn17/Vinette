import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useState, type ReactNode } from 'react';
import { useNavigate } from 'react-router';
import { useActiveAccount } from '@/shared/api/active-account';
import { fetchMe, type Me } from '@/features/auth/api';
import { ME_KEY } from '@/features/auth/session-context';
import { AddAccountDialog } from './AddAccountDialog';
import { switchAccount, useAccounts, useDisconnectAccount } from './api';

/** What the account menu shows and does about the connected mailboxes. */
export interface AccountSwitcher {
  /** The mailbox the user signed in with. */
  primary: string;
  accounts: { handle: string; address: string }[];
  /** The handle of the mailbox that is shown; null for the main one. */
  active: string | null;
  canAdd: boolean;
  /** Shows a mailbox (null: the main one). */
  onSwitch: (handle: string | null) => void;
  onAdd: () => void;
  onDisconnect: (handle: string) => void;
}

/**
 * The state behind the switcher of mailboxes in the account menu (VIN-248): the list, switching (the screen starts over on the
 * inbox of the other mailbox: what was open belongs to the one that was shown), disconnecting and the window that adds one.
 * `switcher` is null where the administrator has not enabled several mailboxes.
 */
export function useAccountSwitcher(): { switcher: AccountSwitcher | null; dialog: ReactNode } {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const active = useActiveAccount();
  const { data: me } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  const info = useAccounts(me?.canUseAccounts === true).data;
  const disconnect = useDisconnectAccount();
  const [adding, setAdding] = useState(false);

  const open = async (handle: string | null) => {
    await switchAccount(queryClient, handle);
    void navigate('/mail/inbox');
  };

  if (!me?.canUseAccounts || !info?.enabled) return { switcher: null, dialog: null };

  const accounts = info.accounts.map((a) => ({ handle: a.handle, address: a.address }));
  const switcher: AccountSwitcher = {
    primary: me.address,
    accounts,
    active,
    canAdd: info.servers.length > 0 && accounts.length < Number(info.max),
    onSwitch: (handle) => void open(handle),
    onAdd: () => setAdding(true),
    onDisconnect: (handle) => {
      const wasShown = active === handle;
      disconnect.mutate(handle, { onSuccess: () => wasShown && void navigate('/mail/inbox') });
    },
  };
  const dialog = adding ? (
    <AddAccountDialog
      servers={info.servers}
      onClose={() => setAdding(false)}
      onAdded={(account) => {
        setAdding(false);
        void open(account.handle);
      }}
    />
  ) : null;
  return { switcher, dialog };
}
