import { Download, Lock, ShieldCheck, ShieldAlert } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { apiGet } from '@/shared/api/client';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, TextField } from '@/shared/ui';
import type { components } from '@/shared/api/schema';
import {
  decryptMessage,
  PgpError,
  verifyCleartext,
  verifyDetached,
  type SignatureOutcome,
} from './crypto';
import { unlockOwn, unlockedKeyOf, useKeyring } from './keyring';
import { mimeContent, textToHtml, type DecryptedFile } from './mime-text';
import { formatBytes } from '@/shared/lib/format-bytes';

type Message = components['schemas']['MessageDetailDto'];
type Payload = components['schemas']['PgpPayloadDto'];

/** What the reader is told about the signature of a message (not the key behind it: that is the reader's own to trust). */
function SignatureLine({ outcome, name }: { outcome: SignatureOutcome; name: string }) {
  const { t } = useTranslation();
  const good = outcome === 'good';
  const Icon = good ? ShieldCheck : ShieldAlert;
  return (
    <p
      role="status"
      className={`flex items-start gap-2 text-secondary ${good ? 'text-text-2' : 'text-warning'}`}
    >
      <Icon size={18} strokeWidth={1.8} aria-hidden className="mt-0.5 shrink-0" />
      <span>{t(`reader.pgp.${outcome}`, { name })}</span>
    </p>
  );
}

/** Hands a decrypted file to the browser as a download. Always an anonymous download (never opened as a page, whatever the file says it is), with a name that was cleaned. */
function saveFile(file: DecryptedFile) {
  const url = URL.createObjectURL(
    new Blob([file.bytes as BlobPart], { type: 'application/octet-stream' }),
  );
  const link = document.createElement('a');
  link.href = url;
  link.download = file.fileName;
  link.rel = 'noopener';
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}

/** The files that came out of an encrypted message (VIN-265): listed by name and size, saved on request. */
export function DecryptedFiles({ files }: { files: DecryptedFile[] }) {
  const { t, i18n } = useTranslation();
  return (
    <div className="flex flex-col gap-1.5">
      <p className="text-secondary font-semibold text-ink">{t('reader.pgp.files')}</p>
      <ul className="flex flex-col gap-1">
        {files.map((file, i) => (
          <li key={`${i}-${file.fileName}`}>
            <button
              type="button"
              onClick={() => saveFile(file)}
              className="inline-flex min-h-10 max-w-full items-center gap-2 rounded-sm px-2 text-base text-accent hover:bg-surface max-md:min-h-11"
            >
              <Download size={18} strokeWidth={1.8} aria-hidden className="shrink-0" />
              <span className="min-w-0 truncate underline">{file.fileName}</span>
              <span className="shrink-0 text-meta text-muted">
                {formatBytes(file.bytes.length, i18n.language)}
              </span>
            </button>
          </li>
        ))}
      </ul>
    </div>
  );
}

/**
 * An OpenPGP message in the reader (VIN-226): the server hands the armored part over and the key of the reader (kept in this browser) opens it. The text opened here goes
 * into the same sandboxed frame as any mail, but only as text that is escaped first. A signed message is checked against the sender's public key from "Settings".
 */
export function PgpNotice({
  message,
  onOpened,
}: {
  message: Message;
  /** The text to show in place of the body (already safe to put in the frame), or null to show the body again. */
  onOpened: (html: string | null) => void;
}) {
  const { t } = useTranslation();
  const ring = useKeyring();
  const kind = message.pgp === 'encrypted' ? 'encrypted' : 'signed';
  const [passphrase, setPassphrase] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [outcome, setOutcome] = useState<SignatureOutcome | null>(null);
  const [opened, setOpened] = useState(false);
  const [files, setFiles] = useState<DecryptedFile[]>([]);
  const [wasMime, setWasMime] = useState(false);
  const sender = message.from?.address.toLowerCase() ?? '';
  const senderKeys = ring.keysFor(sender).map((k) => k.armored);
  const name = message.from?.name || sender;
  const needKey = kind === 'encrypted' && !ring.loading && !ring.own;

  async function run(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const payload = await apiGet<Payload>(
        `/api/v1/messages/${encodeURIComponent(message.id)}/pgp`,
      );
      if (payload.kind === 'encrypted') {
        const key = unlockedKeyOf(ring.address) ?? (await unlockOwn(ring.address, passphrase));
        const result = await decryptMessage(payload.armored, key, senderKeys);
        if (payload.mime) {
          const content = mimeContent(result.bytes ?? new TextEncoder().encode(result.text));
          onOpened(textToHtml(content.text));
          setFiles(content.files);
        } else {
          onOpened(textToHtml(result.text));
        }
        setWasMime(payload.mime);
        setOutcome(result.signature);
      } else if (payload.signedText !== null && payload.signedText !== undefined) {
        // PGP/MIME: the signed part is shown as the server already shows it; only the signature is judged.
        setOutcome(await verifyDetached(payload.signedText, payload.armored, senderKeys));
      } else {
        const result = await verifyCleartext(payload.armored, senderKeys);
        onOpened(textToHtml(result.text));
        setOutcome(result.signature);
      }
      setOpened(true);
      setPassphrase('');
    } catch (e) {
      setError(
        e instanceof PgpError
          ? t(`reader.pgp.${e.kind === 'noKey' ? 'noKey' : e.kind}`)
          : describeApiError(e, t),
      );
    } finally {
      setBusy(false);
    }
  }

  if (opened && outcome) {
    return (
      <section
        aria-label={t('reader.pgp.encrypted')}
        className="flex flex-col gap-2 rounded-md bg-bg px-4 py-3"
      >
        {kind === 'encrypted' && (
          <p className="flex items-center gap-2 text-secondary text-text-2">
            <Lock size={18} strokeWidth={1.8} aria-hidden className="shrink-0 text-muted" />
            {t('reader.pgp.shownText')}
          </p>
        )}
        <SignatureLine outcome={outcome} name={name} />
        {files.length > 0 && <DecryptedFiles files={files} />}
        {kind === 'encrypted' && !wasMime && message.attachments.length > 0 && (
          <p className="text-secondary text-muted">{t('reader.pgp.attachmentsNote')}</p>
        )}
      </section>
    );
  }

  const needPassphrase = kind === 'encrypted' && !ring.isUnlocked;
  return (
    <section
      aria-label={t(`reader.pgp.${kind}`)}
      className="flex flex-col gap-3 rounded-md bg-bg px-4 py-3"
    >
      <p className="flex items-center gap-2 text-secondary text-text-2">
        <Lock size={18} strokeWidth={1.8} aria-hidden className="shrink-0 text-muted" />
        {t(`reader.pgp.${kind}`)}
      </p>
      {kind === 'encrypted' && (
        <p className="text-secondary text-muted">{t('reader.pgp.searchNote')}</p>
      )}
      {needKey ? (
        <p className="text-secondary text-text-2">
          <Link to="/settings" className="text-accent underline">
            {t('reader.pgp.noKey')}
          </Link>
        </p>
      ) : (
        <form onSubmit={(e) => void run(e)} noValidate className="flex flex-wrap items-end gap-3">
          {needPassphrase && (
            <TextField
              label={t('reader.pgp.passphrase')}
              type="password"
              autoComplete="off"
              value={passphrase}
              onChange={(e) => setPassphrase(e.target.value)}
            />
          )}
          <Button
            type="submit"
            disabled={busy || ring.loading || (needPassphrase && !passphrase)}
            aria-busy={busy}
          >
            {busy
              ? t('reader.pgp.decrypting')
              : t(kind === 'encrypted' ? 'reader.pgp.unlock' : 'reader.pgp.verify')}
          </Button>
        </form>
      )}
      {error && (
        <p role="alert" className="text-secondary text-warning">
          {error}
        </p>
      )}
    </section>
  );
}

/** The result of the check of an S/MIME signature, done on the server with certificates the administrator trusts (VIN-227). */
export function SmimeNotice({ message }: { message: Message }) {
  const { t } = useTranslation();
  const check = message.signature;
  if (!check) return null;
  const signer =
    [check.signerName, check.signerAddress].filter(Boolean).join(' ') || t('reader.smime.unnamed');
  const good = check.status === 'valid' && check.addressMatches;
  const key =
    check.status === 'valid'
      ? check.addressMatches
        ? 'valid'
        : 'validOther'
      : check.status === 'untrusted'
        ? 'untrusted'
        : 'invalid';
  const Icon = good ? ShieldCheck : ShieldAlert;
  return (
    <p
      role="status"
      className={`flex items-start gap-2 rounded-md bg-bg px-4 py-3 text-secondary ${good ? 'text-text-2' : 'text-warning'}`}
    >
      <Icon size={18} strokeWidth={1.8} aria-hidden className="mt-0.5 shrink-0" />
      <span>{t(`reader.smime.${key}`, { signer })}</span>
    </p>
  );
}
