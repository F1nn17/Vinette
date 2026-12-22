import { CalendarCheck, CalendarDays, CalendarPlus, CalendarX } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { components } from '@/shared/api/schema';
import { describeApiError } from '@/shared/api/describe-error';
import { useToast } from '@/shared/toast';
import { Button } from '@/shared/ui';
import { cn } from '@/shared/lib/cn';
import { useRespondToInvitation, type InvitationAnswer, type MessageDetail } from './api';
import { formatMeeting } from './invitation-time';

type Invitation = components['schemas']['InvitationDto'];

/**
 * The meeting a message speaks of (VIN-224): when and where it is in the reader's time zone, who organizes it, and, for an invitation, "Accept", "Maybe" and
 * "Decline" (the answer goes to the organizer, in the reader's name, and the meeting goes into the calendar if there is one). Everything shown is text: nothing
 * the sender wrote is run, loaded or opened. Nothing is sent until the reader presses a button.
 */
export function InvitationCard({ message }: { message: MessageDetail }) {
  const invitation = message.invitation;
  return invitation ? <Card key={message.id} message={message} invitation={invitation} /> : null;
}

const ANSWERS = [
  ['accepted', 'accept', 'primary'],
  ['tentative', 'maybe', 'secondary'],
  ['declined', 'decline', 'secondary'],
] as const;

// eslint-disable-next-line complexity -- 38 when the limit of 25 was introduced (VIN-316).
function Card({ message, invitation }: { message: MessageDetail; invitation: Invitation }) {
  const { t, i18n } = useTranslation();
  const toast = useToast();
  const respond = useRespondToInvitation(message.id);
  const [answered, setAnswered] = useState<string | null>(null);
  const [removed, setRemoved] = useState(false);
  const mine = answered ?? invitation.myResponse;
  const method = invitation.method;

  const act = (answer: InvitationAnswer) =>
    respond.mutate(answer, {
      onSuccess: (result) => {
        if (answer === 'remove') setRemoved(true);
        else if (answer !== 'add' && answer !== 'apply') setAnswered(answer);
        const failed = result.calendar === 'failed';
        const noCopy = result.copy === 'failed' || result.copy === 'no_sent_folder';
        const key = failed
          ? 'reader.invitation.toast.calendarFailed'
          : noCopy
            ? 'reader.invitation.toast.noCopy'
            : answer === 'apply'
              ? `reader.invitation.toast.apply${result.calendar === 'updated' ? '' : 'None'}`
              : `reader.invitation.toast.${answer}${result.calendar === 'none' ? 'Plain' : ''}`;
        toast.show({ message: t(key) });
      },
    });

  const heading = t(
    method === 'request' && invitation.updated
      ? 'reader.invitation.changed'
      : `reader.invitation.${method}`,
  );
  const organizer = invitation.organizer
    ? invitation.organizer.name || invitation.organizer.address
    : null;
  const repeat =
    invitation.repeat === 'none' ? null : t(`reader.invitation.repeat.${invitation.repeat}`);

  return (
    <section
      aria-label={heading}
      className="flex flex-col gap-3 rounded-md border border-line bg-surface px-4 py-3 text-secondary text-text-2"
    >
      <div className="flex items-start gap-3">
        {method === 'cancel' ? (
          <CalendarX
            size={18}
            strokeWidth={1.8}
            aria-hidden
            className="mt-0.5 shrink-0 text-warning"
          />
        ) : (
          <CalendarDays
            size={18}
            strokeWidth={1.8}
            aria-hidden
            className="mt-0.5 shrink-0 text-muted"
          />
        )}
        <div className="min-w-0 flex-1">
          <p className="text-muted">{heading}</p>
          <p
            className={cn(
              'text-base font-semibold text-ink',
              method === 'cancel' && 'line-through',
            )}
          >
            {invitation.title || t('reader.invitation.noTitle')}
          </p>
          <p>{formatMeeting(invitation, i18n.language)}</p>
          {repeat && <p className="text-muted">{repeat}</p>}
          {invitation.location && <p>{invitation.location}</p>}
          {organizer && (
            <p className="text-muted">{t('reader.invitation.organizer', { name: organizer })}</p>
          )}
          {method === 'reply'
            ? invitation.attendees[0] && (
                <p>
                  {t(`reader.invitation.replied.${invitation.attendees[0].response}`, {
                    name: invitation.attendees[0].name || invitation.attendees[0].address,
                  })}
                </p>
              )
            : Number(invitation.attendeeCount) > 0 && (
                <p className="text-muted">
                  {t('reader.invitation.attendees', { count: Number(invitation.attendeeCount) })}
                </p>
              )}
          {invitation.description && (
            <p className="mt-1 line-clamp-3 whitespace-pre-wrap text-muted">
              {invitation.description}
            </p>
          )}
        </div>
      </div>

      {method === 'request' && invitation.organizerDiffers && invitation.organizer && (
        <p role="note" className="text-warning">
          {t('reader.invitation.organizerDiffers', { address: invitation.organizer.address })}
        </p>
      )}

      {method === 'request' && invitation.canRespond && (
        <div className="flex flex-wrap items-center gap-2">
          {ANSWERS.map(([answer, key, variant]) => (
            <Button
              key={answer}
              variant={mine === answer ? 'primary' : variant === 'primary' ? 'secondary' : variant}
              size="sm"
              className="max-md:h-11"
              aria-pressed={mine === answer}
              disabled={respond.isPending}
              onClick={() => act(answer)}
            >
              {t(`reader.invitation.${key}`)}
            </Button>
          ))}
          {mine !== 'none' && (
            <span role="status" className="text-muted">
              {t(`reader.invitation.you.${mine}`)}
            </span>
          )}
        </div>
      )}

      {method === 'request' && !invitation.canRespond && (
        <p className="text-muted">{t('reader.invitation.cannotAnswer')}</p>
      )}

      {method === 'reply' && invitation.canRespond && (
        <div className="flex flex-wrap items-center gap-2">
          <Button
            variant="secondary"
            size="sm"
            className="max-md:h-11"
            icon={<CalendarCheck size={18} strokeWidth={1.8} aria-hidden />}
            disabled={respond.isPending || respond.isSuccess}
            onClick={() => act('apply')}
          >
            {t('reader.invitation.apply')}
          </Button>
        </div>
      )}

      {method === 'cancel' && (
        <div className="flex flex-wrap items-center gap-2">
          {invitation.canUseCalendar && !removed && (
            <Button
              variant="secondary"
              size="sm"
              className="max-md:h-11"
              icon={<CalendarX size={18} strokeWidth={1.8} aria-hidden />}
              disabled={respond.isPending}
              onClick={() => act('remove')}
            >
              {t('reader.invitation.remove')}
            </Button>
          )}
          {removed && (
            <span role="status" className="text-muted">
              {t('reader.invitation.removed')}
            </span>
          )}
        </div>
      )}

      {method === 'publish' && invitation.canUseCalendar && (
        <div className="flex flex-wrap items-center gap-2">
          <Button
            variant="secondary"
            size="sm"
            className="max-md:h-11"
            icon={<CalendarPlus size={18} strokeWidth={1.8} aria-hidden />}
            disabled={respond.isPending || respond.isSuccess}
            onClick={() => act('add')}
          >
            {t('reader.invitation.add')}
          </Button>
          {respond.isSuccess && (
            <span role="status" className="text-muted">
              {t('reader.invitation.added')}
            </span>
          )}
        </div>
      )}

      {respond.isError && (
        <p role="alert" className="text-warning">
          {describeApiError(respond.error, t)}
        </p>
      )}
    </section>
  );
}
