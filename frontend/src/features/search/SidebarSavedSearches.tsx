import { Search } from 'lucide-react';
import { useId, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link } from 'react-router';
import { useSettings } from '@/features/settings/api';
import { cn } from '@/shared/lib';
import { IconButton } from '@/shared/ui';
import { LazySearchDialog } from './lazy-dialogs';
import { searchPath } from './search-path';

export interface SidebarSavedSearchesProps {
  /** The id of the saved search whose results are open, if any. */
  activeId?: string;
  /** Called when a search is chosen (the drawer of a phone closes). */
  onNavigate: () => void;
  /** The panel is a rail of icons: only the advanced search, as an icon with its name. */
  rail?: boolean;
}

const ROW =
  'flex h-9 min-w-0 flex-1 items-center gap-3 rounded-sm px-3 text-base transition-colors max-md:h-11';

/** The sidebar's "Searches": the advanced search and the searches the user has saved (VIN-217). */
export function SidebarSavedSearches({
  activeId,
  onNavigate,
  rail = false,
}: SidebarSavedSearchesProps) {
  const { t } = useTranslation();
  const settings = useSettings();
  const heading = useId();
  const [open, setOpen] = useState(false);
  const saved = settings.data?.savedSearches ?? [];

  if (rail) {
    return (
      <>
        <IconButton
          aria-label={t('search.advanced')}
          title={t('search.advanced')}
          onClick={() => setOpen(true)}
        >
          <Search size={18} strokeWidth={1.8} aria-hidden />
        </IconButton>
        <LazySearchDialog open={open} onClose={() => setOpen(false)} onSearch={onNavigate} />
      </>
    );
  }

  return (
    <section aria-labelledby={heading} className="flex flex-col gap-0.5 px-1.5">
      <h2
        id={heading}
        className="py-1.5 pl-1.5 text-caps font-semibold tracking-wider text-muted uppercase"
      >
        {t('search.sidebar')}
      </h2>
      <button
        type="button"
        onClick={() => setOpen(true)}
        className={cn(ROW, 'text-left text-text-2 hover:bg-surface')}
      >
        <Search size={16} strokeWidth={1.8} aria-hidden />
        {t('search.advanced')}
      </button>
      {saved.map((search) => (
        <Link
          key={search.id}
          to={searchPath(search.id)}
          onClick={onNavigate}
          aria-current={activeId === search.id ? 'page' : undefined}
          className={cn(
            ROW,
            activeId === search.id
              ? 'bg-accent-soft font-semibold text-accent'
              : 'text-text-2 hover:bg-surface',
          )}
        >
          <span className="truncate">{search.name}</span>
        </Link>
      ))}
      <LazySearchDialog open={open} onClose={() => setOpen(false)} onSearch={onNavigate} />
    </section>
  );
}
