import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Confirm } from '@/features/mailbox/Confirm';
import { Button, Checkbox, Chip, Dialog, Select, TextArea, TextField } from '@/shared/ui';
import {
  useCalendarEvent,
  useDeleteEvent,
  useSaveEvent,
  type CalendarEvent,
  type Scope,
} from './api';
import {
  bodyOf,
  emptyForm,
  formOf,
  problemOf,
  REMINDER_PRESETS,
  REPEATS,
  type EventForm,
  type RepeatChoice,
} from './event-form';

export interface EventDialogProps {
  /** The event to change; null for a new one. */
  id: string | null;
  /** For one time of a series: the time of the series it stands for (the item's `occurrence`); null for a single event and for a new one. */
  occurrence?: string | null;
  /** For a new event: when it starts. */
  start: Date;
  /** For a new event: whether it starts as a whole-day one. */
  allDay?: boolean;
  onClose: () => void;
}

/**
 * The window of an event (DESIGN.md, «Календарь»): made new or changed. The event is read afresh when it is opened (it has more than the grid shows),
 * and its version goes back with the change, so that one made meanwhile is reported, not overwritten. A time of a series is read twice, as the series and
 * as that one time, and the window asks how far the change reaches: this time, this and the following, or all (VIN-262).
 */
export function EventDialog({ id, occurrence = null, start, allDay, onClose }: EventDialogProps) {
  const { t } = useTranslation();
  const event = useCalendarEvent(id);
  const view = useCalendarEvent(occurrence ? id : null, occurrence);
  const pending = event.isPending || (occurrence !== null && view.isPending);
  const error = event.error ?? view.error;
  return (
    <Dialog
      open
      onClose={onClose}
      title={id === null ? t('calendar.event.newTitle') : t('calendar.event.editTitle')}
      closeLabel={t('common.close')}
      className="max-w-[560px]"
    >
      {id !== null && pending && !error && (
        <p role="status" className="py-6 text-center text-muted">
          {t('calendar.event.loading')}
        </p>
      )}
      {id !== null && error && (
        <p role="alert" className="py-4 text-secondary text-warning">
          {describeApiError(error, t)}
        </p>
      )}
      {id === null && (
        <EventFormBody event={null} start={start} allDay={allDay} onClose={onClose} />
      )}
      {event.data && (!occurrence || view.data) && (
        <EventFormBody
          event={event.data}
          view={occurrence ? (view.data ?? null) : null}
          occurrence={occurrence}
          start={start}
          onClose={onClose}
        />
      )}
    </Dialog>
  );
}

/** The dates and times of a form, which are what differs between a time of a series and the series itself. */
const datesOf = ({ allDay, startDate, startTime, endDate, endTime }: EventForm) => ({
  allDay,
  startDate,
  startTime,
  endDate,
  endTime,
});

function EventFormBody({
  event,
  view = null,
  occurrence = null,
  start,
  allDay,
  onClose,
}: {
  event: CalendarEvent | null;
  /** The event at one time of its series, when it was opened at one. */
  view?: CalendarEvent | null;
  occurrence?: string | null;
  start: Date;
  allDay?: boolean;
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const save = useSaveEvent();
  const remove = useDeleteEvent();
  const [form, setForm] = useState<EventForm>(() =>
    view ? formOf(view) : event ? formOf(event) : emptyForm(start, allDay),
  );
  // How far a change or a deletion reaches; a series opened at one of its times starts with that one time.
  const [scope, setScope] = useState<Scope>(view ? 'this' : 'all');
  const [asking, setAsking] = useState(false);
  const [tried, setTried] = useState(false);

  const problem = problemOf(form);
  const set = (patch: Partial<EventForm>) => setForm((old) => ({ ...old, ...patch }));
  const failure = save.error ?? remove.error;
  const busy = save.isPending || remove.isPending;

  const chooseScope = (next: Scope) => {
    if (next === scope || !event || !view) return;
    // The times are those of the series for "all" and those of the time that was opened for the others; the rest of the form stays as typed.
    setScope(next);
    set(datesOf(formOf(next === 'all' ? event : view)));
  };

  const submit = () => {
    setTried(true);
    const body = bodyOf(
      form,
      event?.eTag ?? null,
      view && occurrence ? { scope, occurrence } : undefined,
    );
    if (!body) return;
    save.mutate({ id: event?.id ?? null, body }, { onSuccess: onClose });
  };

  const problemText = (kinds: string[]) =>
    tried || problem === 'order'
      ? problem && kinds.includes(problem)
        ? t(`calendar.event.problem${problem[0]!.toUpperCase()}${problem.slice(1)}`)
        : undefined
      : undefined;

  const repeatLabels: Record<RepeatChoice, string> = {
    none: t('calendar.event.repeatNone'),
    daily: t('calendar.event.repeatDaily'),
    weekly: t('calendar.event.repeatWeekly'),
    monthly: t('calendar.event.repeatMonthly'),
    yearly: t('calendar.event.repeatYearly'),
    custom: t('calendar.event.repeatCustom'),
  };
  const repeats = form.repeat === 'custom' ? [...REPEATS, 'custom' as const] : REPEATS;
  const reminderChoices = [
    'none',
    ...REMINDER_PRESETS.map(String),
    ...(form.reminder !== 'none' &&
    form.reminder !== 'keep' &&
    !REMINDER_PRESETS.some((m) => String(m) === form.reminder)
      ? [form.reminder]
      : []),
    ...(form.reminder === 'keep' ? ['keep'] : []),
  ];
  const reminderLabel = (choice: string) =>
    choice === 'none'
      ? t('calendar.event.reminderNone')
      : choice === 'keep'
        ? t('calendar.event.reminderKeep')
        : REMINDER_PRESETS.some((m) => String(m) === choice)
          ? t(`calendar.event.reminderAt.${choice}`)
          : t('calendar.event.reminderOther', { minutes: choice });
  const scopeLabels: Record<Scope, string> = {
    this: t('calendar.event.scopeThis'),
    following: t('calendar.event.scopeFollowing'),
    all: t('calendar.event.scopeAll'),
  };
  const deleteText =
    scope === 'this'
      ? t('calendar.event.confirmThis', { title: event?.title })
      : scope === 'following'
        ? t('calendar.event.confirmFollowing', { title: event?.title })
        : event && event.repeat !== 'none'
          ? t('calendar.event.confirmAll', { title: event.title })
          : t('calendar.event.confirmText', { title: event?.title });

  return (
    <form
      noValidate
      className="flex flex-col gap-4"
      onSubmit={(e) => {
        e.preventDefault();
        submit();
      }}
    >
      {event?.organizer && (
        <p className="text-secondary text-muted">
          {t('calendar.event.organizer', { name: event.organizer })}
        </p>
      )}
      {view && (
        <div
          role="group"
          aria-label={t('calendar.event.scope')}
          className="flex flex-wrap items-center gap-1.5"
        >
          {(['this', 'following', 'all'] as const).map((choice) => (
            <Chip key={choice} pressed={scope === choice} onClick={() => chooseScope(choice)}>
              {scopeLabels[choice]}
            </Chip>
          ))}
        </div>
      )}
      <TextField
        label={t('calendar.event.title')}
        value={form.title}
        maxLength={500}
        error={problemText(['title'])}
        onChange={(e) => set({ title: e.target.value })}
      />
      <Checkbox
        label={t('calendar.event.allDay')}
        checked={form.allDay}
        onChange={(e) => set({ allDay: e.target.checked })}
      />
      <div className="grid grid-cols-2 gap-3 max-md:grid-cols-1">
        <TextField
          type="date"
          label={t('calendar.event.startDate')}
          value={form.startDate}
          error={problemText(['start'])}
          onChange={(e) => set({ startDate: e.target.value })}
        />
        {!form.allDay && (
          <TextField
            type="time"
            label={t('calendar.event.startTime')}
            value={form.startTime}
            onChange={(e) => set({ startTime: e.target.value })}
          />
        )}
        <TextField
          type="date"
          label={t('calendar.event.endDate')}
          value={form.endDate}
          error={problemText(['end', 'order'])}
          onChange={(e) => set({ endDate: e.target.value })}
        />
        {!form.allDay && (
          <TextField
            type="time"
            label={t('calendar.event.endTime')}
            value={form.endTime}
            onChange={(e) => set({ endTime: e.target.value })}
          />
        )}
      </div>
      <TextField
        label={t('calendar.event.location')}
        value={form.location}
        maxLength={500}
        onChange={(e) => set({ location: e.target.value })}
      />
      <TextArea
        label={t('calendar.event.description')}
        rows={4}
        value={form.description}
        maxLength={20000}
        onChange={(e) => set({ description: e.target.value })}
      />
      {scope !== 'this' && (
        <Select
          label={t('calendar.event.repeat')}
          value={form.repeat}
          onChange={(e) => set({ repeat: e.target.value as RepeatChoice })}
        >
          {repeats.map((r) => (
            <option key={r} value={r}>
              {repeatLabels[r]}
            </option>
          ))}
        </Select>
      )}
      <Select
        label={t('calendar.event.reminder')}
        value={form.reminder}
        onChange={(e) => set({ reminder: e.target.value })}
      >
        {reminderChoices.map((choice) => (
          <option key={choice} value={choice}>
            {reminderLabel(choice)}
          </option>
        ))}
      </Select>
      <p className="-mt-2 text-secondary text-muted">{t('calendar.event.reminderHint')}</p>
      {event && event.repeat !== 'none' && !view && (
        <p className="text-secondary text-muted">{t('calendar.event.seriesNote')}</p>
      )}
      {failure && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(failure, t)}
        </p>
      )}
      <div className="flex flex-wrap items-center gap-2">
        {event && (
          <Button variant="ghost" disabled={busy} onClick={() => setAsking(true)}>
            {t('calendar.event.delete')}
          </Button>
        )}
        <span className="flex-1" />
        <Button variant="secondary" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button type="submit" disabled={busy || problem !== null}>
          {t('calendar.event.save')}
        </Button>
      </div>
      {asking && event && (
        <Confirm
          title={t('calendar.event.confirmTitle')}
          text={deleteText}
          confirm={t('calendar.event.confirmAction')}
          onClose={() => setAsking(false)}
          onConfirm={() => {
            setAsking(false);
            remove.mutate(
              { id: event.id, etag: event.eTag, scope: view ? scope : 'all', occurrence },
              { onSuccess: onClose },
            );
          }}
        />
      )}
    </form>
  );
}
