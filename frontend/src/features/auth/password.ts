import { useMutation, useQuery } from '@tanstack/react-query';
import { useActiveAccount } from '@/shared/api/active-account';
import { apiPost } from '@/shared/api/client';
import { fetchMe, type Me } from './api';
import { ME_KEY } from './session-context';

/** Whether this installation lets the user change the mailbox password here (the server says so in `GET /api/v1/me`). */
export function useCanChangePassword(): boolean {
  const account = useActiveAccount();
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  // These belong to the mailbox the user signed in with; a connected one has none of them.
  return account === null && data?.canChangePassword === true;
}

/** Whether the address book is set up and usable here (`canUseContacts` of `GET /api/v1/me`): "Contacts" is shown only then. */
export function useCanUseContacts(): boolean {
  const account = useActiveAccount();
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  // These belong to the mailbox the user signed in with; a connected one has none of them.
  return account === null && data?.canUseContacts === true;
}

/** Whether the calendar is set up and usable here (`canUseCalendar` of `GET /api/v1/me`): "Calendar" is shown only then. */
export function useCanUseCalendar(): boolean {
  const account = useActiveAccount();
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  // These belong to the mailbox the user signed in with; a connected one has none of them.
  return account === null && data?.canUseCalendar === true;
}

/** Whether keys for scripts and programs are switched on here (`canUseAppTokens` of `GET /api/v1/me`): their section of the settings is shown only then. */
export function useCanUseAppTokens(): boolean {
  const account = useActiveAccount();
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  // They belong to the mailbox the user signed in with; a connected one has none.
  return account === null && data?.canUseAppTokens === true;
}

/** Whether a folder can be taken out and mail put in (`canTransfer` of `GET /api/v1/me`). */
export function useCanTransfer(): boolean {
  const account = useActiveAccount();
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  // The file goes to and from the mailbox the user signed in with, not a connected one.
  return account === null && data?.canTransfer === true;
}

/** Whether filters, automatic answer and forwarding are set up and usable here (`canUseFilters` of `GET /api/v1/me`): "Filters" is shown only then. */
export function useCanUseFilters(): boolean {
  const account = useActiveAccount();
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  // These belong to the mailbox the user signed in with; a connected one has none of them.
  return account === null && data?.canUseFilters === true;
}

/** Whether the second step of sign-in (authenticator app, passkeys) can be turned on here (`canUseTwoFactor` of `GET /api/v1/me`). */
export function useCanUseTwoFactor(): boolean {
  const account = useActiveAccount();
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  // These belong to the mailbox the user signed in with; a connected one has none of them.
  return account === null && data?.canUseTwoFactor === true;
}

/**
 * Changes the password. The server ends every session of the mailbox and gives this browser a new one with the new password
 * (the answer sets the cookie), so nothing here has to be re-fetched.
 */
export function useChangePassword() {
  return useMutation({
    mutationFn: (body: { currentPassword: string; newPassword: string; keepAppTokens?: boolean }) =>
      apiPost<void>('/api/v1/auth/password', body),
  });
}

/** Whether another mailbox can be connected to this session (`canUseAccounts` of `GET /api/v1/me`): the account menu offers "Add mailbox" only then. */
export function useCanUseAccounts(): boolean {
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  return data?.canUseAccounts === true;
}

/**
 * What the administrator asks of the second step (`secondFactorRequired` and `secondFactorSetupRequired` of `GET /api/v1/me`, VIN-305): `required`
 * means the last way of taking it cannot be turned off; `setupRequired` means the mailbox has none yet and nothing else opens until it has.
 */
export function useSecondFactorPolicy(): { required: boolean; setupRequired: boolean } {
  const { data } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });
  return {
    required: data?.secondFactorRequired === true,
    setupRequired: data?.secondFactorSetupRequired === true,
  };
}
