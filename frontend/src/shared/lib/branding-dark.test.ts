import { accentForDark, applyBranding, contrast, lighten } from './branding';

describe('accentForDark', () => {
  it.each(['#8e2043', '#0b3d91', '#1b5e20', '#000000', '#222222', '#6a1b9a', '#e8789a', '#ffffff'])(
    'makes %s readable on the dark surface with dark text on it',
    (accent) => {
      const shade = accentForDark(accent);

      expect(contrast(shade, '#1a1c21')).toBeGreaterThanOrEqual(4.5);
      expect(contrast('#15171c', shade)).toBeGreaterThanOrEqual(4.5);
    },
  );

  it('leaves an accent that is light enough alone', () => {
    expect(accentForDark('#e8789a')).toBe('#e8789a');
  });
});

describe('lighten', () => {
  it('mixes with white', () => {
    expect(lighten('#000000', 0.5)).toBe('#808080');
    expect(lighten('#123456', 0)).toBe('#123456');
    expect(lighten('#123456', 1)).toBe('#ffffff');
  });
});

describe('applyBranding', () => {
  beforeEach(() => document.documentElement.removeAttribute('style'));

  it('leaves the default accent to the stylesheet in both themes', () => {
    applyBranding('light');
    applyBranding('dark');

    expect(document.documentElement.style.getPropertyValue('--accent')).toBe('');
  });

  it('removes what a custom accent set when the default is back', () => {
    document.documentElement.style.setProperty('--accent', '#123456');

    applyBranding('dark');

    expect(document.documentElement.style.getPropertyValue('--accent')).toBe('');
  });
});
