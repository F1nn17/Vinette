import i18n from './index';

// British English is an overlay (VIN-252): its own spelling where it differs, American English for the rest.
describe('British English', () => {
  afterEach(() => i18n.changeLanguage('ru'));

  it('spells the differing texts its own way and takes the rest from American English', async () => {
    await i18n.changeLanguage('en-US');
    expect(i18n.t('labels.color')).toBe('Label color');
    await i18n.changeLanguage('en-GB');
    expect(i18n.t('labels.color')).toBe('Label colour');
    expect(i18n.t('reader.invitation.organizer', { name: 'A' })).toBe('Organiser: A');
    expect(i18n.t('sidebar.compose')).toBe(i18n.getFixedT('en-US')('sidebar.compose'));
    expect(i18n.t('sidebar.compose')).not.toBe('Написать');
  });
});
