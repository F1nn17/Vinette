/** The part of a list item that grouping needs. */
interface Groupable {
  id: string;
  seen: boolean;
  threadKey: string;
}

export interface Grouped<T extends Groupable> {
  /** One row per conversation, in the order of the list: the newest message stands for the conversation. */
  rows: T[];
  /** The ids of the loaded messages of the conversation of a row (the row's own id first), by the row's id. */
  members: ReadonlyMap<string, string[]>;
}

/**
 * Puts the messages of a list (VIN-215) into conversations by their `threadKey`: the first message of a conversation in the list
 * (the newest one) is its row, the others fold into it. A conversation is unread while any of its messages is. A message
 * without a key stands alone. Only the messages that are loaded are grouped, so a conversation can grow as more pages come.
 */
export function groupByConversation<T extends Groupable>(items: readonly T[]): Grouped<T> {
  const seenKey = new Map<string, string>(); // threadKey → id of the row
  const members = new Map<string, string[]>();
  const rowOf = new Map<string, T>();
  const rows: T[] = [];
  for (const item of items) {
    const row = item.threadKey ? seenKey.get(item.threadKey) : undefined;
    if (row === undefined) {
      if (item.threadKey) seenKey.set(item.threadKey, item.id);
      members.set(item.id, [item.id]);
      rowOf.set(item.id, item);
      rows.push(item);
    } else {
      members.get(row)?.push(item.id);
      const current = rowOf.get(row);
      if (current && !item.seen && current.seen) {
        const unread = { ...current, seen: false };
        rowOf.set(row, unread);
        rows[rows.findIndex((r) => r.id === row)] = unread;
      }
    }
  }
  return { rows, members };
}
