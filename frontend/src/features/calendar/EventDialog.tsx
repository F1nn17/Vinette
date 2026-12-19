import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Confirm } from '@/features/mailbox/Confirm';
import { Button, Checkbox, Dialog, Select, TextArea, TextField } from '@/shared/ui';
import { useCalendarEvent, useDeleteEvent, useSaveEvent, type CalendarEvent } from './api';
import {
  bodyOf,
  emptyForm,
  formOf,
  problemOf,
  REPEATS,
  type EventForm,
  type RepeatChoice,
} from './event-form';

export interface EventDialogProps {
  /** The event to change; null for a new one. */
  id: string | null;
  /** For a new event: when it starts. */
  start: Date;
  /** For a new event: whether it starts as a whole-day one. */
  allDay?: boolean;
  onClose: () => void;
}

/**
 * The window of an event (DESIGN.md, «Календарь»): made new or changed. The event is read afresh when it is opened (it has more than the grid shows),
 * and its version goes back with the change, so that one made meanwhile is reported, not overwritten.
 */
export function EventDialog({ id, start, allDay, onClose }: EventDialogProps) {
  const { t } = useTranslation();
  const event = useCalendarEvent(id);
  return (
    <Dialog
      open
      onClose={onClose}
      title={id === null ? t('calendar.event.newTitle') : t('calendar.event.editTitle')}
      closeLabel={t('common.close')}
      className="max-w-[560px]"
    >
      {id !== null && event.isPending && (
        <p role="status" className="py-6 text-center text-muted">
          {t('calendar.event.loading')}
        </p>
      )}
      {id !== null && event.isError && (
        <p role="alert" className="py-4 text-secondary text-warning">
          {describeApiError(event.error, t)}
        </p>
      )}
      {id === null && (
        <EventFormBody event={null} start={start} allDay={allDay} onClose={onClose} />
      )}
      {event.data && <EventFormBody event={event.data} start={start} onClose={onClose} />}
    </Dialog>
  );
}

function EventFormBody({
  event,
  start,
  allDay,
  onClose,
}: {
  event: CalendarEvent | null;
  start: Date;
  allDay?: boolean;
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const save = useSaveEvent();
  const remove = useDeleteEvent();
  const [form, setForm] = useState<EventForm>(() =>
    event ? formOf(event) : emptyForm(start, allDay),
  );
  const [asking, setAsking] = useState(false);
  const [tried, setTried] = useState(false);

  const problem = problemOf(form);
  const set = (patch: Partial<EventForm>) => setForm((old) => ({ ...old, ...patch }));
  const failure = save.error ?? remove.error;
  const busy = save.isPending || remove.isPending;

  const submit = () => {
    setTried(true);
    const body = bodyOf(form, event?.eTag ?? null);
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
      {event && event.repeat !== 'none' && (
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
          text={t('calendar.event.confirmText', { title: event.title })}
          confirm={t('calendar.event.confirmAction')}
          onClose={() => setAsking(false)}
          onConfirm={() => {
            setAsking(false);
            remove.mutate({ id: event.id, etag: event.eTag }, { onSuccess: onClose });
          }}
        />
      )}
    </form>
  );
}
