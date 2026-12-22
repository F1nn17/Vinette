import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { TextField } from '@/shared/ui';
import type { SmimeRing } from '@/features/smime/identity';
import { FindKeys } from './FindKeys';
import type { Keyring } from './keyring';
import type { Protection } from './protect';

/** "Message protection" of the editor's right column: encrypt and sign with keys kept in this browser (VIN-226). */
// eslint-disable-next-line complexity -- 31 when the limit of 25 was introduced (VIN-316).
export function ProtectCard({
  ring,
  smime,
  value,
  onChange,
  missing,
  passphrase,
  onPassphrase,
  error,
}: {
  ring: Keyring;
  /** The S/MIME certificate of the user, if there is one: a message can be signed with it instead of the key (VIN-270). */
  smime: SmimeRing;
  value: Protection;
  onChange: (next: Protection) => void;
  /** Recipients with no public key. */
  missing: string[];
  passphrase: string;
  onPassphrase: (value: string) => void;
  error: string | null;
}) {
  const { t } = useTranslation();
  if (ring.loading || smime.loading) return null;
  const hasSmime = !!smime.own;
  if (!ring.own && hasSmime) {
    // Only a certificate: the one thing it does here is sign.
    const signing = value.sign && value.smime === true;
    return (
      <section
        aria-label={t('compose.pgp.group')}
        className="flex flex-col gap-3 rounded-xl border border-line bg-surface p-5"
      >
        <h2 className="text-secondary font-semibold text-ink">{t('compose.pgp.group')}</h2>
        <label className="flex min-h-10 cursor-pointer items-center gap-3 text-base text-text-2">
          <input
            type="checkbox"
            checked={signing}
            onChange={(e) =>
              onChange({
                ...value,
                encrypt: false,
                sign: e.target.checked,
                smime: e.target.checked,
              })
            }
            className="size-[18px] shrink-0 cursor-pointer accent-accent"
          />
          {t('compose.pgp.signSmime')}
        </label>
        {signing && (
          <>
            {!smime.isUnlocked && (
              <TextField
                label={t('compose.pgp.smimePassword')}
                type="password"
                autoComplete="off"
                value={passphrase}
                onChange={(e) => onPassphrase(e.target.value)}
              />
            )}
            <p className="text-meta text-muted">{t('compose.pgp.signSmimeNote')}</p>
          </>
        )}
        {error && (
          <p role="alert" className="text-secondary text-warning">
            {error}
          </p>
        )}
      </section>
    );
  }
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
  const bySmime = value.smime === true && value.sign && !value.encrypt;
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
          onChange={(e) =>
            onChange({
              ...value,
              encrypt: e.target.checked,
              ...(value.smime ? { smime: false } : {}),
            })
          }
          className="size-[18px] shrink-0 cursor-pointer accent-accent"
        />
        {t('compose.pgp.encrypt')}
      </label>
      <label className="flex min-h-10 cursor-pointer items-center gap-3 text-base text-text-2">
        <input
          type="checkbox"
          checked={value.sign}
          onChange={(e) =>
            onChange({
              ...value,
              sign: e.target.checked,
              ...(value.smime && !e.target.checked ? { smime: false } : {}),
            })
          }
          className="size-[18px] shrink-0 cursor-pointer accent-accent"
        />
        {t('compose.pgp.sign')}
      </label>
      {hasSmime && value.sign && !value.encrypt && (
        <label className="flex min-h-10 cursor-pointer items-center gap-3 text-base text-text-2">
          <input
            type="checkbox"
            checked={bySmime}
            onChange={(e) => onChange({ ...value, smime: e.target.checked, inline: false })}
            className="size-[18px] shrink-0 cursor-pointer accent-accent"
          />
          {t('compose.pgp.signSmime')}
        </label>
      )}
      {on && !bySmime && (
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
      {on && !(bySmime ? smime.isUnlocked : ring.isUnlocked) && (
        <TextField
          label={t(bySmime ? 'compose.pgp.smimePassword' : 'compose.pgp.passphrase')}
          type="password"
          autoComplete="off"
          value={passphrase}
          onChange={(e) => onPassphrase(e.target.value)}
        />
      )}
      {on && (
        <p className="text-meta text-muted">
          {bySmime
            ? t('compose.pgp.signSmimeNote')
            : t(value.inline ? 'compose.pgp.subjectNote' : 'compose.pgp.mimeNote')}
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
