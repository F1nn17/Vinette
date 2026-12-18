import { describe, expect, it } from 'vitest';
import { mentionsAttachment } from './attachment-mention';

const plain = (text: string) => ({ plain: true, html: '', text });
const rich = (html: string) => ({ plain: false, html, text: '' });

describe('mentionsAttachment', () => {
  it.each([
    'Отправляю вложение с отчётом',
    'Я прикрепил файл',
    'Приложила договор',
    'Please see the attached file',
    'The attachment has the numbers',
    'Договор приложен',
  ])('notices "%s"', (text) => {
    expect(mentionsAttachment(plain(text))).toBe(true);
    expect(mentionsAttachment(rich(`<p>${text}</p>`))).toBe(true);
  });

  it('is quiet about a message that does not talk about a file', () => {
    expect(mentionsAttachment(plain('Добрый день! Встречаемся в пятницу.'))).toBe(false);
    expect(mentionsAttachment(rich(''))).toBe(false);
  });

  it('does not count a quoted part', () => {
    expect(mentionsAttachment(plain('Хорошо.\n> Посмотрите вложение'))).toBe(false);
    expect(
      mentionsAttachment(rich('<p>Хорошо.</p><blockquote><p>Посмотрите вложение</p></blockquote>')),
    ).toBe(false);
  });

  it('never puts the message into the page', () => {
    mentionsAttachment(rich('<img src=x onerror="document.title=1"><p>вложение</p>'));
    expect(document.title).not.toBe('1');
  });
});
