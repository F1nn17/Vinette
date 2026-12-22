import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type Settings = components['schemas']['SettingsDto'];
export type ListDensity = 'comfortable' | 'compact';

/** The seconds a sent message can wait for "Undo" that the user may choose (0 sends at once). */
export const UNDO_SEND_CHOICES = [0, 5, 10, 20, 30] as const;

export const SETTINGS_KEY = ['settings'] as const;

/** What the user has chosen in the interface (list density, language, label colors). */
export function useSettings() {
  return useQuery({
    queryKey: SETTINGS_KEY,
    queryFn: ({ signal }) => apiGet<Settings>('/api/v1/settings', signal),
  });
}

/** The list density; the comfortable one until the settings are loaded (or if they cannot be). */
export function useListDensity(): ListDensity {
  const { data } = useSettings();
  return data?.density === 'compact' ? 'compact' : 'comfortable';
}

/** How long a message waits after "Send" so that it can be taken back; 10 s until the settings are loaded (the server's default). */
export function useUndoSendSeconds(): number {
  const { data } = useSettings();
  // The generated type allows a number written as text, as the API document says of every whole number.
  const seconds = Number(data?.undoSendSeconds);
  return data === undefined ? 10 : Number.isFinite(seconds) ? seconds : 0;
}

/**
 * Changes settings: the screen follows at once, and goes back if the server refuses (the user sees the old choice again
 * rather than a state that was never saved).
 */
export function useUpdateSettings() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (change: {
      density?: ListDensity;
      language?: string;
      groupConversations?: boolean;
      undoSendSeconds?: number;
      notificationFolders?: string[];
    }) =>
      apiRequest<Settings>('PATCH', '/api/v1/settings', {
        // Only what is present is changed; an empty language goes back to following the browser.
        body: {
          density: change.density ?? null,
          language: change.language ?? null,
          labelColors: null,
          ...(change.groupConversations === undefined
            ? {}
            : { groupConversations: change.groupConversations }),
          ...(change.undoSendSeconds === undefined
            ? {}
            : { undoSendSeconds: change.undoSendSeconds }),
          ...(change.notificationFolders === undefined
            ? {}
            : { notificationFolders: change.notificationFolders }),
        },
      }),
    onMutate: async (change) => {
      await queryClient.cancelQueries({ queryKey: SETTINGS_KEY });
      const before = queryClient.getQueryData<Settings>(SETTINGS_KEY);
      if (before) {
        queryClient.setQueryData<Settings>(SETTINGS_KEY, {
          ...before,
          density: change.density ?? before.density,
          language: change.language === undefined ? before.language : change.language || null,
          groupConversations: change.groupConversations ?? before.groupConversations,
          undoSendSeconds: change.undoSendSeconds ?? before.undoSendSeconds,
          notificationFolders: change.notificationFolders ?? before.notificationFolders,
        });
      }
      return { before };
    },
    onError: (_error, _change, context) => {
      if (context?.before) queryClient.setQueryData(SETTINGS_KEY, context.before);
    },
    onSuccess: (saved) => queryClient.setQueryData(SETTINGS_KEY, saved),
  });
}

/**
 * Takes a sender off the list whose pictures are shown without asking. The open messages are loaded again, as what they show depends on it.
 * (The other direction, adding, is `useTrustImageSender` of the message, where the choice is made.)
 */
export function useUntrustImageSender() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (address: string) =>
      apiRequest<Settings>('PATCH', '/api/v1/settings', { body: { untrustImagesFrom: address } }),
    onSuccess: async (saved) => {
      queryClient.setQueryData(SETTINGS_KEY, saved);
      await queryClient.invalidateQueries({ queryKey: ['message'] });
    },
  });
}
