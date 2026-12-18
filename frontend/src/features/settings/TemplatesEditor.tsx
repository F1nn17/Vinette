import { Plus } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { cn } from '@/shared/lib/cn';
import { Button, TextArea, TextField } from '@/shared/ui';
import { useReplyTemplates, useSaveReplyTemplates, type ReplyTemplate } from './templates';

/** The longest name and text the server accepts (UserSettings), so the fields stop where the server would refuse. */
const MAX_NAME = 60;
const MAX_TEXT = 5000;
/** The most ready answers a user can keep (UserSettings). */
const MAX_TEMPLATES = 30;

/** A ready answer being edited: a saved one keeps its id, a new one has none yet. */
interface Draft {
  key: string;
  id: string | null;
  name: string;
  text: string;
}

const fromSaved = (r: ReplyTemplate): Draft => ({
  key: r.id,
  id: r.id,
  name: r.name,
  text: r.text,
});

/**
 * Making, changing and deleting the ready answers (VIN-220): a name to choose by and the text that goes into a message from the "Template"
 * button of the editor. The whole list is edited here and saved at once; nothing is kept until "Save".
 */
export function TemplatesEditor() {
  const { t } = useTranslation();
  const saved = useReplyTemplates();
  // The list is copied once, when it is known: what is typed here must not be overwritten by a later reading of the settings.
  if (saved.loading) return <p className="text-muted">{t('common.loading')}</p>;
  return <Form initial={saved.list} />;
}

function Form({ initial }: { initial: ReplyTemplate[] }) {
  const { t } = useTranslation();
  const save = useSaveReplyTemplates();
  const [drafts, setDrafts] = useState<Draft[]>(() => initial.map(fromSaved));
  const [current, setCurrent] = useState<string | null>(drafts[0]?.key ?? null);
  const [counter, setCounter] = useState(0);
  const [done, setDone] = useState(false);
  const active = drafts.find((d) => d.key === current) ?? null;

  const change = (key: string, patch: Partial<Draft>) => {
    setDone(false);
    setDrafts((all) => all.map((d) => (d.key === key ? { ...d, ...patch } : d)));
  };

  const add = () => {
    const key = `new-${counter + 1}`;
    setCounter(counter + 1);
    setDone(false);
    setDrafts((all) => [...all, { key, id: null, name: '', text: '' }]);
    setCurrent(key);
  };

  const remove = (key: string) => {
    const rest = drafts.filter((d) => d.key !== key);
    setDone(false);
    setDrafts(rest);
    setCurrent(rest[0]?.key ?? null);
  };

  const nameless = drafts.some((d) => d.name.trim() === '');

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center gap-2">
        <ul aria-label={t('templates.list')} className="contents">
          {drafts.map((d) => (
            <li key={d.key}>
              <button
                type="button"
                aria-pressed={d.key === current}
                onClick={() => setCurrent(d.key)}
                className={cn(
                  'inline-flex h-9 items-center rounded-pill border px-3.5 text-secondary font-medium max-md:h-11',
                  d.key === current
                    ? 'border-accent bg-accent-soft text-accent'
                    : 'border-control bg-surface text-text-2 hover:bg-bg',
                )}
              >
                {d.name.trim() === '' ? t('templates.unnamed') : d.name}
              </button>
            </li>
          ))}
        </ul>
        <Button
          variant="secondary"
          size="sm"
          className="max-md:h-11"
          disabled={drafts.length >= MAX_TEMPLATES}
          icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
          onClick={add}
        >
          {t('templates.add')}
        </Button>
      </div>

      {drafts.length === 0 && <p className="text-secondary text-muted">{t('templates.none')}</p>}

      {active && (
        <div className="flex flex-col gap-3">
          <TextField
            label={t('templates.name')}
            value={active.name}
            maxLength={MAX_NAME}
            onChange={(e) => change(active.key, { name: e.target.value })}
          />
          <TextArea
            label={t('templates.text')}
            rows={6}
            value={active.text}
            maxLength={MAX_TEXT}
            onChange={(e) => change(active.key, { text: e.target.value })}
          />
          <div>
            <Button
              variant="ghost"
              size="sm"
              className="max-md:h-11"
              onClick={() => remove(active.key)}
            >
              {t('templates.delete')}
            </Button>
          </div>
        </div>
      )}

      {save.isError && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(save.error, t)}
        </p>
      )}
      {nameless && drafts.length > 0 && (
        <p className="text-meta text-muted">{t('templates.nameNeeded')}</p>
      )}
      {done && (
        <p role="status" className="text-secondary text-success">
          {t('templates.saved')}
        </p>
      )}

      <div className="flex justify-end gap-2">
        <Button
          disabled={save.isPending || nameless}
          onClick={() =>
            save.mutate(
              drafts.map((d) => ({ id: d.id, name: d.name, text: d.text })),
              { onSuccess: () => setDone(true) },
            )
          }
        >
          {t('templates.save')}
        </Button>
      </div>
    </div>
  );
}
