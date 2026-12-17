import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiRequest, type ApiError } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';
import { FOLDERS_KEY, type Folder } from './api';

type PathResult = components['schemas']['FolderPathDto'];
type MarkedResult = components['schemas']['MarkedReadResult'];

const folderUrl = (path: string) => `/api/v1/folders/${encodeURIComponent(path)}`;

function useRefreshFolders() {
  const queryClient = useQueryClient();
  // Messages of a renamed or moved folder get new ids, so lists of messages are read again too.
  return () => queryClient.invalidateQueries({ queryKey: FOLDERS_KEY });
}

/** Makes a folder named `name` inside `parent` (the top level if absent). */
export function useCreateFolder() {
  const refresh = useRefreshFolders();
  return useMutation<PathResult, ApiError, { name: string; parent?: string }>({
    mutationFn: ({ name, parent }) =>
      apiRequest<PathResult>('POST', '/api/v1/folders', { body: { name, parent: parent ?? null } }),
    onSettled: refresh,
  });
}

/** Renames and/or moves a folder; `parent` is `''` for the top level, absent for "stays where it is". */
export function useUpdateFolder() {
  const refresh = useRefreshFolders();
  const queryClient = useQueryClient();
  return useMutation<
    PathResult,
    ApiError,
    { path: string; name?: string; parent?: string; subscribed?: boolean }
  >({
    mutationFn: ({ path, name, parent, subscribed }) =>
      apiRequest<PathResult>('PATCH', folderUrl(path), {
        body: { name: name ?? null, parent: parent ?? null, subscribed: subscribed ?? null },
      }),
    onSuccess: (_result, { name, parent }) => {
      if (name !== undefined || parent !== undefined) {
        void queryClient.invalidateQueries({ queryKey: ['messages'] });
      }
    },
    onSettled: refresh,
  });
}

/** Deletes a folder with everything in it. */
export function useDeleteFolder() {
  const refresh = useRefreshFolders();
  return useMutation<void, ApiError, { path: string }>({
    mutationFn: ({ path }) => apiRequest<void>('DELETE', folderUrl(path)),
    onSettled: refresh,
  });
}

/** Marks every message of a folder as read. */
export function useMarkFolderRead() {
  const refresh = useRefreshFolders();
  const queryClient = useQueryClient();
  return useMutation<MarkedResult, ApiError, { path: string }>({
    mutationFn: ({ path }) => apiRequest<MarkedResult>('POST', `${folderUrl(path)}/read`),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['messages'] }),
    onSettled: refresh,
  });
}

export interface FolderNode {
  folder: Folder;
  depth: number;
  hasChildren: boolean;
}

/** The folders as a flat list in tree order (a folder, then what is inside it), each with how deep it is. */
export function toTree(folders: readonly Folder[]): FolderNode[] {
  const byParent = new Map<string | null, Folder[]>();
  const known = new Set(folders.map((f) => f.path));
  for (const f of folders) {
    const key = f.parentPath && known.has(f.parentPath) ? f.parentPath : null;
    byParent.set(key, [...(byParent.get(key) ?? []), f]);
  }
  const out: FolderNode[] = [];
  const walk = (parent: string | null, depth: number) => {
    for (const folder of byParent.get(parent) ?? []) {
      out.push({ folder, depth, hasChildren: byParent.has(folder.path) });
      walk(folder.path, depth + 1);
    }
  };
  walk(null, 0);
  return out;
}

/** The paths of a folder and of everything inside it. */
export function withDescendants(folders: readonly Folder[], path: string): Set<string> {
  const result = new Set([path]);
  let grew = true;
  while (grew) {
    grew = false;
    for (const f of folders) {
      if (f.parentPath && result.has(f.parentPath) && !result.has(f.path)) {
        result.add(f.path);
        grew = true;
      }
    }
  }
  return result;
}

const FORBIDDEN = /[/\\.*%]/;

/** A name the server accepts: not empty, no `/ \ . * %`, not the inbox (the server checks too). */
export function nameProblem(name: string): 'empty' | 'characters' | null {
  const trimmed = name.trim();
  if (trimmed.length === 0) return 'empty';
  if (FORBIDDEN.test(trimmed) || trimmed.toUpperCase() === 'INBOX') return 'characters';
  return null;
}
