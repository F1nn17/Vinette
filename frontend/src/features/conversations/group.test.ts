import { describe, expect, it } from 'vitest';
import { groupByConversation } from './group';

const m = (id: string, threadKey: string, seen = true) => ({ id, threadKey, seen });

describe('groupByConversation', () => {
  it('folds the messages of one conversation into the newest one, keeping the order', () => {
    const { rows, members } = groupByConversation([
      m('a3', 'A'),
      m('b1', 'B'),
      m('a2', 'A'),
      m('a1', 'A'),
    ]);

    expect(rows.map((r) => r.id)).toEqual(['a3', 'b1']);
    expect(members.get('a3')).toEqual(['a3', 'a2', 'a1']);
    expect(members.get('b1')).toEqual(['b1']);
  });

  it('keeps a message without a key alone', () => {
    const { rows } = groupByConversation([m('x', ''), m('y', '')]);

    expect(rows.map((r) => r.id)).toEqual(['x', 'y']);
  });

  it('is unread while any message of the conversation is unread', () => {
    const { rows } = groupByConversation([m('a2', 'A', true), m('a1', 'A', false)]);

    expect(rows[0]?.seen).toBe(false);
  });

  it('is read when all are read', () => {
    expect(groupByConversation([m('a2', 'A'), m('a1', 'A')]).rows[0]?.seen).toBe(true);
  });
});

describe('groupByConversation on a big mailbox', () => {
  it('groups 10 000 messages at once (the list stays fast)', () => {
    const items = Array.from({ length: 10_000 }, (_, i) =>
      m(`id${i}`, `k${i % 2_500}`, i % 7 !== 0),
    );
    const started = performance.now();

    const { rows, members } = groupByConversation(items);

    expect(rows).toHaveLength(2_500);
    expect(members.get('id0')).toHaveLength(4);
    expect(performance.now() - started).toBeLessThan(500);
  });
});
