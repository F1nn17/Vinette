/** The address of a search across folders: `@search` cannot be a folder (a folder's name is always encoded). `new` is a search that is not saved. */
export const searchPath = (id: string) => `/mail/@search/${encodeURIComponent(id)}`;

export const NEW_SEARCH = 'new';
