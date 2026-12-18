import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';
import { SETTINGS_KEY, useSettings, type Settings } from './api';

export type ReplyTemplate = components['schemas']['ReplyTemplateDto'];
export type ReplyTemplateInput = components['schemas']['ReplyTemplateInput'];

export interface ReplyTemplates {
  /** The ready answers in the order they are listed; empty until the settings are loaded. */
  list: ReplyTemplate[];
  /** The settings are still being read. */
  loading: boolean;
}

/** The user's ready answers (VIN-220); they live among the settings, like the signatures. */
export function useReplyTemplates(): ReplyTemplates {
  const { data, isPending } = useSettings();
  return { list: data?.replyTemplates ?? [], loading: isPending };
}

/** Saves the whole list of ready answers (the ones to keep with their ids, new ones without). */
export function useSaveReplyTemplates() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (replyTemplates: ReplyTemplateInput[]) =>
      apiRequest<Settings>('PATCH', '/api/v1/settings', {
        body: { density: null, language: null, labelColors: null, replyTemplates },
      }),
    onSuccess: (saved) => queryClient.setQueryData(SETTINGS_KEY, saved),
  });
}
