import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { formatFingerprint } from './crypto';
import type { Keyring } from './keyring';
import { findKey, WkdError, type FoundKey } from './wkd';

const NOTES = {
  notFound: 'compose.pgp.wkdNotFound',
  off: 'compose.pgp.wkdOff',
  tooMany: 'compose.pgp.wkdTooMany',
  mismatch: 'compose.pgp.wkdMismatch',
  failed: 'compose.pgp.wkdFailed',
} as const;

/**
 * Next to "no public key for …": a button per address that looks the key up on the recipient's own domain (VIN-269). A key that is found is not used
 * until the user has seen its fingerprint and said so; it is kept in this browser like one added by hand.
 */
export function FindKeys({ ring, addresses }: { ring: Keyring; addresses: string[] }) {
  const { t } = useTranslation();
  const [busy, setBusy] = useState<string | null>(null);
  const [candidate, setCandidate] = useState<{ address: string; key: FoundKey } | null>(null);
  const [note, setNote] = useState<string | null>(null);

  async function find(address: string) {
    setBusy(address);
    setNote(null);
    setCandidate(null);
    try {
      setCandidate({ address, key: await findKey(address) });
    } catch (e) {
      const kind = e instanceof WkdError ? e.kind : 'failed';
      setNote(t(NOTES[kind], { address }));
    } finally {
      setBusy(null);
    }
  }

  async function add() {
    if (!candidate) return;
    try {
      await ring.addPublic(candidate.key.armored);
      setNote(t('compose.pgp.wkdAdded', { address: candidate.address }));
    } catch {
      setNote(t(NOTES.failed, { address: candidate.address }));
    }
    setCandidate(null);
  }

  return (
    <div className="flex flex-col gap-2">
      {addresses.map((address) => (
        <Button
          key={address}
          type="button"
          variant="ghost"
          disabled={busy !== null}
          aria-busy={busy === address}
          onClick={() => void find(address)}
        >
          {busy === address ? t('compose.pgp.wkdFinding') : t('compose.pgp.wkdFind', { address })}
        </Button>
      ))}
      {candidate && (
        <div role="group" aria-label={candidate.address} className="flex flex-col gap-2">
          <p className="text-secondary text-text-2">
            {t('compose.pgp.wkdFound', {
              address: candidate.address,
              fingerprint: formatFingerprint(candidate.key.fingerprint),
            })}
          </p>
          <div className="flex gap-2">
            <Button type="button" onClick={() => void add()}>
              {t('compose.pgp.wkdAdd')}
            </Button>
            <Button type="button" variant="ghost" onClick={() => setCandidate(null)}>
              {t('compose.pgp.wkdDiscard')}
            </Button>
          </div>
        </div>
      )}
      {note && (
        <p role="status" className="text-secondary text-muted">
          {note}
        </p>
      )}
    </div>
  );
}
