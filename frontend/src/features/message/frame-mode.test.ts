import { chooseFrameMode, luminance, parseColor } from './frame-mode';
import { FRAME_MODE_CASES } from './frame-mode.fixtures';

describe('chooseFrameMode', () => {
  it.each(FRAME_MODE_CASES)('$name → $expected', ({ html, format, expected }) => {
    expect(chooseFrameMode(html, format ?? 'html')).toBe(expected);
  });

  it('only reads the body: nothing of it is run or put into the page', () => {
    const before = document.body.innerHTML;
    chooseFrameMode(
      '<img src="x" onerror="window.__ran = true"><script>window.__ran = true</script>text',
      'html',
    );
    expect((window as unknown as { __ran?: boolean }).__ran).toBeUndefined();
    expect(document.body.innerHTML).toBe(before);
  });
});

describe('colors', () => {
  it('reads the forms of a color a mail uses', () => {
    expect(parseColor('#fff')).toEqual([255, 255, 255]);
    expect(parseColor('#101820')).toEqual([16, 24, 32]);
    expect(parseColor('rgb(10, 20, 30)')).toEqual([10, 20, 30]);
    expect(parseColor('RGBA(10 20 30 / 0.9)')).toEqual([10, 20, 30]);
    expect(parseColor('navy')).toEqual([0, 0, 128]);
    expect(parseColor('transparent')).toBeNull();
    expect(parseColor('inherit')).toBeNull();
  });

  it('measures how light a color is', () => {
    expect(luminance([0, 0, 0])).toBe(0);
    expect(luminance([255, 255, 255])).toBeCloseTo(1, 5);
    expect(luminance([16, 24, 32])).toBeLessThan(0.2);
  });
});
