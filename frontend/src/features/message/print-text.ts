/** The most characters of a body that are printed; the rest is left out (a printed mail is never longer than a few hundred pages). */
export const MAX_PRINT_CHARS = 250_000;

const BLOCKS =
  'p,div,li,tr,h1,h2,h3,h4,h5,h6,blockquote,pre,table,ul,ol,section,article,header,footer';

/**
 * The words of a cleaned body, as plain text for printing. The markup is read in a document that is never shown and nothing of it is kept but
 * its text: no element, no attribute and no address ever reaches the page, so printing cannot run or load anything the message carries.
 */
export function bodyToPrintText(body: string, format: 'text' | 'html'): string {
  if (!body) return '';
  const doc = new DOMParser().parseFromString(body, 'text/html');
  doc.querySelectorAll('script,style,head,template,noscript').forEach((node) => node.remove());
  doc.querySelectorAll('br').forEach((br) => br.replaceWith('\n'));
  if (format === 'html') {
    doc.querySelectorAll(BLOCKS).forEach((block) => block.append('\n'));
  }
  const text = (doc.body.textContent ?? '')
    .replace(/\u00a0/g, ' ')
    .replace(/[ \t]+\n/g, '\n')
    .replace(/\n{3,}/g, '\n\n')
    .trim();
  return text.length > MAX_PRINT_CHARS ? text.slice(0, MAX_PRINT_CHARS) : text;
}
