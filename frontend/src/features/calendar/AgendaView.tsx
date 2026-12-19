import { useTranslation } from 'react-i18next';
import { isSameDay, weekDays } from './dates';
import { eventName, formatLongDay, timeLabel } from './format';
import { onDay, type Occurrence } from './occurrences';

/** The week of a phone (DESIGN.md, «Календарь»): a list by days, days without events left out. */
export function AgendaView({
  date,
  now,
  occurrences,
  onOpen,
}: {
  date: Date;
  now: Date;
  occurrences: Occurrence[];
  onOpen: (occurrence: Occurrence) => void;
}) {
  const { t, i18n } = useTranslation();
  const groups = weekDays(date)
    .map((day) => ({ day, events: onDay(occurrences, day) }))
    .filter((g) => g.events.length > 0);
  return (
    <div
      className="min-h-0 flex-1 overflow-y-auto px-3 py-2"
      tabIndex={0}
      role="region"
      aria-label={t('calendar.list')}
    >
      {groups.map(({ day, events }) => (
        <section key={day.getTime()} className="py-2">
          <h3 className="text-secondary font-bold text-ink">
            {isSameDay(day, now)
              ? t('calendar.today_heading', { date: formatLongDay(day, i18n.language) })
              : formatLongDay(day, i18n.language)}
          </h3>
          <ul className="mt-1 flex flex-col">
            {events.map((o) => (
              <li key={o.key}>
                <button
                  type="button"
                  aria-label={eventName(o, i18n.language, t)}
                  onClick={() => onOpen(o)}
                  className="flex min-h-11 w-full items-baseline gap-3 rounded-sm px-1 py-2 text-left hover:bg-bg focus-visible:outline-2 focus-visible:outline-accent"
                >
                  <span className="w-28 shrink-0 text-secondary text-text-2">
                    {timeLabel(o, i18n.language, t)}
                  </span>
                  <span className="min-w-0 flex-1">
                    <span className="block truncate text-base font-medium text-ink">
                      {o.item.title || t('calendar.noTitle')}
                    </span>
                    {o.item.location && (
                      <span className="block truncate text-meta text-muted">{o.item.location}</span>
                    )}
                  </span>
                </button>
              </li>
            ))}
          </ul>
        </section>
      ))}
    </div>
  );
}
