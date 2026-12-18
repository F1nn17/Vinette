import { bodyToPrintText, MAX_PRINT_CHARS } from './print-text';

describe('bodyToPrintText', () => {
  it('keeps the words and the line breaks of a page and nothing else', () => {
    const text = bodyToPrintText(
      '<style>p{color:red}</style><p>Первая <b>строка</b></p><p>Вторая<br>строка</p><script>alert(1)</script>',
      'html',
    );

    expect(text).toBe('Первая строка\nВторая\nстрока');
  });

  it('never lets a tag or an address through: only text comes out', () => {
    const text = bodyToPrintText(
      '<img src="https://tracker.example/p.gif" onerror="x()"><a href="https://evil.example/">link text</a>',
      'html',
    );

    expect(text).toBe('link text');
    expect(text).not.toContain('evil.example');
    expect(text).not.toContain('tracker');
  });

  it('turns text that looks like markup into the same text, not into elements', () => {
    expect(bodyToPrintText('&lt;script&gt;alert(1)&lt;/script&gt;', 'html')).toBe(
      '<script>alert(1)</script>',
    );
  });

  it('squeezes long runs of blank lines and is empty for an empty body', () => {
    expect(bodyToPrintText('<p>a</p><p></p><p></p><p></p><p>b</p>', 'html')).toBe('a\n\nb');
    expect(bodyToPrintText('', 'html')).toBe('');
  });

  it('cuts what is absurdly long', () => {
    expect(bodyToPrintText(`<p>${'x'.repeat(MAX_PRINT_CHARS + 10)}</p>`, 'html')).toHaveLength(
      MAX_PRINT_CHARS,
    );
  });
});
