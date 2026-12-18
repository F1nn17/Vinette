import type { ComposeBody } from './editor-text';

/**
 * Words that say a file is attached ("вложение", "прикрепил", "приложил", "attached", "attachment", "enclosed"). The check runs in the browser
 * on what the user wrote; the text goes nowhere.
 */
const MENTION = /вложени|вложил|прикреп|приложил|приложен|attach|enclos/i;

/** The text the user wrote himself: the quoted part of an answer (a quote block, or lines that start with ">") says nothing about this message. */
function ownText(body: ComposeBody): string {
  if (body.plain) {
    return body.text
      .split('\n')
      .filter((line) => !line.startsWith('>'))
      .join('\n');
  }
  if (body.html === '') return '';
  const doc = new DOMParser().parseFromString(body.html, 'text/html'); // parsed apart from the page, never inserted into it
  doc.querySelectorAll('blockquote').forEach((q) => q.remove());
  return doc.body.textContent ?? '';
}

/** Whether the message talks about an attachment (in its own words, not in a quote). */
export function mentionsAttachment(body: ComposeBody): boolean {
  return MENTION.test(ownText(body));
}
