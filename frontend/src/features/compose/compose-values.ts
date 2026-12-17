import type { Recipient } from './recipients';

/** What the form holds so far. */
export interface ComposeValues {
  to: Recipient[];
  cc: Recipient[];
  bcc: Recipient[];
  subject: string;
  /** The address to send from when it is not the mailbox itself (an alias saved in the settings); empty or absent: the mailbox. */
  from?: string;
}

export const EMPTY_COMPOSE: ComposeValues = { to: [], cc: [], bcc: [], subject: '' };
