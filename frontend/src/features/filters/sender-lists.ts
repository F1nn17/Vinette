import { useTranslation } from 'react-i18next';
import { useFolders } from '@/features/mailbox/api';
import { useFilters, useSaveRules, type FilterRule } from './api';

/** The most characters of an address that go into a rule's name. */
const NAME_ADDRESS_MAX = 60;

/**
 * "Always to spam" and "Never to spam" for a sender (VIN-219): a rule of the mailbox's own mail rules (VIN-211) that moves the sender's mail to the
 * spam folder, or keeps it in the inbox and stops the rules that follow. The rule goes first, so it wins over the others. Without the mail rules
 * (the administrator turned them off) or when the mailbox has a script of its own, there is nothing to offer.
 */
export function useSenderLists(address: string | undefined) {
  const { t } = useTranslation();
  const wanted = address !== undefined && address !== '';
  const filters = useFilters(wanted);
  const folders = useFolders(wanted);
  const save = useSaveRules();
  const junk = folders.data?.find((f) => f.role === 'junk')?.path;
  const available =
    address !== undefined &&
    address !== '' &&
    filters.isSuccess &&
    !filters.data.foreign &&
    junk !== undefined;

  const add = (kind: 'block' | 'allow') => {
    if (!available || !filters.data) return Promise.reject(new Error('not available'));
    const short = address.slice(0, NAME_ADDRESS_MAX);
    const rule: FilterRule = {
      name: t(kind === 'block' ? 'filters.senderBlockName' : 'filters.senderAllowName', {
        address: short,
      }),
      enabled: true,
      matchAll: true,
      conditions: [{ field: 'from', header: null, operator: 'contains', value: address }],
      actions: [{ type: 'moveTo', value: kind === 'block' ? junk : 'INBOX' }],
      stop: kind === 'allow',
    };
    // The same rule is not made twice; a rule of the opposite kind for this sender is replaced.
    const other = t(kind === 'block' ? 'filters.senderAllowName' : 'filters.senderBlockName', {
      address: short,
    });
    const rest = filters.data.rules.filter((r) => r.name !== rule.name && r.name !== other);
    return save.mutateAsync({ rules: [rule, ...rest] });
  };

  return { available, add, pending: save.isPending };
}
