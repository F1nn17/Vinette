import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useEffect } from 'react';
import { apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type WakeResult = components['schemas']['WakeResultDto'];

/** Postpones messages of one folder until `until` (an instant); they go to the folder "Snoozed" and come back unread. */
export function useSnooze() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ ids, until }: { ids: string[]; until: Date }) =>
      apiRequest<components['schemas']['SnoozeResult']>('POST', '/api/v1/messages/snooze', {
        body: { ids, until: until.toISOString() },
      }),
    onSettled: () =>
      Promise.all([
        queryClient.invalidateQueries({ queryKey: ['messages'] }),
        queryClient.invalidateQueries({ queryKey: ['folders'] }),
      ]),
  });
}

/** Asks to be reminded if nobody answers a sent message within `days`. */
export function useRemind() {
  return useMutation({
    mutationFn: ({ id, days }: { id: string; days: number }) =>
      apiRequest<components['schemas']['RemindResult']>(
        'POST',
        `/api/v1/messages/${encodeURIComponent(id)}/remind`,
        { body: { days } },
      ),
  });
}

/** How often an open mailbox asks for what is due (the time of a postponed message is kept on the server, so this is only the nudge). */
export const WAKE_INTERVAL_MS = 5 * 60 * 1000;

/**
 * Brings back the postponed mail and the reminders that are due: once when the mailbox opens, then now and then while it stays open.
 * What came back shows in the lists at once.
 */
export function useWakeDue() {
  const queryClient = useQueryClient();
  const wake = useMutation({
    mutationFn: () => apiRequest<WakeResult>('POST', '/api/v1/snooze/wake'),
    onSuccess: (result) => {
      if (Number(result.woken) + Number(result.reminded) > 0) {
        void queryClient.invalidateQueries({ queryKey: ['messages'] });
        void queryClient.invalidateQueries({ queryKey: ['folders'] });
      }
    },
  });
  const { mutate } = wake;
  useEffect(() => {
    mutate();
    const timer = setInterval(() => mutate(), WAKE_INTERVAL_MS);
    return () => clearInterval(timer);
  }, [mutate]);
}
