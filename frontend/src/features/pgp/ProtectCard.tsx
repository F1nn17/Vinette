import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { TextField } from '@/shared/ui';
import { FindKeys } from './FindKeys';
import type { Keyring } from './keyring';
import type { Protection } from './protect';

/** "Message protection" of the editor's right column: encrypt and sign with keys kept in this browser (VIN-226). */
export function ProtectCard({
  ring,
  value,
  onChange,
  missing,
  passphrase,
  onPassphrase,
  error,
}: {
  ring: Keyring;
  value: Protection;
  onChange: (next: Protection) => void;
  /** Recipients with no public key. */
  missing: string[];
  passphrase: string;
  onPassphrase: (value: string) => void;
  error: string | null;
}) {
  const { t } = useTranslation();
  if (ring.loading) return null;
  if (!ring.own) {
    return (
      <section
        aria-label={t('compose.pgp.group')}
        className="flex flex-col gap-2 rounded-xl border border-line bg-surface p-5"
      >
        <h2 className="text-secondary font-semibold text-ink">{t('compose.pgp.group')}</h2>
        <p className="text-secondary text-muted">
          <Link to="/settings" className="text-accent underline">
            {t('compose.pgp.noOwnKey')}
          </Link>
        </p>
      </section>
    );
  }
  const on = value.encrypt || value.sign;
  return (
    <section
      aria-label={t('compose.pgp.group')}
      className="flex flex-col gap-3 rounded-xl border border-line bg-surface p-5"
    >
      <h2 className="text-secondary font-semibold text-ink">{t('compose.pgp.group')}</h2>
      <label className="flex min-h-10 cursor-pointer items-center gap-3 text-base text-text-2">
        <input
          type="checkbox"
          checked={value.encrypt}
          onChange={(e) => onChange({ ...value, encrypt: e.target.checked })}
          className="size-[18px] shrink-0 cursor-pointer accent-accent"
        />
        {t('compose.pgp.encrypt')}
      </label>
      <label className="flex min-h-10 cursor-pointer items-center gap-3 text-base text-text-2">
        <input
          type="checkbox"
          checked={value.sign}
          onChange={(e) => onChange({ ...value, sign: e.target.checked })}
          className="size-[18px] shrink-0 cursor-pointer accent-accent"
        />
        {t('compose.pgp.sign')}
      </label>
      {on && (
        <label className="flex min-h-10 cursor-pointer items-center gap-3 text-base text-text-2">
          <input
            type="checkbox"
            checked={value.inline === true}
            onChange={(e) => onChange({ ...value, inline: e.target.checked })}
            className="size-[18px] shrink-0 cursor-pointer accent-accent"
          />
          {t('compose.pgp.inline')}
        </label>
      )}
      {value.encrypt && missing.length > 0 && (
        <p role="alert" className="text-secondary text-warning">
          {t('compose.pgp.missingKeys', { addresses: missing.join(', ') })}
        </p>
      )}
      {value.encrypt && missing.length > 0 && <FindKeys ring={ring} addresses={missing} />}
      {on && !ring.isUnlocked && (
        <TextField
          label={t('compose.pgp.passphrase')}
          type="password"
          autoComplete="off"
          value={passphrase}
          onChange={(e) => onPassphrase(e.target.value)}
        />
      )}
      {on && (
        <p className="text-meta text-muted">
          {t(value.inline ? 'compose.pgp.subjectNote' : 'compose.pgp.mimeNote')}
        </p>
      )}
      {value.encrypt && <p className="text-meta text-muted">{t('compose.pgp.draftNote')}</p>}
      {error && (
        <p role="alert" className="text-secondary text-warning">
          {error}
        </p>
      )}
    </section>
  );
}
