import { describe, expect, it } from 'vitest';
import { mimeText, textToHtml } from './mime-text';

describe('mimeText', () => {
  it('takes the text of a simple entity', () => {
    expect(mimeText('Content-Type: text/plain; charset=utf-8\r\n\r\nПривет, мир')).toBe(
      'Привет, мир',
    );
  });

  it('returns a body with no headers as it is', () => {
    expect(mimeText('Just text\nsecond line')).toBe('Just text\nsecond line');
  });

  it('prefers the plain part of an alternative and decodes quoted-printable', () => {
    const raw =
      'Content-Type: multipart/alternative; boundary="b"\r\n\r\n--b\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\nCaf=C3=A9 =\r\nopen\r\n--b\r\nContent-Type: text/html\r\n\r\n<p>Other</p>\r\n--b--\r\n';
    expect(mimeText(raw)).toBe('Café open');
  });

  it('decodes base64 text', () => {
    expect(
      mimeText('Content-Type: text/plain\r\nContent-Transfer-Encoding: base64\r\n\r\nSGVsbG8='),
    ).toBe('Hello');
  });

  it('makes text of an html-only message without keeping any tag', () => {
    const out = mimeText(
      'Content-Type: text/html\r\n\r\n<p>Hi <b>there</b><script>alert(1)</script></p>',
    );
    expect(out).toBe('Hi there');
  });

  it('finds the text inside a signed wrapper', () => {
    const raw =
      'Content-Type: multipart/mixed; boundary="o"\r\n\r\n--o\r\nContent-Type: text/plain\r\n\r\nBody\r\n--o\r\nContent-Type: application/pdf\r\nContent-Transfer-Encoding: base64\r\n\r\nAAAA\r\n--o--\r\n';
    expect(mimeText(raw)).toBe('Body');
  });
});

describe('textToHtml', () => {
  it('escapes everything that means something in a page', () => {
    expect(textToHtml('<img src=x onerror="a()"> & \'b\'\nnext')).toBe(
      '&lt;img src=x onerror=&quot;a()&quot;&gt; &amp; &#39;b&#39;<br>next',
    );
  });
});
