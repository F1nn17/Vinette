import { useState, type FormEvent, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Dialog, TextField } from '@/shared/ui';

/** "Enter your password to confirm", for a change that outlives the session (mail sent on to another address). */
export function PasswordConfirmDialog({
  title,
  body,
  hint,
  confirm,
  pending,
  error,
  onConfirm,
  onClose,
}: {
  title: string;
  body: ReactNode;
  hint?: string;
  confirm: string;
  pending: boolean;
  error: string | null;
  onConfirm: (password: string) => void;
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const [password, setPassword] = useState('');
  function submit(event: FormEvent) {
    event.preventDefault();
    if (password && !pending) onConfirm(password);
  }
  return (
    <Dialog open onClose={onClose} title={title} closeLabel={t('common.close')}>
      <form onSubmit={submit} noValidate className="flex flex-col gap-4">
        {typeof body === 'string' ? <p className="text-base text-text-2">{body}</p> : body}
        <TextField
          label={t('filters.password.label')}
          hint={hint}
          type="password"
          autoComplete="current-password"
          autoFocus
          value={password}
          onChange={(event) => setPassword(event.target.value)}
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
          <Button type="submit" disabled={!password || pending} aria-busy={pending}>
            {confirm}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
