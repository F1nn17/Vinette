/** A person on a message: what they are called (may be empty) and their address. */
export interface Person {
  name: string;
  address: string;
}

/** The domain of an address, in lower case; null when the text has no `@`. */
export function domainOf(address: string | null | undefined): string | null {
  const at = address?.lastIndexOf('@') ?? -1;
  return address && at >= 0 && at < address.length - 1
    ? address
        .slice(at + 1)
        .trim()
        .toLowerCase()
    : null;
}

/**
 * Whether the name a sender gave themselves looks like an address (`@`, or the angle brackets of `Name <address>`). A real name has neither; a
 * forged one such as `PayPal <service@paypal.com>` is there to be read as the sender's address while the true one is somewhere else.
 */
export function looksLikeAddress(name: string | null | undefined): boolean {
  return !!name && /[@<>]/.test(name);
}

/**
 * Who an answer to a message goes to: where the sender asked (Reply-To), or else the sender; for a message written by the mailbox itself, the
 * people it went to. The same rule decides the recipients of "Reply" and tells the reader where a quick answer will go.
 */
export function replyTargets(
  message: { from: Person | null; to: readonly Person[]; replyTo: readonly Person[] },
  own: string,
): Person[] {
  const me = own.toLowerCase();
  const notMe = (p: Person) => p.address.toLowerCase() !== me;
  if (message.from?.address.toLowerCase() === me) return message.to.filter(notMe);
  const asked = message.replyTo;
  return (asked.length > 0 ? asked : message.from ? [message.from] : []).filter(notMe);
}

/**
 * Whether an answer would go to another domain than the sender's own: the usual shape of an answer sent to the wrong party (`From: the director`,
 * `Reply-To: someone@elsewhere`). Mailing lists and ticket systems do it too, so it is a warning, not a ban.
 */
export function answersGoElsewhere(from: Person | null, targets: readonly Person[]): boolean {
  const own = domainOf(from?.address);
  return targets.some((t) => {
    const domain = domainOf(t.address);
    return domain !== null && domain !== own;
  });
}
