import { Lock, Plus, Trash2 } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Dialog, TextField } from '@/shared/ui';
import { SmimeError } from './errors';
import { lockSmime, useSmime, type SmimeRing } from './identity';

const MAX_FILE = 1024 * 1024; // a certificate with its chain is a few kilobytes

function errorText(error: unknown, t: (key: string) => string): string {
  return t(`settings.smime.errors.${error instanceof SmimeError ? error.kind : 'generic'}`);
}

function AddDialog({ ring, onClose }: { ring: SmimeRing; onClose: () => void }) {
  const { t } = useTranslation();
  const [file, setFile] = useState<File | null>(null);
  const [password, setPassword] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!file) return;
    setBusy(true);
    setError(null);
    try {
      if (file.size > MAX_FILE) throw new SmimeError('badFile');
      await ring.add(new Uint8Array(await file.arrayBuffer()), password);
      onClose();
    } catch (e) {
      setError(errorText(e, t));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('settings.smime.addTitle')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={(e) => void submit(e)} noValidate className="flex flex-col gap-4">
        <TextField
          label={t('settings.smime.file')}
          type="file"
          accept=".p12,.pfx,application/x-pkcs12"
          autoFocus
          onChange={(e) => setFile(e.target.files?.[0] ?? null)}
        />
        <TextField
          label={t('settings.smime.password')}
          type="password"
          autoComplete="off"
          value={password}
          onChange={(e) => setPassword(e.target.value)}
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
          <Button type="submit" disabled={busy || !file || !password} aria-busy={busy}>
            {t('settings.smime.save')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

/** The certificate for reading encrypted mail and for signing, kept in this browser only (VIN-270, ADR-0027). */
export function SmimeCard() {
  const { t, i18n } = useTranslation();
  const ring = useSmime();
  const [flow, setFlow] = useState<'add' | 'remove' | null>(null);
  const [now] = useState(() => Date.now());

  if (ring.loading)
    return <p className="text-secondary text-muted">{t('settings.smime.loading')}</p>;
  const own = ring.own;
  const expired = own ? own.notAfter < now : false;
  return (
    <div className="flex flex-col gap-3">
      {own ? (
        <>
          <h3 className="text-base font-semibold text-ink">{t('settings.smime.yourCert')}</h3>
          <p className="text-secondary text-text-2">
            {t('settings.smime.owner', {
              name: [own.name, ...own.emails].filter(Boolean).join(', '),
            })}
          </p>
          <p className={`text-secondary ${expired ? 'text-warning' : 'text-muted'}`}>
            {expired
              ? t('settings.smime.expired')
              : t('settings.smime.until', {
                  date: new Date(own.notAfter).toLocaleDateString(i18n.language),
                })}
          </p>
          <p className="text-secondary text-muted">
            {ring.isUnlocked ? t('settings.smime.unlocked') : t('settings.smime.locked')}
          </p>
          <div className="flex flex-wrap gap-2">
            {ring.isUnlocked && (
              <Button variant="secondary" onClick={lockSmime}>
                <Lock size={18} strokeWidth={1.8} aria-hidden="true" />
                {t('settings.smime.lock')}
              </Button>
            )}
            <Button variant="ghost" onClick={() => setFlow('remove')}>
              <Trash2 size={18} strokeWidth={1.8} aria-hidden="true" />
              {t('settings.smime.remove')}
            </Button>
          </div>
        </>
      ) : (
        <>
          <p className="text-base text-text-2">{t('settings.smime.none')}</p>
          <div>
            <Button variant="secondary" onClick={() => setFlow('add')}>
              <Plus size={18} strokeWidth={1.8} aria-hidden="true" />
              {t('settings.smime.add')}
            </Button>
          </div>
        </>
      )}
      {flow === 'add' && <AddDialog ring={ring} onClose={() => setFlow(null)} />}
      {flow === 'remove' && (
        <Dialog
          open
          onClose={() => setFlow(null)}
          title={t('settings.smime.removeTitle')}
          closeLabel={t('common.close')}
        >
          <div className="flex flex-col gap-4">
            <p className="text-base text-text-2">{t('settings.smime.removeText')}</p>
            <div className="flex justify-end gap-2">
              <Button variant="ghost" onClick={() => setFlow(null)}>
                {t('common.cancel')}
              </Button>
              <Button onClick={() => void ring.remove().then(() => setFlow(null))}>
                {t('settings.smime.removeConfirm')}
              </Button>
            </div>
          </div>
        </Dialog>
      )}
    </div>
  );
}
