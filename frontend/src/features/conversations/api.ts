import { useQuery } from '@tanstack/react-query';
import { apiGet } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type Conversation = components['schemas']['ConversationResponse'];

/** The messages of the conversation of a message, from all folders, oldest first (VIN-215). */
export function useConversation(messageId: string | undefined) {
  return useQuery({
    // Not under `message`: the actions on messages patch the cached details of that key, and this is a list.
    queryKey: ['conversation', messageId ?? ''] as const,
    enabled: messageId !== undefined,
    queryFn: ({ signal }) =>
      apiGet<Conversation>(
        `/api/v1/messages/${encodeURIComponent(messageId ?? '')}/conversation`,
        signal,
      ),
  });
}
