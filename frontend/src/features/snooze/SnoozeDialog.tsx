import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { useToast } from '@/shared/toast';
import { Button, Dialog, TextField } from '@/shared/ui';
import { useRemind, useSnooze } from './api';
import {
  PRESETS,
  REMINDER_DAYS,
  parseLocal,
  presetTime,
  toLocalInput,
  type SnoozePreset,
} from './presets';

export interface SnoozeDialogProps {
  open: boolean;
  onClose: () => void;
  /** `snooze`: the messages leave until a time; `remind`: a sent message is awaited an answer to. */
  mode: 'snooze' | 'remind';
  /** The messages (all of one folder) to postpone, or the one sent message to be reminded of. */
  ids: string[];
  /** Called after it was done (the screen goes back to the list for a postponed message). */
  onDone: () => void;
}

/** The window "Snooze until…" (VIN-221): ready times and a time of one's own; or "Remind me if nobody answers" with a number of days. */
export function SnoozeDialog({ open, onClose, mode, ids, onDone }: SnoozeDialogProps) {
  const { t, i18n } = useTranslation();
  if (!open) return null;
  return (
    <Dialog
      open
      onClose={onClose}
      title={t(mode === 'snooze' ? 'snooze.title' : 'snooze.remindTitle')}
      closeLabel={t('common.close')}
    >
      {mode === 'snooze' ? (
        <SnoozeChoices ids={ids} language={i18n.language} onClose={onClose} onDone={onDone} />
      ) : (
        <RemindChoices id={ids[0] ?? ''} onClose={onClose} onDone={onDone} />
      )}
    </Dialog>
  );
}

function SnoozeChoices({
  ids,
  language,
  onClose,
  onDone,
}: {
  ids: string[];
  language: string;
  onClose: () => void;
  onDone: () => void;
}) {
  const { t } = useTranslation();
  const toast = useToast();
  const snooze = useSnooze();
  const [custom, setCustom] = useState(() => toLocalInput(presetTime('tomorrow', new Date())));
  const when = (date: Date) =>
    new Intl.DateTimeFormat(language, {
      weekday: 'short',
      hour: '2-digit',
      minute: '2-digit',
    }).format(date);
  const run = (until: Date) =>
    snooze.mutate(
      { ids, until },
      {
        onSuccess: () => {
          onClose();
          toast.show({
            message: t('snooze.done', {
              when: new Intl.DateTimeFormat(language, {
                day: 'numeric',
                month: 'long',
                hour: '2-digit',
                minute: '2-digit',
              }).format(until),
            }),
          });
          onDone();
        },
        onError: (error) => toast.show({ tone: 'error', message: describeApiError(error, t) }),
      },
    );
  const own = parseLocal(custom);
  const [now] = useState(() => new Date()); // when the window opened: the ready times and the check of the own time count from it

  return (
    <div className="flex flex-col gap-4">
      <ul className="flex flex-col gap-1">
        {PRESETS.map((preset: SnoozePreset) => {
          const date = presetTime(preset, now);
          return (
            <li key={preset}>
              <button
                type="button"
                disabled={snooze.isPending}
                onClick={() => run(date)}
                className="flex min-h-11 w-full items-center gap-3 rounded-sm px-3 text-left text-base text-text-2 hover:bg-bg focus-visible:outline-2 focus-visible:outline-accent"
              >
                <span className="flex-1">{t(`snooze.preset.${preset}`)}</span>
                <span className="text-secondary text-muted">{when(date)}</span>
              </button>
            </li>
          );
        })}
      </ul>
      <form
        className="flex flex-col gap-3 border-t border-subtle pt-3"
        onSubmit={(event) => {
          event.preventDefault();
          if (own && own.getTime() > now.getTime()) run(own);
        }}
      >
        <TextField
          label={t('snooze.custom')}
          type="datetime-local"
          value={custom}
          onChange={(event) => setCustom(event.target.value)}
          error={own && own.getTime() <= now.getTime() ? t('snooze.past') : undefined}
        />
        <div className="flex justify-end gap-2">
          <Button type="button" variant="secondary" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            type="submit"
            disabled={snooze.isPending || !own || own.getTime() <= now.getTime()}
          >
            {t('snooze.submit')}
          </Button>
        </div>
      </form>
    </div>
  );
}

function RemindChoices({
  id,
  onClose,
  onDone,
}: {
  id: string;
  onClose: () => void;
  onDone: () => void;
}) {
  const { t } = useTranslation();
  const toast = useToast();
  const remind = useRemind();
  return (
    <div className="flex flex-col gap-4">
      <p className="text-secondary text-muted">{t('snooze.remindHint')}</p>
      <ul className="flex flex-col gap-1">
        {REMINDER_DAYS.map((days) => (
          <li key={days}>
            <button
              type="button"
              disabled={remind.isPending}
              onClick={() =>
                remind.mutate(
                  { id, days },
                  {
                    onSuccess: () => {
                      onClose();
                      toast.show({ message: t('snooze.remindDone', { count: days }) });
                      onDone();
                    },
                    onError: (error) =>
                      toast.show({ tone: 'error', message: describeApiError(error, t) }),
                  },
                )
              }
              className="flex min-h-11 w-full items-center rounded-sm px-3 text-left text-base text-text-2 hover:bg-bg focus-visible:outline-2 focus-visible:outline-accent"
            >
              {t('snooze.afterDays', { count: days })}
            </button>
          </li>
        ))}
      </ul>
      <div className="flex justify-end">
        <Button type="button" variant="secondary" onClick={onClose}>
          {t('common.cancel')}
        </Button>
      </div>
    </div>
  );
}
