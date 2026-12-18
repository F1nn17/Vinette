import { useInfiniteQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';
import { SETTINGS_KEY, type Settings } from '@/features/settings/api';

export type SearchPage = components['schemas']['SearchResponse'];
export type SavedSearch = components['schemas']['SavedSearchDto'];

/** The newest matches of a search across folders: one page, there is no next one. `query` is the parameters of the search. */
export function useSearchResults(
  query: string | undefined,
  /** False holds the request back (the settings that decide how to ask are not known yet). */
  ready = true,
) {
  return useInfiniteQuery({
    // Starts with `messages`, so that the actions of the list (move, mark) reach it like any other list.
    queryKey: ['messages', '@search', query ?? ''] as const,
    enabled: query !== undefined && query !== '' && ready,
    initialPageParam: null as string | null,
    queryFn: ({ signal }) => {
      return apiGet<SearchPage>(`/api/v1/search?${query ?? ''}`, signal);
    },
    getNextPageParam: () => undefined,
  });
}

/** Saves the whole list of saved searches (the server keeps it as it is sent); the settings of the screen follow. */
export function useSaveSearches() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (list: { id: string | null; name: string; query: string }[]) =>
      apiRequest<Settings>('PATCH', '/api/v1/settings', { body: { savedSearches: list } }),
    onSuccess: (saved) => queryClient.setQueryData(SETTINGS_KEY, saved),
  });
}
