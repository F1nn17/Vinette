import { ChevronLeft, ChevronRight, Plus } from 'lucide-react';
import { useMemo, useState } from 'react';
import { useSearchParams } from 'react-router';
import { useTranslation } from 'react-i18next';
import { ApiError } from '@/shared/api/client';
import { describeApiError } from '@/shared/api/describe-error';
import { cn } from '@/shared/lib/cn';
import { Button, Chip, IconButton } from '@/shared/ui';
import { useLayout } from '@/features/mailbox';
import { useCalendarRange, useCalendars } from './api';
import { AgendaView } from './AgendaView';
import { CalendarLooksProvider, looksOf, lookOfIndex } from './calendar-colors';
import { dateKey, parseDateKey, rangeOf, shift, startOfDay, type CalendarView } from './dates';
import { EventDialog } from './EventDialog';
import { periodTitle } from './format';
import { readHiddenCalendars, writeHiddenCalendars } from './hidden-calendars';
import { MonthView } from './MonthView';
import { toOccurrences, type Occurrence } from './occurrences';
import { WeekView } from './WeekView';

interface Open {
  id: string | null;
  occurrence?: string | null;
  start: Date;
  allDay?: boolean;
}

/**
 * The calendar (DESIGN.md, «Календарь»): a panel (today, back and forward, the period, week or month, new event) over the week or the month. The view and the
 * date are in the address, so a link and the back button work. A phone gets the week as a list by days.
 */
export function CalendarScreen() {
  const { t, i18n } = useTranslation();
  const [params, setParams] = useSearchParams();
  const mobile = useLayout() === 'mobile';
  const now = useMemo(() => new Date(), []);
  const view: CalendarView = params.get('view') === 'month' ? 'month' : 'week';
  const date = parseDateKey(params.get('date')) ?? startOfDay(now);
  const range = rangeOf(view, date);
  const calendarList = useCalendars();
  const calendars = useMemo(() => calendarList.data ?? [], [calendarList.data]);
  const [hidden, setHidden] = useState<string[]>(readHiddenCalendars);
  // Several calendars: the user can turn some off; the server is asked for the ones that are on (all of them if none was turned off).
  const shown = calendars.filter((c) => !hidden.includes(c.id)).map((c) => c.id);
  const named = calendars.length > 1 && hidden.length > 0 ? shown : null;
  // When some calendars were turned off earlier, the list that says which are left must come first, or the first answer would show them.
  const query = useCalendarRange(
    range.from,
    range.to,
    named,
    hidden.length === 0 || calendarList.isFetched,
  );
  const looks = useMemo(() => looksOf(calendars.map((c) => c.id)), [calendars]);
  const toggle = (id: string) => {
    const next = hidden.includes(id) ? hidden.filter((h) => h !== id) : [...hidden, id];
    setHidden(next);
    writeHiddenCalendars(next);
  };
  const [open, setOpen] = useState<Open | null>(null);

  const occurrences = useMemo(() => toOccurrences(query.data?.items ?? []), [query.data]);

  const go = (nextView: CalendarView, nextDate: Date) =>
    setParams(
      (old) => {
        const next = new URLSearchParams(old);
        if (nextView === 'month') next.set('view', 'month');
        else next.delete('view');
        if (dateKey(nextDate) === dateKey(startOfDay(now))) next.delete('date');
        else next.set('date', dateKey(nextDate));
        return next;
      },
      { replace: false },
    );

  const title = periodTitle(view, date, i18n.language);
  const disabled = query.error instanceof ApiError && query.error.code === 'calendar_disabled';
  const startNew = () => {
    const base = startOfDay(now);
    const hour = new Date(now.getFullYear(), now.getMonth(), now.getDate(), now.getHours() + 1);
    setOpen({
      id: null,
      start:
        dateKey(date) === dateKey(base)
          ? hour
          : new Date(date.getFullYear(), date.getMonth(), date.getDate(), 9),
    });
  };
  const edit = (o: Occurrence) =>
    setOpen({
      id: o.item.id,
      occurrence: o.item.repeating ? (o.item.occurrence ?? null) : null,
      start: o.start,
    });

  if (disabled) {
    return (
      <p
        role="status"
        className="rounded-lg border border-line bg-surface p-5 text-base text-text-2"
      >
        {t('calendar.disabled')}
      </p>
    );
  }

  const previous = view === 'week' ? t('calendar.previousWeek') : t('calendar.previousMonth');
  const next = view === 'week' ? t('calendar.nextWeek') : t('calendar.nextMonth');
  const empty = query.isSuccess && query.data.items.length === 0;
  const allOff = named !== null && named.length === 0;

  return (
    <section
      aria-label={t('calendar.title')}
      className="flex min-h-0 flex-1 flex-col rounded-lg border border-line bg-surface"
    >
      <div className="flex flex-wrap items-center gap-2 border-b border-subtle p-3">
        <Button variant="secondary" onClick={() => go(view, startOfDay(now))}>
          {t('calendar.today')}
        </Button>
        <IconButton
          variant="secondary"
          aria-label={previous}
          onClick={() => go(view, shift(view, date, -1))}
        >
          <ChevronLeft size={18} strokeWidth={1.8} aria-hidden />
        </IconButton>
        <IconButton
          variant="secondary"
          aria-label={next}
          onClick={() => go(view, shift(view, date, 1))}
        >
          <ChevronRight size={18} strokeWidth={1.8} aria-hidden />
        </IconButton>
        <p
          aria-live="polite"
          className="min-w-0 flex-1 text-lead font-bold text-ink max-md:order-last max-md:basis-full"
        >
          {title}
        </p>
        <div role="group" aria-label={t('calendar.views')} className="flex gap-1.5">
          <Chip pressed={view === 'week'} onClick={() => go('week', date)}>
            {t('calendar.viewWeek')}
          </Chip>
          <Chip pressed={view === 'month'} onClick={() => go('month', date)}>
            {t('calendar.viewMonth')}
          </Chip>
        </div>
        <Button icon={<Plus size={18} strokeWidth={1.8} aria-hidden />} onClick={startNew}>
          {t('calendar.create')}
        </Button>
      </div>

      {calendars.length > 1 && (
        <div
          role="group"
          aria-label={t('calendar.calendars')}
          className="flex flex-wrap items-center gap-1.5 border-b border-subtle px-3 py-2"
        >
          {calendars.map((c, index) => (
            <Chip key={c.id} pressed={!hidden.includes(c.id)} onClick={() => toggle(c.id)}>
              <span
                aria-hidden
                className={cn('mr-1.5 size-2.5 rounded-pill', lookOfIndex(index).dot)}
              />
              {c.name}
            </Chip>
          ))}
        </div>
      )}
      {allOff && (
        <p role="status" className="px-4 py-2 text-secondary text-muted">
          {t('calendar.allOff')}
        </p>
      )}
      {query.isError && (
        <div
          role="alert"
          className="flex flex-wrap items-center gap-3 px-4 py-3 text-secondary text-warning"
        >
          <span>{describeApiError(query.error, t)}</span>
          <Button size="sm" variant="secondary" onClick={() => void query.refetch()}>
            {t('calendar.retry')}
          </Button>
        </div>
      )}
      {query.isPending && !allOff && (
        <p role="status" className="px-4 py-3 text-secondary text-muted">
          {t('calendar.loading')}
        </p>
      )}
      {empty && <p className="px-4 py-2 text-secondary text-muted">{t('calendar.empty')}</p>}
      {query.data?.truncated && (
        <p role="status" className="px-4 py-2 text-secondary text-warning">
          {t('calendar.truncated')}
        </p>
      )}

      <CalendarLooksProvider value={looks}>
        <div
          className={cn('flex min-h-0 flex-1 flex-col', query.isPlaceholderData && 'opacity-60')}
        >
          {view === 'month' ? (
            <MonthView
              date={date}
              now={now}
              occurrences={occurrences}
              compact={mobile}
              onOpen={edit}
              onOpenDay={(day) => go('week', day)}
              onMove={(day) => go('month', day)}
            />
          ) : mobile ? (
            <AgendaView date={date} now={now} occurrences={occurrences} onOpen={edit} />
          ) : (
            <WeekView
              date={date}
              now={now}
              occurrences={occurrences}
              onOpen={edit}
              onCreate={(start) => setOpen({ id: null, start })}
              onSelectDay={(day) => go('week', day)}
              onMove={(day) => go('week', day)}
            />
          )}
        </div>
      </CalendarLooksProvider>

      {open && (
        <EventDialog
          id={open.id}
          occurrence={open.occurrence}
          start={open.start}
          allDay={open.allDay}
          onClose={() => setOpen(null)}
        />
      )}
    </section>
  );
}
