import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiUpload } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type ImportResult = components['schemas']['ImportResult'];

/** The address that gives a folder as a file: `mbox` is one file for any mail program, `zip` has a file for every message. */
export const exportUrl = (folder: string, format: 'mbox' | 'zip') =>
  `/api/v1/folders/${encodeURIComponent(folder)}/export?format=${format}`;

/** Puts the messages of a file (mbox, one message, or a zip of messages) into a folder; the file goes as the body of the request. */
export function useImportMail() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({
      folder,
      file,
      onProgress,
    }: {
      folder: string;
      file: File;
      onProgress?: (fraction: number) => void;
    }) =>
      apiUpload<ImportResult>(`/api/v1/folders/${encodeURIComponent(folder)}/import`, file, {
        raw: true,
        onProgress,
      }),
    // The counters and the lists of the folders changed.
    onSettled: () => queryClient.invalidateQueries(),
  });
}
