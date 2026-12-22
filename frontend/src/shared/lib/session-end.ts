// What must be forgotten the moment the signed-in user is gone (VIN-300). Keys opened with a passphrase live in memory in the lazily loaded PGP and S/MIME code; that
// code registers here, so that the first load carries only this small registry and not the keys' code.
const handlers = new Set<() => void>();

/** Calls `handler` whenever the session ends (sign-out, a revoked or expired session). Returns a way to stop. */
export function onSessionEnd(handler: () => void): () => void {
  handlers.add(handler);
  return () => void handlers.delete(handler);
}

export function sessionEnded(): void {
  for (const handler of handlers) handler();
}
