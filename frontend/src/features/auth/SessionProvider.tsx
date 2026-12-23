import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { onAccountGone, onMailOutdated, onUnauthorized } from '@/shared/api/client';
import { setActiveAccount, useActiveAccount } from '@/shared/api/active-account';
import { sessionEnded } from '@/shared/lib/session-end';
import { ACCOUNTS_KEY, fetchAccounts, switchAccount, useAccounts } from '@/features/accounts/api';
import { fetchMe, login, logout, logoutEverywhere, type Me } from './api';
import { deleteBrowserKeys, hasBrowserKeys } from './browser-keys';
import { ME_KEY, SessionContext, type SessionValue } from './session-context';
import { SignOutDialog } from './SignOutDialog';

/**
 * Knows who is signed in. The server is the source of truth (`GET /api/v1/me`); a 401 from any API call means the
 * session ended, which signs the user out here and drops everything cached for them.
 */
export function SessionProvider({ children }: { children: ReactNode }) {
  const queryClient = useQueryClient();
  const [notice, setNotice] = useState<SessionValue['notice']>(null);

  const { data, isPending } = useQuery<Me | null>({
    queryKey: ME_KEY,
    queryFn: ({ signal }) => fetchMe(signal),
    retry: false,
    staleTime: 5 * 60_000,
  });

  const activeAccount = useActiveAccount();
  const accounts = useAccounts(data?.canUseAccounts === true && activeAccount !== null).data;
  const shownAccount = accounts?.accounts.find((a) => a.handle === activeAccount);

  // The mailbox the screen shows went away (disconnected elsewhere, its password stopped working): back to the main one.
  useEffect(
    () =>
      onAccountGone(() => {
        void switchAccount(queryClient, null).then(() =>
          queryClient.invalidateQueries({ queryKey: ACCOUNTS_KEY }),
        );
      }),
    [queryClient],
  );
  // A remembered choice that the list of connected mailboxes does not know (the session is a new one): the main mailbox.
  useEffect(() => {
    if (accounts && activeAccount && !shownAccount) void switchAccount(queryClient, null);
  }, [accounts, activeAccount, shownAccount, queryClient]);

  // Signing out while this browser holds keys of the mailbox asks first (VIN-352).
  const [asking, setAsking] = useState<{ everywhere: boolean; mailboxes: string[] } | null>(null);
  const sessionsEnded = useRef(0);
  const cancelSignOut = useCallback(() => setAsking(null), []);

  /** Forgets the user and every query cached while they were signed in. */
  const endSession = useCallback(() => {
    sessionsEnded.current += 1;
    setAsking(null); // a session that ends by itself takes the question with it and leaves the keys alone
    queryClient.removeQueries({ predicate: (query) => query.queryKey[0] !== ME_KEY[0] });
    sessionEnded(); // the keys opened with a passphrase are locked again
    setActiveAccount(null);
    queryClient.setQueryData<Me | null>(ME_KEY, null);
  }, [queryClient]);

  useEffect(
    () =>
      onUnauthorized((code) => {
        setNotice(code === 'session_revoked' ? 'sessionRevoked' : null);
        endSession();
      }),
    [endSession],
  );

  // A recreated folder makes every cached message id of it wrong: reload what is on screen, forget the rest.
  useEffect(
    () =>
      onMailOutdated(() => {
        void queryClient.resetQueries({ predicate: (query) => query.queryKey[0] !== ME_KEY[0] });
      }),
    [queryClient],
  );

  const finishSignIn = useCallback(
    (mailbox: string) => {
      setNotice(null);
      queryClient.setQueryData<Me | null>(ME_KEY, {
        address: mailbox,
        canChangePassword: false,
        canUseContacts: false,
        canUseCalendar: false,
        canUseFilters: false,
        canUseTwoFactor: false,
        canUseAccounts: false,
        canUseAppTokens: false,
        canTransfer: false,
        secondFactorRequired: false,
        secondFactorSetupRequired: false,
      });
      // The answer to the sign-in names the address only; what else is available here (the address book, filters, a new password) comes from `/me`.
      void queryClient.invalidateQueries({ queryKey: ME_KEY });
    },
    [queryClient],
  );

  const signIn = useCallback(
    async (address: string, password: string, rememberMe: boolean) => {
      const result = await login({ address, password, rememberMe });
      if (result.secondFactorRequired) {
        // The password was right but nothing is open yet: the second step comes next.
        return { secondFactorMethods: result.secondFactorMethods ?? [] };
      }
      finishSignIn(result.address);
    },
    [finishSignIn],
  );

  const leave = useCallback(
    async (everywhere: boolean) => {
      let providerLogoutUrl: string | undefined;
      try {
        if (everywhere) await logoutEverywhere();
        else providerLogoutUrl = (await logout())?.providerLogoutUrl;
      } finally {
        endSession(); // even if the request failed, this browser must not keep acting as the user
      }
      // The organization's own sign-in ends too: its page takes over and brings the person back to the sign-in screen.
      if (providerLogoutUrl && /^https?:\/\//i.test(providerLogoutUrl)) {
        window.location.assign(providerLogoutUrl);
      }
    },
    [endSession],
  );

  // The mailbox that is shown: a connected one when the user chose it.
  const mailbox = shownAccount?.address ?? data?.address ?? null;

  // Every mailbox this sign-in has open: the one signed in with and the connected ones. Signing out leaves all of them.
  const primary = data?.address;
  const connects = data?.canUseAccounts === true;
  const sessionMailboxes = useCallback(async () => {
    if (!primary) return [];
    if (!connects) return [primary];
    const info = await queryClient.fetchQuery({
      queryKey: ACCOUNTS_KEY,
      queryFn: ({ signal }) => fetchAccounts(signal),
      staleTime: 0,
      retry: false,
    });
    return [...new Set([primary, ...info.accounts.map((a) => a.address)])];
  }, [primary, connects, queryClient]);

  const signOut = useCallback(
    async (everywhere = false) => {
      const session = sessionsEnded.current;
      // Without the list of connected mailboxes we look at those we know; deleting reads the list again.
      const mailboxes = await sessionMailboxes().catch(() => [
        ...new Set([primary, mailbox].filter((a): a is string => !!a)),
      ]);
      const ask = await hasBrowserKeys(mailboxes);
      if (sessionsEnded.current !== session) return; // the session ended by itself while we looked
      if (ask) setAsking({ everywhere, mailboxes });
      else await leave(everywhere);
    },
    [sessionMailboxes, primary, mailbox, leave],
  );

  const confirmSignOut = useCallback(
    async (deleteKeys: boolean) => {
      if (!asking) return;
      // The keys go first: if that fails the person is still signed in and is told, rather than walking away from a shared computer.
      if (deleteKeys) await deleteBrowserKeys(await sessionMailboxes());
      await leave(asking.everywhere);
    },
    [asking, sessionMailboxes, leave],
  );

  const value = useMemo<SessionValue>(
    () => ({
      status: isPending ? 'loading' : data ? 'signedIn' : 'signedOut',
      address: mailbox,
      notice,
      signIn,
      finishSignIn,
      signOut,
    }),
    [data, isPending, notice, mailbox, signIn, finishSignIn, signOut],
  );

  return (
    <SessionContext.Provider value={value}>
      {children}
      {asking && (
        <SignOutDialog
          mailboxes={asking.mailboxes}
          everywhere={asking.everywhere}
          onCancel={cancelSignOut}
          onConfirm={confirmSignOut}
        />
      )}
    </SessionContext.Provider>
  );
}
