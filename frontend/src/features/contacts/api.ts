import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiGet, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type Contact = components['schemas']['ContactDto'];
export type ContactBody = components['schemas']['ContactBody'];
export type ContactList = components['schemas']['ContactListResponse'];

export const CONTACTS_KEY = ['contacts'] as const;

/** The most contacts the screen asks for at once (the server's page limit); a bigger book is found by searching. */
export const PAGE_SIZE = 500;

/** The contacts that match the search and the group (`GET /contacts`), by name. The list stays while the next one is read. */
export function useContacts(q: string, group: string) {
  return useQuery({
    queryKey: [...CONTACTS_KEY, q, group],
    queryFn: ({ signal }) => {
      const params = new URLSearchParams({ limit: String(PAGE_SIZE) });
      if (q) params.set('q', q);
      if (group) params.set('group', group);
      return apiGet<ContactList>(`/api/v1/contacts?${params.toString()}`, signal);
    },
    placeholderData: keepPreviousData,
    retry: false,
    staleTime: 30_000,
  });
}

/** Makes a contact (no id) or changes one (its id, with the `etag` it started from). */
export function useSaveContact() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, body }: { id: string | null; body: ContactBody }) =>
      id === null
        ? apiRequest<Contact>('POST', '/api/v1/contacts', { body })
        : apiRequest<Contact>('PUT', `/api/v1/contacts/${encodeURIComponent(id)}`, { body }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: CONTACTS_KEY }),
  });
}

/** Deletes a contact; the version it started from is sent so that a card changed meanwhile is not deleted unseen. */
export function useDeleteContact() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, etag }: { id: string; etag: string | null }) =>
      apiRequest<void>(
        'DELETE',
        `/api/v1/contacts/${encodeURIComponent(id)}${etag ? `?etag=${encodeURIComponent(etag)}` : ''}`,
      ),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: CONTACTS_KEY }),
  });
}

export type ContactsImported = components['schemas']['ContactsImportResponse'];

/** Imports the cards of a `.vcf` file (its text); cards already in the book are skipped by the server, so the same file can be sent twice. */
export function useImportContacts() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (vCard: string) =>
      apiRequest<ContactsImported>('POST', '/api/v1/contacts/import', { body: { vCard } }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: CONTACTS_KEY }),
  });
}

/** Where the whole book (or one group) is downloaded as a `.vcf` file. */
export const exportUrl = (group: string) =>
  `/api/v1/contacts/export${group ? `?group=${encodeURIComponent(group)}` : ''}`;
