import { createContext, useContext } from 'react';

export const ME_KEY = ['me'] as const;

/** The password was right; these are the ways to take the second step: `authenticator`, `passkey`, `recovery`. */
export interface SignInResult {
  secondFactorMethods: string[];
}

export type SessionStatus = 'loading' | 'signedIn' | 'signedOut';

export interface SessionValue {
  status: SessionStatus;
  /** The signed-in mailbox address; null unless `status` is `signedIn`. */
  address: string | null;
  /** Why the last session ended, shown on the login screen: the mail provider no longer accepts the saved password. */
  notice: 'sessionRevoked' | null;
  /** Resolves with `secondFactorMethods` when the password was right but a second step is asked for next (nothing is signed in yet). */
  signIn: (address: string, password: string, rememberMe: boolean) => Promise<SignInResult | void>;
  /** The second step passed: the mailbox is signed in. */
  finishSignIn: (mailbox: string) => void;
  /** Ends this session, or with `everywhere` the sessions of the mailbox on all devices. */
  signOut: (everywhere?: boolean) => Promise<void>;
}

export const SessionContext = createContext<SessionValue | null>(null);

export function useSession(): SessionValue {
  const value = useContext(SessionContext);
  if (!value) throw new Error('useSession must be used inside <SessionProvider>');
  return value;
}
