/** Where in a message the words are looked for. */
export type SearchIn = 'all' | 'from' | 'subject' | 'body';

/** What the form of the advanced search holds: text as the user typed it, sizes in megabytes. */
export interface SearchForm {
  q: string;
  in: SearchIn;
  from: string;
  /** The path of one folder; empty means every folder except the trash and spam. */
  folder: string;
  since: string;
  before: string;
  minSizeMb: string;
  maxSizeMb: string;
  attachment: boolean;
  unread: boolean;
  flagged: boolean;
}

export const EMPTY_FORM: SearchForm = {
  q: '',
  in: 'all',
  from: '',
  folder: '',
  since: '',
  before: '',
  minSizeMb: '',
  maxSizeMb: '',
  attachment: false,
  unread: false,
  flagged: false,
};

const MB = 1024 * 1024;
const DAY = /^\d{4}-\d{2}-\d{2}$/;

const toBytes = (mb: string): string | null => {
  const value = Number(mb.replace(',', '.'));
  return mb.trim() !== '' && Number.isFinite(value) && value >= 0
    ? String(Math.round(value * MB))
    : null;
};

const toMb = (bytes: string | null): string => {
  const value = Number(bytes);
  if (bytes === null || !Number.isFinite(value) || value < 0) return '';
  return String(Math.round((value / MB) * 100) / 100);
};

/** The parameters of `GET /api/v1/search` (without the leading `?`) for a form; empty when the form sets no condition. */
export function formToQuery(form: SearchForm): string {
  const params = new URLSearchParams();
  const q = form.q.trim();
  if (q) {
    params.set('q', q);
    if (form.in !== 'all') params.set('in', form.in);
  }
  if (form.from.trim()) params.set('from', form.from.trim());
  if (form.folder) params.set('folder', form.folder);
  if (DAY.test(form.since)) params.set('since', form.since);
  if (DAY.test(form.before)) params.set('before', form.before);
  const min = toBytes(form.minSizeMb);
  const max = toBytes(form.maxSizeMb);
  if (min !== null) params.set('minSize', min);
  if (max !== null) params.set('maxSize', max);
  if (form.attachment) params.set('attachment', 'true');
  if (form.unread) params.set('unread', 'true');
  if (form.flagged) params.set('flagged', 'true');
  return params.toString();
}

/** The form that stands for the parameters of a search (the way back of `formToQuery`; a search of several folders shows the first). */
export function queryToForm(query: string): SearchForm {
  const params = new URLSearchParams(query.startsWith('?') ? query.slice(1) : query);
  const scope = params.get('in');
  return {
    q: params.get('q') ?? '',
    in: scope === 'from' || scope === 'subject' || scope === 'body' ? scope : 'all',
    from: params.get('from') ?? '',
    folder: params.get('folder') ?? '',
    since: params.get('since') ?? '',
    before: params.get('before') ?? '',
    minSizeMb: toMb(params.get('minSize')),
    maxSizeMb: toMb(params.get('maxSize')),
    attachment: params.get('attachment') === 'true',
    unread: params.get('unread') === 'true',
    flagged: params.get('flagged') === 'true',
  };
}
