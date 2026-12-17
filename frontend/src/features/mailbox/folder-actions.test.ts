import type { Folder } from './api';
import { nameProblem, toTree, withDescendants } from './folder-actions';

const folder = (path: string, parentPath: string | null = null): Folder =>
  ({
    path,
    name: path.split('.').at(-1)!,
    parentPath,
    role: 'other',
    canContainMessages: true,
    total: 0,
    unread: 0,
    subscribed: true,
  }) as Folder;

describe('toTree', () => {
  it('puts what is inside a folder right after it, with how deep it is', () => {
    const list = [folder('A'), folder('B'), folder('A.x', 'A'), folder('A.x.y', 'A.x')];

    expect(toTree(list).map((n) => [n.folder.path, n.depth, n.hasChildren])).toEqual([
      ['A', 0, true],
      ['A.x', 1, true],
      ['A.x.y', 2, false],
      ['B', 0, false],
    ]);
  });

  it('shows a folder whose parent is not in the list at the top', () => {
    expect(toTree([folder('A.x', 'A')]).map((n) => n.depth)).toEqual([0]);
  });
});

describe('withDescendants', () => {
  it('collects a folder and everything inside it, not its neighbours', () => {
    const list = [folder('A'), folder('A.x', 'A'), folder('A.x.y', 'A.x'), folder('B')];

    expect([...withDescendants(list, 'A')].sort()).toEqual(['A', 'A.x', 'A.x.y']);
  });
});

describe('nameProblem', () => {
  it.each([
    ['', 'empty'],
    ['   ', 'empty'],
    ['a/b', 'characters'],
    ['a.b', 'characters'],
    ['50%', 'characters'],
    ['inbox', 'characters'],
    ['Работа', null],
    ['  Clients  ', null],
  ])('%j → %s', (name, expected) => {
    expect(nameProblem(name)).toBe(expected);
  });
});
