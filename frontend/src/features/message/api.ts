import { withActiveAccount } from '@/shared/api/active-account';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest } from '@/shared/api/client';
import { SETTINGS_KEY, type Settings } from '@/features/settings/api';
import type { components } from '@/shared/api/schema';

export type MessageDetail = components['schemas']['MessageDetailDto'];
export type MessageAttachment = components['schemas']['AttachmentDto'];
export type SenderVerdict = 'verified' | 'suspicious' | 'unknown';

/** The key of a message; the whole-body variant has the same start, so one change of marks reaches both. */
export const messageKey = (id: string) => ['message', id] as const;

/**
 * One message opened for reading: headers, the cleaned body, the sender check, the attachments. A very long body comes
 * cut; with `full` the server sends as much of it as it ever shows. With `images` it fetches the pictures the message
 * takes from the web (the reader's browser never does) and puts them into the body.
 */
export function useMessage(
  id: string | undefined,
  { full = false, images = false }: { full?: boolean; images?: boolean } = {},
) {
  const flags = [full && 'full', images && 'images'].filter(Boolean) as string[];
  const query = [full && 'full=true', images && 'images=true'].filter(Boolean).join('&');
  return useQuery({
    queryKey: [...messageKey(id ?? ''), ...flags],
    enabled: id !== undefined,
    queryFn: ({ signal }) =>
      apiGet<MessageDetail>(
        `/api/v1/messages/${encodeURIComponent(id ?? '')}${query ? `?${query}` : ''}`,
        signal,
      ),
    // Showing the whole body replaces the beginning without a blank screen in between (never another message in its place).
    placeholderData: (previous) => (previous?.id === id ? previous : undefined),
    // A message does not change; its flags do, and they are updated by the actions that change them.
    staleTime: 5 * 60_000,
  });
}

/**
 * Chooses whether the pictures of a sender are shown without asking (kept in the settings). The open messages are loaded
 * again, as what they show depends on it; the list of settings follows the answer of the server.
 */
export function useTrustImageSender() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ address, trusted }: { address: string; trusted: boolean }) =>
      apiRequest<Settings>('PATCH', '/api/v1/settings', {
        body: trusted ? { trustImagesFrom: address } : { untrustImagesFrom: address },
      }),
    onSuccess: async (saved) => {
      queryClient.setQueryData(SETTINGS_KEY, saved);
      await queryClient.invalidateQueries({ queryKey: ['message'] });
    },
  });
}

export function verdictOf(message: MessageDetail): SenderVerdict {
  return message.sender.verdict === 'verified' || message.sender.verdict === 'suspicious'
    ? message.sender.verdict
    : 'unknown';
}

export type MessageHeader = components['schemas']['HeaderDto'];
export type UnsubscribeOffer = components['schemas']['UnsubscribeDto'];

/** The address of the mail as a file (`.eml`): always a download, never shown in the browser. */
export const messageSourceHref = (id: string) =>
  withActiveAccount(`/api/v1/messages/${encodeURIComponent(id)}/source`);

/** The address of all the attachments of a message in one zip: always a download. */
export const attachmentsArchiveHref = (id: string) =>
  withActiveAccount(`/api/v1/messages/${encodeURIComponent(id)}/attachments-archive`);

/** All the header lines of a message, as text; asked for only while the window that shows them is open. */
export function useMessageHeaders(id: string, enabled: boolean) {
  return useQuery({
    queryKey: ['message-headers', id],
    enabled,
    staleTime: 5 * 60_000,
    queryFn: ({ signal }) =>
      apiGet<{ items: MessageHeader[] }>(
        `/api/v1/messages/${encodeURIComponent(id)}/headers`,
        signal,
      ).then((r) => r.items),
  });
}

/** Leaves the mailing list the message came from (`POST /messages/{id}/unsubscribe`); the server knows the way, the request carries nothing. */
export function useUnsubscribe(id: string) {
  return useMutation({
    mutationFn: () =>
      apiRequest<{ method: string; copy?: string | null }>(
        'POST',
        `/api/v1/messages/${encodeURIComponent(id)}/unsubscribe`,
      ),
  });
}

export type InvitationAnswer = 'accepted' | 'declined' | 'tentative' | 'add' | 'remove' | 'apply';

/**
 * Answers the meeting a message speaks of (`POST /messages/{id}/invitation`): `accepted`, `declined` or `tentative` send the answer to the organizer (and put the
 * meeting into the calendar, or take it out), `add` puts a shared event into the calendar, `remove` takes a called-off meeting out. The server reads everything
 * from the message; the request carries only the decision.
 */
export function useRespondToInvitation(id: string) {
  return useMutation({
    mutationFn: (response: InvitationAnswer) =>
      apiRequest<{ response: string; replySent: boolean; calendar: string; copy?: string | null }>(
        'POST',
        `/api/v1/messages/${encodeURIComponent(id)}/invitation`,
        { body: { response } },
      ),
  });
}
