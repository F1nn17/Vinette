import { Copy, Download, KeyRound, Lock, Plus, Trash2 } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import type { TFunction } from 'i18next';
import { useTranslation } from 'react-i18next';
import { Button, Dialog, IconButton, TextArea, TextField } from '@/shared/ui';
import { formatFingerprint, isPrivateKeyProtected, PgpError } from './crypto';
import { lockAll, useKeyring, type Keyring } from './keyring';
import { MIN_PASSPHRASE, passphraseStrength } from './passphrase';

function errorText(error: unknown, t: (key: string) => string): string {
  if (error instanceof PgpError && (error.kind === 'badKey' || error.kind === 'badPassphrase')) {
    return t(`settings.pgp.errors.${error.kind}`);
  }
  return t('settings.pgp.errors.generic');
}

/** A file made in the browser (nothing goes to the server). */
function download(name: string, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.click();
  URL.revokeObjectURL(url);
}

function PassphrasePair({
  passphrase,
  again,
  onPassphrase,
  onAgain,
}: {
  passphrase: string;
  again: string;
  onPassphrase: (v: string) => void;
  onAgain: (v: string) => void;
}) {
  const { t } = useTranslation();
  const strength = passphraseStrength(passphrase);
  // The hint is words, not only a colour; it is read out when the field is focused (aria-describedby).
  const hint = passphrase
    ? t(`settings.pgp.strength.${strength}`, { count: MIN_PASSPHRASE })
    : t('settings.pgp.passphraseHint', { count: MIN_PASSPHRASE });
  return (
    <>
      <TextField
        label={t('settings.pgp.passphrase')}
        type="password"
        autoComplete="new-password"
        hint={hint}
        value={passphrase}
        onChange={(e) => onPassphrase(e.target.value)}
      />
      <TextField
        label={t('settings.pgp.passphraseAgain')}
        type="password"
        autoComplete="new-password"
        value={again}
        onChange={(e) => onAgain(e.target.value)}
      />
    </>
  );
}

/** Checks a new passphrase: long enough and typed twice the same. Returns the problem, if any. */
function passphraseProblem(passphrase: string, again: string, t: TFunction): string | null {
  if ([...passphrase].length < MIN_PASSPHRASE)
    return t('settings.pgp.passphraseShort', { count: MIN_PASSPHRASE });
  if (passphrase !== again) return t('settings.pgp.passphraseMismatch');
  return null;
}

function CreateDialog({ ring, onClose }: { ring: Keyring; onClose: () => void }) {
  const { t } = useTranslation();
  const [name, setName] = useState('');
  const [passphrase, setPassphrase] = useState('');
  const [again, setAgain] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    const problem = passphraseProblem(passphrase, again, t);
    if (problem) return setError(problem);
    setBusy(true);
    try {
      await ring.create(name.trim(), passphrase);
      onClose();
    } catch (e) {
      setError(errorText(e, t));
      setBusy(false);
    }
  }

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('settings.pgp.createTitle')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={(e) => void submit(e)} noValidate className="flex flex-col gap-4">
        <p className="text-base text-text-2">{t('settings.pgp.createText')}</p>
        <TextField
          label={t('settings.pgp.name')}
          autoComplete="name"
          autoFocus
          value={name}
          onChange={(e) => setName(e.target.value)}
        />
        <PassphrasePair
          passphrase={passphrase}
          again={again}
          onPassphrase={setPassphrase}
          onAgain={setAgain}
        />
        {error && (
          <p role="alert" className="text-secondary text-warning">
            {error}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={busy || !passphrase} aria-busy={busy}>
            {t('settings.pgp.create')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

function ImportDialog({ ring, onClose }: { ring: Keyring; onClose: () => void }) {
  const { t } = useTranslation();
  const [armored, setArmored] = useState('');
  const [passphrase, setPassphrase] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!armored.trim() || !passphrase) return;
    setBusy(true);
    try {
      // A key that already has a password keeps it (old keys open as before). A key without one is locked now with the
      // typed password, so it must be a proper one.
      if (
        !(await isPrivateKeyProtected(armored.trim())) &&
        [...passphrase].length < MIN_PASSPHRASE
      ) {
        setError(t('settings.pgp.passphraseShort', { count: MIN_PASSPHRASE }));
        setBusy(false);
        return;
      }
      await ring.importOwn(armored.trim(), passphrase);
      onClose();
    } catch (e) {
      setError(errorText(e, t));
      setBusy(false);
    }
  }

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('settings.pgp.importTitle')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={(e) => void submit(e)} noValidate className="flex flex-col gap-4">
        <p className="text-base text-text-2">{t('settings.pgp.importText')}</p>
        <TextArea
          label={t('settings.pgp.privateKeyText')}
          rows={6}
          autoFocus
          spellCheck={false}
          value={armored}
          onChange={(e) => setArmored(e.target.value)}
        />
        <TextField
          label={t('settings.pgp.importPassphrase')}
          type="password"
          autoComplete="off"
          value={passphrase}
          onChange={(e) => setPassphrase(e.target.value)}
        />
        {error && (
          <p role="alert" className="text-secondary text-warning">
            {error}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={busy || !armored.trim() || !passphrase} aria-busy={busy}>
            {t('settings.pgp.save')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

function DownloadDialog({ ring, onClose }: { ring: Keyring; onClose: () => void }) {
  const { t } = useTranslation();
  const [passphrase, setPassphrase] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    try {
      download('private-key.asc', await ring.readPrivate(passphrase));
      onClose();
    } catch (e) {
      setError(errorText(e, t));
      setBusy(false);
    }
  }

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('settings.pgp.downloadPrivate')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={(e) => void submit(e)} noValidate className="flex flex-col gap-4">
        <TextField
          label={t('settings.pgp.passphrase')}
          type="password"
          autoComplete="current-password"
          autoFocus
          value={passphrase}
          onChange={(e) => setPassphrase(e.target.value)}
        />
        {error && (
          <p role="alert" className="text-secondary text-warning">
            {error}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={busy || !passphrase} aria-busy={busy}>
            {t('settings.pgp.downloadPrivate')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

function AddPublicDialog({ ring, onClose }: { ring: Keyring; onClose: () => void }) {
  const { t } = useTranslation();
  const [armored, setArmored] = useState('');
  const [error, setError] = useState<string | null>(null);

  async function submit(event: FormEvent) {
    event.preventDefault();
    try {
      await ring.addPublic(armored.trim());
      onClose();
    } catch (e) {
      setError(errorText(e, t));
    }
  }

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('settings.pgp.addContactKey')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={(e) => void submit(e)} noValidate className="flex flex-col gap-4">
        <TextArea
          label={t('settings.pgp.publicKeyText')}
          rows={6}
          autoFocus
          spellCheck={false}
          value={armored}
          onChange={(e) => setArmored(e.target.value)}
        />
        {error && (
          <p role="alert" className="text-secondary text-warning">
            {error}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button type="button" variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={!armored.trim()}>
            {t('settings.pgp.save')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

type Flow = 'create' | 'import' | 'remove' | 'addPublic' | 'download' | null;

/** Keys for mail encryption and signing, kept in this browser only (VIN-226, ADR-0027). */
export function PgpCard() {
  const { t } = useTranslation();
  const [copied, setCopied] = useState(false);
  const ring = useKeyring();
  const [flow, setFlow] = useState<Flow>(null);

  if (ring.loading) {
    return <p className="text-secondary text-muted">{t('settings.pgp.loading')}</p>;
  }

  const own = ring.own;
  return (
    <div className="flex flex-col gap-5">
      {own ? (
        <div className="flex flex-col gap-3">
          <h3 className="text-base font-semibold text-ink">{t('settings.pgp.yourKey')}</h3>
          <p className="font-mono text-secondary break-all text-text-2">
            {t('settings.pgp.fingerprint', { value: formatFingerprint(own.fingerprint) })}
          </p>
          <p className="text-secondary text-muted">
            {ring.isUnlocked ? t('settings.pgp.unlocked') : t('settings.pgp.locked')}
          </p>
          {copied && (
            <p role="status" className="text-secondary text-text-2">
              {t('settings.pgp.copied')}
            </p>
          )}
          <div className="flex flex-wrap gap-2">
            <Button
              variant="secondary"
              onClick={() => {
                void navigator.clipboard.writeText(own.publicKey).then(() => setCopied(true));
              }}
            >
              <Copy size={18} strokeWidth={1.8} aria-hidden="true" />
              {t('settings.pgp.copyPublic')}
            </Button>
            <Button variant="secondary" onClick={() => download('public-key.asc', own.publicKey)}>
              <Download size={18} strokeWidth={1.8} aria-hidden="true" />
              {t('settings.pgp.downloadPublic')}
            </Button>
            <Button
              variant="secondary"
              onClick={() => {
                if (ring.privateArmored) download('private-key.asc', ring.privateArmored);
                else setFlow('download');
              }}
            >
              <Download size={18} strokeWidth={1.8} aria-hidden="true" />
              {t('settings.pgp.downloadPrivate')}
            </Button>
            {ring.isUnlocked && (
              <Button variant="secondary" onClick={lockAll}>
                <Lock size={18} strokeWidth={1.8} aria-hidden="true" />
                {t('settings.pgp.lock')}
              </Button>
            )}
            <Button variant="ghost" onClick={() => setFlow('remove')}>
              <Trash2 size={18} strokeWidth={1.8} aria-hidden="true" />
              {t('settings.pgp.remove')}
            </Button>
          </div>
        </div>
      ) : (
        <div className="flex flex-col gap-3">
          <p className="text-base text-text-2">{t('settings.pgp.noKey')}</p>
          <div className="flex flex-wrap gap-2">
            <Button onClick={() => setFlow('create')}>
              <KeyRound size={18} strokeWidth={1.8} aria-hidden="true" />
              {t('settings.pgp.create')}
            </Button>
            <Button variant="secondary" onClick={() => setFlow('import')}>
              {t('settings.pgp.import')}
            </Button>
          </div>
        </div>
      )}

      <div className="flex flex-col gap-3">
        <h3 className="text-base font-semibold text-ink">{t('settings.pgp.contactsTitle')}</h3>
        <p className="text-secondary text-muted">{t('settings.pgp.contactsText')}</p>
        {ring.publicKeys.length === 0 ? (
          <p className="text-secondary text-muted">{t('settings.pgp.noContactKeys')}</p>
        ) : (
          <ul className="divide-y divide-subtle">
            {ring.publicKeys.map((k) => (
              <li key={k.fingerprint} className="flex items-center justify-between gap-3 py-2">
                <span className="min-w-0">
                  <span className="block truncate text-base text-ink">
                    {k.name || k.addresses[0]}{' '}
                    <span className="text-muted">{k.addresses.join(', ')}</span>
                  </span>
                  <span className="block font-mono text-meta break-all text-muted">
                    {formatFingerprint(k.fingerprint)}
                  </span>
                </span>
                <IconButton
                  aria-label={t('settings.pgp.removeContactKey', {
                    name: k.name || k.addresses[0],
                  })}
                  onClick={() => void ring.removePublic(k.fingerprint)}
                >
                  <Trash2 size={18} strokeWidth={1.8} aria-hidden="true" />
                </IconButton>
              </li>
            ))}
          </ul>
        )}
        <div>
          <Button variant="secondary" onClick={() => setFlow('addPublic')}>
            <Plus size={18} strokeWidth={1.8} aria-hidden="true" />
            {t('settings.pgp.addContactKey')}
          </Button>
        </div>
      </div>

      {flow === 'download' && <DownloadDialog ring={ring} onClose={() => setFlow(null)} />}
      {flow === 'create' && <CreateDialog ring={ring} onClose={() => setFlow(null)} />}
      {flow === 'import' && <ImportDialog ring={ring} onClose={() => setFlow(null)} />}
      {flow === 'addPublic' && <AddPublicDialog ring={ring} onClose={() => setFlow(null)} />}
      {flow === 'remove' && (
        <Dialog
          open
          onClose={() => setFlow(null)}
          title={t('settings.pgp.removeTitle')}
          closeLabel={t('common.close')}
        >
          <div className="flex flex-col gap-4">
            <p className="text-base text-text-2">{t('settings.pgp.removeText')}</p>
            <div className="flex justify-end gap-2">
              <Button variant="ghost" onClick={() => setFlow(null)}>
                {t('common.cancel')}
              </Button>
              <Button
                variant="primary"
                onClick={() => void ring.removeOwn().then(() => setFlow(null))}
              >
                {t('settings.pgp.removeConfirm')}
              </Button>
            </div>
          </div>
        </Dialog>
      )}
    </div>
  );
}
