import { useTranslation } from 'react-i18next';
import { cn } from '@/shared/lib/cn';
import { dateKey, isSameDay, monthGrid, weekDays } from './dates';
import { EventButton } from './EventButton';
import { formatLongDay, weekdayName } from './format';
import { onDay, type Occurrence } from './occurrences';
import { useDayFocus } from './use-day-focus';

const MAX_CHIPS = 3;

/** The month (DESIGN.md, «Календарь»): six weeks; up to three events a day, then «ещё N»; on a phone dots instead of chips. */
export function MonthView({
  date,
  now,
  occurrences,
  compact,
  onOpen,
  onOpenDay,
  onMove,
}: {
  date: Date;
  now: Date;
  occurrences: Occurrence[];
  /** A phone: the cell holds dots, not names. */
  compact: boolean;
  onOpen: (occurrence: Occurrence) => void;
  /** The number of a day, or «ещё N», was pressed: show the week of that day. */
  onOpenDay: (day: Date) => void;
  /** The arrows went to a day the month does not show: the screen is to move to it. */
  onMove: (day: Date) => void;
}) {
  const { t, i18n } = useTranslation();
  const days = monthGrid(date);
  const keys = useDayFocus('month', date, days, onMove);
  return (
    <div
      className="flex min-h-0 flex-1 flex-col overflow-y-auto"
      tabIndex={0}
      role="region"
      aria-label={t('calendar.list')}
    >
      <p id="month-grid-hint" className="sr-only">
        {t('calendar.gridHint')}
      </p>
      <div className="grid shrink-0 grid-cols-7 border-b border-subtle">
        {weekDays(date).map((day) => (
          <div key={day.getDay()} className="py-2 text-center text-meta font-medium text-muted">
            {weekdayName(day, i18n.language)}
          </div>
        ))}
      </div>
      <div className="grid flex-1 [grid-auto-rows:minmax(96px,1fr)] grid-cols-7 max-md:[grid-auto-rows:minmax(56px,1fr)]">
        {days.map((day) => {
          const events = onDay(occurrences, day);
          const outside = day.getMonth() !== date.getMonth();
          const today = isSameDay(day, now);
          const shown = compact ? [] : events.slice(0, MAX_CHIPS);
          return (
            <div
              key={day.getTime()}
              role="group"
              aria-label={t('calendar.day', { date: formatLongDay(day, i18n.language) })}
              className={cn(
                'flex min-w-0 flex-col gap-1 border-r border-b border-subtle p-1',
                outside && 'bg-surface-2',
              )}
            >
              <button
                type="button"
                aria-label={t('calendar.openWeek', { date: formatLongDay(day, i18n.language) })}
                onClick={() => onOpenDay(day)}
                data-day={dateKey(day)}
                tabIndex={keys.isFocus(day) ? 0 : -1}
                aria-describedby={keys.isFocus(day) ? 'month-grid-hint' : undefined}
                aria-current={today ? 'date' : undefined}
                onKeyDown={keys.onKeyDown}
                className={cn(
                  'flex size-8 items-center justify-center self-start rounded-pill text-secondary font-semibold hover:bg-bg focus-visible:outline-2 focus-visible:outline-accent max-md:size-11',
                  today
                    ? 'bg-accent text-on-accent hover:bg-accent-hover'
                    : outside
                      ? 'text-muted'
                      : 'text-ink',
                )}
              >
                {day.getDate()}
              </button>
              {shown.map((o) => (
                <EventButton key={o.key} occurrence={o} form="chip" onOpen={onOpen} />
              ))}
              {!compact && events.length > MAX_CHIPS && (
                <button
                  type="button"
                  onClick={() => onOpenDay(day)}
                  className="self-start rounded-xs px-1.5 text-meta font-medium text-accent hover:underline focus-visible:outline-2 focus-visible:outline-accent"
                >
                  {t('calendar.more', { count: events.length - MAX_CHIPS })}
                </button>
              )}
              {compact && events.length > 0 && (
                <span aria-hidden className="flex gap-0.5 self-center">
                  {events.slice(0, 3).map((o) => (
                    <span key={o.key} className="size-1.5 rounded-pill bg-accent" />
                  ))}
                </span>
              )}
            </div>
          );
        })}
      </div>
    </div>
  );
}
