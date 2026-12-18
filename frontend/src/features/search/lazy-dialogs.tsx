import { lazy, Suspense } from 'react';
import type { SaveSearchDialogProps } from './SaveSearchDialog';
import type { SearchDialogProps } from './SearchDialog';

// The windows are needed only when asked for: they are loaded then, not with the first screen (the budget of `make check-bundle`).
const SearchDialog = lazy(() =>
  import('./SearchDialog').then((m) => ({ default: m.SearchDialog })),
);
const SaveSearchDialog = lazy(() =>
  import('./SaveSearchDialog').then((m) => ({ default: m.SaveSearchDialog })),
);

export function LazySearchDialog(props: SearchDialogProps) {
  return props.open ? (
    <Suspense fallback={null}>
      <SearchDialog {...props} />
    </Suspense>
  ) : null;
}

export function LazySaveSearchDialog(props: SaveSearchDialogProps) {
  return props.open ? (
    <Suspense fallback={null}>
      <SaveSearchDialog {...props} />
    </Suspense>
  ) : null;
}
