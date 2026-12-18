import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';

export interface SearchViewBarProps {
  /** How many messages were found and in how many folders. */
  found: number;
  folders: number;
  /** There were more matches than are shown. */
  truncated: boolean;
  /** The search is saved (it has a name) or not yet. */
  saved: boolean;
  onEdit: () => void;
  onSave: () => void;
  onRemove: () => void;
}

/** Under the title of a search's results: what was found, and the ways to change, save or drop the search. */
export function SearchViewBar({
  found,
  folders,
  truncated,
  saved,
  onEdit,
  onSave,
  onRemove,
}: SearchViewBarProps) {
  const { t } = useTranslation();
  return (
    <div className="flex flex-col gap-2">
      <p role="status" className="text-secondary text-muted">
        {t('search.summary', { found, folders })}
      </p>
      {truncated && <p className="text-secondary text-text-2">{t('search.truncated')}</p>}
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" size="sm" onClick={onEdit}>
          {t('search.edit')}
        </Button>
        {saved ? (
          <Button variant="secondary" size="sm" onClick={onRemove}>
            {t('search.remove')}
          </Button>
        ) : (
          <Button variant="secondary" size="sm" onClick={onSave}>
            {t('search.save')}
          </Button>
        )}
      </div>
    </div>
  );
}
