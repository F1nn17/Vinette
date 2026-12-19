import { folderLabel } from './folder-label';

const t = (key: string) => `<${key}>`;

describe('folderLabel', () => {
  it.each(['inbox', 'drafts', 'sent', 'archive', 'junk', 'trash'])(
    'names the %s folder in the interface language, not as the server does',
    (role) => {
      expect(folderLabel({ name: 'Gesendet', role }, t)).toBe(`<folders.${role}>`);
    },
  );

  it('keeps the name of a folder of the user', () => {
    expect(folderLabel({ name: 'Работа', role: 'other' }, t)).toBe('Работа');
  });

  it('names a shared folder by its name and its owner, and never as a special folder', () => {
    expect(
      folderLabel(
        { name: 'Sent', role: 'other', path: 'shared/team@example.org/Sent/2026', scope: 'shared' },
        t,
      ),
    ).toBe('Sent/2026 (team@example.org)');
  });

  it('keeps the name of a shared folder whose path is short', () => {
    expect(folderLabel({ name: 'Team', role: 'other', path: 'Team', scope: 'shared' }, t)).toBe(
      'Team',
    );
  });

  it('names the folder of postponed messages in the interface language', () => {
    expect(folderLabel({ name: 'Snoozed', role: 'other' }, t)).toBe('<folders.snoozed>');
  });

  it('keeps the name when the role is one this version does not know', () => {
    expect(folderLabel({ name: 'Notes', role: 'something-new' }, t)).toBe('Notes');
  });
});
