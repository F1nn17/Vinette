import { CheckCheck, Eye, EyeOff, Pencil, Plus, Trash2 } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { describeApiError } from '@/shared/api/describe-error';
import { Button, Dialog, IconButton, Select, TextField } from '@/shared/ui';
import { useFolders, type Folder } from './api';
import {
  nameProblem,
  toTree,
  useCreateFolder,
  useDeleteFolder,
  useMarkFolderRead,
  useUpdateFolder,
  withDescendants,
} from './folder-actions';
import { folderLabel } from './folder-label';

const MAX_NAME = 100;
type Editing = { kind: 'create' } | { kind: 'edit'; folder: Folder };

function FolderDialog({
  editing,
  folders,
  onClose,
}: {
  editing: Editing;
  folders: readonly Folder[];
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const create = useCreateFolder();
  const update = useUpdateFolder();
  const folder = editing.kind === 'edit' ? editing.folder : null;
  const [name, setName] = useState(folder?.name ?? '');
  const [parent, setParent] = useState(folder?.parentPath ?? '');
  const [touched, setTouched] = useState(false);
  const mutation = folder ? update : create;
  const problem = nameProblem(name);
  const blocked = folder ? withDescendants(folders, folder.path) : new Set<string>();
  const parents = folders.filter((f) => !blocked.has(f.path) && f.role === 'other');

  const submit = (event: FormEvent) => {
    event.preventDefault();
    setTouched(true);
    if (problem) return;
    const done = { onSuccess: onClose };
    if (folder) {
      update.mutate(
        {
          path: folder.path,
          name: name.trim() === folder.name ? undefined : name.trim(),
          parent: parent === (folder.parentPath ?? '') ? undefined : parent,
        },
        done,
      );
    } else {
      create.mutate({ name: name.trim(), parent: parent || undefined }, done);
    }
  };

  return (
    <Dialog
      open
      onClose={onClose}
      title={folder ? t('folderManager.editTitle') : t('folderManager.createTitle')}
      closeLabel={t('common.close')}
    >
      <form onSubmit={submit} className="flex flex-col gap-4">
        <TextField
          label={t('folderManager.name')}
          autoComplete="off"
          value={name}
          maxLength={MAX_NAME}
          onChange={(e) => setName(e.target.value)}
          error={touched && problem ? t(`folderManager.problem.${problem}`) : undefined}
        />
        <Select
          label={t('folderManager.parent')}
          value={parent}
          onChange={(e) => setParent(e.target.value)}
        >
          <option value="">{t('folderManager.topLevel')}</option>
          {parents.map((f) => (
            <option key={f.path} value={f.path}>
              {f.path}
            </option>
          ))}
        </Select>
        {folder && <p className="text-meta text-muted">{t('folderManager.renameNote')}</p>}
        {mutation.isError && (
          <p role="alert" className="text-secondary text-warning">
            {describeApiError(mutation.error, t)}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button type="submit" disabled={mutation.isPending}>
            {folder ? t('folderManager.save') : t('folderManager.create')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

function DeleteDialog({ folder, onClose }: { folder: Folder; onClose: () => void }) {
  const { t } = useTranslation();
  const remove = useDeleteFolder();
  return (
    <Dialog
      open
      onClose={onClose}
      title={t('folderManager.deleteTitle', { name: folder.name })}
      closeLabel={t('common.close')}
    >
      <div className="flex flex-col gap-4">
        <p className="text-base text-text-2">
          {t('folderManager.deleteBody', { count: Number(folder.total) })}
        </p>
        {remove.isError && (
          <p role="alert" className="text-secondary text-warning">
            {describeApiError(remove.error, t)}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={remove.isPending}
            onClick={() => remove.mutate({ path: folder.path }, { onSuccess: onClose })}
          >
            {t('folderManager.delete')}
          </Button>
        </div>
      </div>
    </Dialog>
  );
}

/**
 * Managing the folders (VIN-210): the whole tree, also the folders hidden from the sidebar. The user's own folders can be made, renamed, moved and
 * deleted (after a confirmation); every folder can be shown or hidden in the sidebar, and its mail marked as read. The special folders (inbox, sent…)
 * are not renamed or deleted: the mail service relies on them.
 */
export function FoldersEditor() {
  const { t } = useTranslation();
  const folders = useFolders();
  const update = useUpdateFolder();
  const markRead = useMarkFolderRead();
  const [editing, setEditing] = useState<Editing | null>(null);
  const [deleting, setDeleting] = useState<Folder | null>(null);

  if (folders.isPending) {
    return (
      <p role="status" className="text-muted">
        {t('common.loading')}
      </p>
    );
  }
  if (folders.isError) {
    return (
      <p role="alert" className="text-text-2">
        {describeApiError(folders.error, t)}
      </p>
    );
  }

  const all = folders.data;
  const nodes = toTree(all.filter((f) => f.canContainMessages || f.role === 'other'));
  const error = update.error ?? markRead.error;

  return (
    <div className="flex flex-col gap-4">
      <ul aria-label={t('folderManager.list')} className="flex flex-col divide-y divide-subtle">
        {nodes.map(({ folder, depth, hasChildren }) => {
          const name = folderLabel(folder, t);
          const own = folder.role === 'other';
          const unread = Number(folder.unread);
          return (
            <li
              key={folder.path}
              className="flex items-center gap-1 py-1"
              style={{ paddingInlineStart: `${depth * 20}px` }}
            >
              <span
                className={
                  folder.subscribed
                    ? 'min-w-0 flex-1 truncate text-base text-ink'
                    : 'min-w-0 flex-1 truncate text-base text-muted'
                }
              >
                {name}
                {!folder.subscribed && (
                  <span className="ml-2 text-meta">{t('folderManager.hidden')}</span>
                )}
              </span>
              {unread > 0 && (
                <IconButton
                  aria-label={t('folderManager.markRead', { name })}
                  title={t('folderManager.markRead', { name })}
                  disabled={markRead.isPending}
                  onClick={() => markRead.mutate({ path: folder.path })}
                >
                  <CheckCheck size={18} strokeWidth={1.8} aria-hidden />
                </IconButton>
              )}
              <IconButton
                aria-label={
                  folder.subscribed
                    ? t('folderManager.hide', { name })
                    : t('folderManager.show', { name })
                }
                title={
                  folder.subscribed
                    ? t('folderManager.hide', { name })
                    : t('folderManager.show', { name })
                }
                disabled={update.isPending}
                onClick={() => update.mutate({ path: folder.path, subscribed: !folder.subscribed })}
              >
                {folder.subscribed ? (
                  <EyeOff size={18} strokeWidth={1.8} aria-hidden />
                ) : (
                  <Eye size={18} strokeWidth={1.8} aria-hidden />
                )}
              </IconButton>
              {own && (
                <IconButton
                  aria-label={t('folderManager.edit', { name })}
                  title={t('folderManager.edit', { name })}
                  onClick={() => setEditing({ kind: 'edit', folder })}
                >
                  <Pencil size={18} strokeWidth={1.8} aria-hidden />
                </IconButton>
              )}
              {own && !hasChildren && (
                <IconButton
                  aria-label={t('folderManager.remove', { name })}
                  title={t('folderManager.remove', { name })}
                  onClick={() => setDeleting(folder)}
                >
                  <Trash2 size={18} strokeWidth={1.8} aria-hidden />
                </IconButton>
              )}
            </li>
          );
        })}
      </ul>
      {error && (
        <p role="alert" className="text-secondary text-warning">
          {describeApiError(error, t)}
        </p>
      )}
      <div>
        <Button
          variant="secondary"
          size="sm"
          className="max-md:h-11"
          icon={<Plus size={16} strokeWidth={1.8} aria-hidden />}
          onClick={() => setEditing({ kind: 'create' })}
        >
          {t('folderManager.add')}
        </Button>
      </div>
      {editing && <FolderDialog editing={editing} folders={all} onClose={() => setEditing(null)} />}
      {deleting && <DeleteDialog folder={deleting} onClose={() => setDeleting(null)} />}
    </div>
  );
}
