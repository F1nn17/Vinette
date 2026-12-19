import { Lock } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { apiGet } from '@/shared/api/client';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, TextField } from '@/shared/ui';
import type { components } from '@/shared/api/schema';
import { mimeContent, textToHtml, type DecryptedFile } from '@/features/pgp/mime-text';
import { DecryptedFiles } from '@/features/pgp/PgpNotice';
import { decryptEnveloped } from './cms';
import { SmimeError } from './errors';
import { unlockedIdentityOf, unlockSmime, useSmime } from './identity';

type Message = components['schemas']['MessageDetailDto'];
type Payload = components['schemas']['PgpPayloadDto'];

const fromBase64 = (text: string) => Uint8Array.from(atob(text), (c) => c.charCodeAt(0));

/**
 * An encrypted S/MIME message in the reader (VIN-270): the server hands the encrypted part over (it holds no key) and the certificate of the reader, kept in this
 * browser, opens it. The text opened here goes into the same sandboxed frame as any mail, but only as text that is escaped first.
 */
export function SmimeEnvelopeNotice({
  message,
  onOpened,
}: {
  message: Message;
  /** The text to show in place of the body (already safe to put in the frame). */
  onOpened: (html: string | null) => void;
}) {
  const { t } = useTranslation();
  const ring = useSmime();
  const [password, setPassword] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [opened, setOpened] = useState(false);
  const [files, setFiles] = useState<DecryptedFile[]>([]);

  async function run(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const payload = await apiGet<Payload>(
        `/api/v1/messages/${encodeURIComponent(message.id)}/pgp`,
      );
      const identity =
        unlockedIdentityOf(ring.address) ?? (await unlockSmime(ring.address, password));
      const content = mimeContent(await decryptEnveloped(fromBase64(payload.armored), identity));
      onOpened(textToHtml(content.text));
      setFiles(content.files);
      setOpened(true);
      setPassword('');
    } catch (e) {
      setError(
        e instanceof SmimeError
          ? t(
              `reader.smimeOpen.${e.kind === 'notForYou' ? 'notForYou' : e.kind === 'badPassword' ? 'badPassword' : 'cannotDecrypt'}`,
            )
          : describeApiError(e, t),
      );
    } finally {
      setBusy(false);
    }
  }

  if (opened) {
    return (
      <section
        aria-label={t('reader.smimeOpen.title')}
        className="flex flex-col gap-2 rounded-md bg-bg px-4 py-3"
      >
        <p className="flex items-center gap-2 text-secondary text-text-2">
          <Lock size={18} strokeWidth={1.8} aria-hidden className="shrink-0 text-muted" />
          {t('reader.smimeOpen.shownText')}
        </p>
        {files.length > 0 && <DecryptedFiles files={files} />}
      </section>
    );
  }
  const needPassword = !ring.isUnlocked;
  return (
    <section
      aria-label={t('reader.smimeOpen.title')}
      className="flex flex-col gap-3 rounded-md bg-bg px-4 py-3"
    >
      <p className="flex items-center gap-2 text-secondary text-text-2">
        <Lock size={18} strokeWidth={1.8} aria-hidden className="shrink-0 text-muted" />
        {t('reader.smimeOpen.title')}
      </p>
      <p className="text-secondary text-muted">{t('reader.pgp.searchNote')}</p>
      {!ring.loading && !ring.own ? (
        <p className="text-secondary text-text-2">
          <Link to="/settings" className="text-accent underline">
            {t('reader.smimeOpen.noCert')}
          </Link>
        </p>
      ) : (
        <form onSubmit={(e) => void run(e)} noValidate className="flex flex-wrap items-end gap-3">
          {needPassword && (
            <TextField
              label={t('reader.smimeOpen.password')}
              type="password"
              autoComplete="off"
              value={password}
              onChange={(e) => setPassword(e.target.value)}
            />
          )}
          <Button
            type="submit"
            disabled={busy || ring.loading || (needPassword && !password)}
            aria-busy={busy}
          >
            {busy ? t('reader.pgp.decrypting') : t('reader.smimeOpen.unlock')}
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
