import { lazy, Suspense } from 'react';
import type { SnoozeDialogProps } from './SnoozeDialog';

// The window is needed only when asked for: it is loaded then, not with the first screen (the size budget of `make check-bundle`).
const SnoozeDialog = lazy(() =>
  import('./SnoozeDialog').then((m) => ({ default: m.SnoozeDialog })),
);

export function LazySnoozeDialog(props: SnoozeDialogProps) {
  return props.open ? (
    <Suspense fallback={null}>
      <SnoozeDialog {...props} />
    </Suspense>
  ) : null;
}
