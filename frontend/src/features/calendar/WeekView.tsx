import { useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { cn } from '@/shared/lib/cn';
import { HOUR_PX, isSameDay, layoutDay, weekDays } from './dates';
import { EventButton } from './EventButton';
import { formatLongDay, formatTime, weekdayName } from './format';
import { onDay, type Occurrence } from './occurrences';

const COLUMNS = 'grid-cols-[56px_repeat(7,minmax(0,1fr))]';

// The hour lines are a background made of the line token, not drawn elements: 24 rows of the grid cost nothing.
const HOURS_BACKGROUND = {
  backgroundImage: 'linear-gradient(to bottom, var(--border-subtle) 1px, transparent 1px)',
  backgroundSize: `100% ${HOUR_PX}px`,
};

/** The week (DESIGN.md, «Календарь»): the days across, an all-day strip, and the hours down. Events are blocks placed by time. */
export function WeekView({
  date,
  now,
  occurrences,
  onOpen,
  onCreate,
}: {
  date: Date;
  now: Date;
  occurrences: Occurrence[];
  onOpen: (occurrence: Occurrence) => void;
  /** A free place of a day was pressed: a new event starts at this time. */
  onCreate: (start: Date) => void;
}) {
  const { t, i18n } = useTranslation();
  const days = weekDays(date);
  const scroller = useRef<HTMLDivElement>(null);
  const first = days[0]!.getTime();
  const hasToday = days.some((d) => isSameDay(d, now));

  useEffect(() => {
    // Opens at 7:00, or an hour before now in the week that holds today.
    const hour = hasToday ? Math.max(0, now.getHours() - 1) : 7;
    if (scroller.current) scroller.current.scrollTop = hour * HOUR_PX;
    // Only when the week changes: scrolling again on every minute would take the grid from under the reader's hand.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [first]);

  const perDay = days.map((day) => {
    const all = onDay(occurrences, day);
    return {
      day,
      allDay: all.filter((o) => o.allDay),
      timed: layoutDay(
        all.filter((o) => !o.allDay),
        day,
      ),
    };
  });

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <div className={cn('grid shrink-0 border-b border-subtle', COLUMNS)}>
        <div />
        {days.map((day) => {
          const today = isSameDay(day, now);
          return (
            <div key={day.getTime()} className="flex flex-col items-center gap-0.5 py-2">
              <h3 className="text-meta font-medium text-muted">
                <span aria-hidden>{weekdayName(day, i18n.language)}</span>
                <span className="sr-only">{formatLongDay(day, i18n.language)}</span>
              </h3>
              <span
                aria-hidden
                className={cn(
                  'flex size-8 items-center justify-center rounded-pill text-lead font-semibold',
                  today ? 'bg-accent text-on-accent' : 'text-ink',
                )}
              >
                {day.getDate()}
              </span>
            </div>
          );
        })}
      </div>
      <div className={cn('grid shrink-0 border-b border-subtle', COLUMNS)}>
        <div className="px-1 py-1.5 text-right text-meta text-muted">{t('calendar.allDay')}</div>
        {perDay.map(({ day, allDay }) => (
          <div
            key={day.getTime()}
            className="flex min-w-0 flex-col gap-1 border-l border-subtle p-1"
          >
            {allDay.map((o) => (
              <EventButton key={o.key} occurrence={o} form="chip" onOpen={onOpen} />
            ))}
          </div>
        ))}
      </div>
      <div
        ref={scroller}
        className="min-h-0 flex-1 overflow-y-auto"
        tabIndex={0}
        role="region"
        aria-label={t('calendar.list')}
      >
        <div className={cn('grid', COLUMNS)} style={{ height: 24 * HOUR_PX }}>
          <div className="relative">
            {Array.from({ length: 23 }, (_, i) => i + 1).map((hour) => (
              <span
                key={hour}
                className="absolute right-2 -translate-y-1/2 text-meta text-muted"
                style={{ top: hour * HOUR_PX }}
              >
                {formatTime(new Date(2000, 0, 1, hour), i18n.language)}
              </span>
            ))}
          </div>
          {perDay.map(({ day, timed }) => (
            <div
              key={day.getTime()}
              role="group"
              aria-label={t('calendar.day', { date: formatLongDay(day, i18n.language) })}
              className="relative border-l border-subtle"
              style={HOURS_BACKGROUND}
              // A convenience for the mouse; the keyboard has the "New event" button of the panel.
              onClick={(event) => {
                const box = event.currentTarget.getBoundingClientRect();
                const hour = Math.min(
                  23,
                  Math.max(0, Math.floor((event.clientY - box.top) / HOUR_PX)),
                );
                onCreate(new Date(day.getFullYear(), day.getMonth(), day.getDate(), hour));
              }}
            >
              {timed.map(({ item, placed }) => (
                <EventButton
                  key={item.key}
                  occurrence={item}
                  form="block"
                  onOpen={onOpen}
                  style={{
                    position: 'absolute',
                    top: (placed.top / 60) * HOUR_PX,
                    height: (placed.height / 60) * HOUR_PX - 2,
                    left: `calc(${(placed.column / placed.columns) * 100}% + 2px)`,
                    width: `calc(${100 / placed.columns}% - 4px)`,
                  }}
                />
              ))}
              {isSameDay(day, now) && (
                <div
                  aria-hidden
                  className="pointer-events-none absolute inset-x-0 h-0.5 bg-accent"
                  style={{ top: ((now.getHours() * 60 + now.getMinutes()) / 60) * HOUR_PX }}
                >
                  <span className="absolute -top-[3px] -left-1 size-2 rounded-pill bg-accent" />
                </div>
              )}
            </div>
          ))}
        </div>
      </div>
    </div>
  );
}
