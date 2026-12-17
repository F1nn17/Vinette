import { Plus } from 'lucide-react';
import { useSearchParams } from 'react-router';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { cn } from '@/shared/lib/cn';
import { Avatar, Button, Chip, SearchField } from '@/shared/ui';
import { useContacts } from './api';
import { ContactForm } from './ContactForm';

/**
 * The address book (DESIGN.md, «Контакты»): a list with search and groups on the left, the card (made or changed) on the right; on a narrow screen
 * one of them at a time. What is open is in the address (`?id=` or `?new=1`), so a card can be linked to and the back button closes it.
 */
export function ContactsScreen() {
  const { t } = useTranslation();
  const [params, setParams] = useSearchParams();
  const q = params.get('q') ?? '';
  const group = params.get('group') ?? '';
  const id = params.get('id');
  const creating = params.get('new') === '1';
  const contacts = useContacts(q.trim(), group);

  const update = (patch: Record<string, string | null>, replace = true) =>
    setParams(
      (old) => {
        const next = new URLSearchParams(old);
        for (const [k, v] of Object.entries(patch)) {
          if (v) next.set(k, v);
          else next.delete(k);
        }
        return next;
      },
      { replace },
    );

  const items = contacts.data?.items ?? [];
  const selected = id ? (items.find((c) => c.id === id) ?? null) : null;
  const open = creating || selected !== null;
  const close = () => update({ id: null, new: null }, false);

  return (
    <div className="grid min-w-0 items-start gap-5 lg:grid-cols-[320px_minmax(0,1fr)]">
      <section
        aria-label={t('contacts.list')}
        className={cn(
          'flex flex-col gap-3 rounded-lg border border-line bg-surface p-4',
          open && 'max-lg:hidden',
        )}
      >
        <Button
          fullWidth
          icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
          onClick={() => update({ new: '1', id: null }, false)}
        >
          {t('contacts.add')}
        </Button>
        <SearchField
          aria-label={t('contacts.search')}
          placeholder={t('contacts.search')}
          value={q}
          onChange={(e) => update({ q: e.target.value })}
        />
        {(contacts.data?.groups.length ?? 0) > 0 && (
          <div role="group" aria-label={t('contacts.groupFilter')} className="flex flex-wrap gap-2">
            <Chip pressed={group === ''} onClick={() => update({ group: null })}>
              {t('contacts.allGroups')}
            </Chip>
            {contacts.data?.groups.map((g) => (
              <Chip key={g} pressed={group === g} onClick={() => update({ group: g })}>
                {g}
              </Chip>
            ))}
          </div>
        )}
        {contacts.isPending && (
          <p role="status" className="text-muted">
            {t('common.loading')}
          </p>
        )}
        {contacts.isError && (
          <div role="alert" className="text-secondary text-text-2">
            <p>{describeApiError(contacts.error, t)}</p>
            <Button variant="ghost" size="sm" onClick={() => void contacts.refetch()}>
              {t('common.retry')}
            </Button>
          </div>
        )}
        {contacts.isSuccess && items.length === 0 && (
          <p className="text-secondary text-muted">
            {q || group ? t('contacts.nothingFound') : t('contacts.empty')}
          </p>
        )}
        {items.length > 0 && (
          <ul aria-label={t('contacts.list')} className="flex flex-col divide-y divide-subtle">
            {items.map((c) => (
              <li key={c.id}>
                <button
                  type="button"
                  aria-current={c.id === id ? 'true' : undefined}
                  onClick={() => update({ id: c.id, new: null }, false)}
                  className={cn(
                    'flex min-h-14 w-full items-center gap-3 rounded-sm px-2 py-2 text-left hover:bg-bg max-md:min-h-14',
                    c.id === id && 'bg-accent-soft',
                  )}
                >
                  <Avatar name={c.name} size={36} />
                  <span className="flex min-w-0 flex-col">
                    <span className="truncate text-base font-medium text-ink">{c.name}</span>
                    {(c.emails[0] ?? null) && (
                      <span className="truncate text-secondary text-muted">
                        {c.emails[0]?.value}
                      </span>
                    )}
                  </span>
                </button>
              </li>
            ))}
          </ul>
        )}
        {(contacts.data?.total ?? 0) > items.length && (
          <p className="text-meta text-muted">{t('contacts.more', { count: items.length })}</p>
        )}
      </section>

      <section
        aria-label={t('contacts.card')}
        className={cn(
          'rounded-lg border border-line bg-surface p-5 max-md:p-4',
          !open && 'max-lg:hidden',
        )}
      >
        {open ? (
          <ContactForm
            key={creating ? 'new' : `${selected?.id}-${selected?.etag}`}
            contact={creating ? null : selected}
            onSaved={(saved) => update({ id: saved.id, new: null }, false)}
            onDeleted={close}
            onClose={close}
          />
        ) : (
          <div className="flex flex-col items-start gap-3">
            <p className="text-muted">{t('contacts.choose')}</p>
          </div>
        )}
      </section>
    </div>
  );
}
