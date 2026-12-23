import { Repeat } from 'lucide-react';
import type { CSSProperties } from 'react';
import { useTranslation } from 'react-i18next';
import { cn } from '@/shared/lib/cn';
import { useCalendarLook } from './calendar-colors';
import { eventName, formatTime, timeLabel } from './format';
import type { Occurrence } from './occurrences';

/**
 * One event as a button (it opens the event). The name starts with the visible text (WCAG 2.5.3), in the order it is shown: a timed chip has the start
 * and the title, a block of the week grid the title, the start and the place (the end, which the block shows by its height, comes after). `block` is
 * the tall form of the week grid; `chip` is one line (all-day strip, month cells, the day list).
 */
export function EventButton({
  occurrence,
  form,
  style,
  onOpen,
}: {
  occurrence: Occurrence;
  form: 'block' | 'chip';
  style?: CSSProperties;
  onOpen: (occurrence: Occurrence) => void;
}) {
  const { t, i18n } = useTranslation();
  const { item } = occurrence;
  const title = item.title || t('calendar.noTitle');
  const place = item.location;
  const look = useCalendarLook(item.calendar);
  const start = formatTime(occurrence.start, i18n.language);
  // The second line of a block; only timed events are drawn as blocks.
  const details = place ? `${start} · ${place}` : start;
  let name = eventName(occurrence, i18n.language, t);
  if (form === 'block') {
    name = `${title} ${details}`;
    if (occurrence.end > occurrence.start) name += `, ${timeLabel(occurrence, i18n.language, t)}`;
  } else if (!occurrence.allDay) {
    name = `${start} ${name}`;
  }
  return (
    <button
      type="button"
      aria-label={name}
      title={item.tentative ? t('calendar.tentative') : undefined}
      style={style}
      onClick={(event) => {
        event.stopPropagation();
        onOpen(occurrence);
      }}
      className={cn(
        'min-w-0 overflow-hidden rounded-xs border-l-[3px] text-left text-ink hover:bg-bg focus-visible:outline-2 focus-visible:outline-accent',
        look.event,
        item.tentative && 'border-dashed',
        form === 'block' ? 'px-2 py-1' : 'flex h-[22px] w-full items-center gap-1 px-1.5 text-meta',
      )}
    >
      {form === 'block' ? (
        <>
          <span className="flex items-center gap-1 text-secondary font-semibold">
            <span className="min-w-0 truncate">{title}</span>
            {item.repeating && (
              <Repeat aria-hidden size={14} strokeWidth={1.8} className="shrink-0" />
            )}
          </span>
          {/* Not drawn between two lines; it keeps the title and the time apart in the text (WCAG 2.5.3). */}{' '}
          <span className="block truncate text-meta text-text-2">{details}</span>
        </>
      ) : (
        <>
          {!occurrence.allDay && (
            <>
              <span className="shrink-0 text-text-2">{start}</span>
              {/* Not drawn in a flex row; it keeps the two words apart in the text (WCAG 2.5.3). */}{' '}
            </>
          )}
          <span className="min-w-0 truncate font-medium">{title}</span>
          {item.repeating && (
            <Repeat aria-hidden size={14} strokeWidth={1.8} className="shrink-0" />
          )}
        </>
      )}
    </button>
  );
}
