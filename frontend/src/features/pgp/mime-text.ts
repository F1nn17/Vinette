// The content of a decrypted PGP/MIME message (VIN-226, VIN-265). The decrypted content is a MIME entity; its text is shown, and only ever as text (it is escaped
// before it goes into the sandboxed frame), so nothing in it can run or load anything. Its files are only handed over as bytes, to be saved by the reader on
// request (never opened here, never as a page); HTML is turned into plain text.

/** A file that came in a decrypted message. */
export interface DecryptedFile {
  fileName: string;
  contentType: string;
  bytes: Uint8Array;
}

/** The most files taken out of one message (a bomb of tiny parts is not worth the page's memory). */
const MAX_FILES = 50;

interface Entity {
  type: string;
  params: Map<string, string>;
  encoding: string;
  body: string;
  disposition: string;
  dispositionParams: Map<string, string>;
}

function parseParams(rest: string[]): Map<string, string> {
  const params = new Map<string, string>();
  for (const p of rest) {
    const eq = p.indexOf('=');
    if (eq > 0)
      params.set(
        p.slice(0, eq).trim().toLowerCase(),
        p
          .slice(eq + 1)
          .trim()
          .replace(/^"|"$/g, ''),
      );
  }
  return params;
}

function parseHeaders(block: string): Map<string, string> {
  const headers = new Map<string, string>();
  let last = '';
  for (const line of block.split(/\r?\n/)) {
    if (/^[ \t]/.test(line) && last) {
      headers.set(last, `${headers.get(last) ?? ''} ${line.trim()}`);
      continue;
    }
    const i = line.indexOf(':');
    if (i > 0) {
      last = line.slice(0, i).trim().toLowerCase();
      headers.set(last, line.slice(i + 1).trim());
    }
  }
  return headers;
}

function parseEntity(raw: string): Entity {
  const split = /\r?\n\r?\n/.exec(raw);
  const head = split ? raw.slice(0, split.index) : raw;
  const body = split ? raw.slice(split.index + split[0].length) : '';
  const headers = parseHeaders(head);
  const [type = 'text/plain', ...rest] = (headers.get('content-type') ?? 'text/plain').split(';');
  const [disposition = '', ...dispositionRest] = (headers.get('content-disposition') ?? '').split(
    ';',
  );
  return {
    type: type.trim().toLowerCase(),
    params: parseParams(rest),
    encoding: (headers.get('content-transfer-encoding') ?? '7bit').trim().toLowerCase(),
    body,
    disposition: disposition.trim().toLowerCase(),
    dispositionParams: parseParams(dispositionRest),
  };
}

function decodeBytes(entity: Entity): Uint8Array {
  if (entity.encoding === 'base64') {
    const binary = atob(entity.body.replace(/[^A-Za-z0-9+/=]/g, ''));
    return Uint8Array.from(binary, (c) => c.charCodeAt(0));
  }
  if (entity.encoding === 'quoted-printable') {
    const joined = entity.body.replace(/=\r?\n/g, '');
    const out: number[] = [];
    for (let i = 0; i < joined.length; i++) {
      const hex = joined.slice(i + 1, i + 3);
      if (joined[i] === '=' && /^[0-9A-Fa-f]{2}$/.test(hex)) {
        out.push(parseInt(hex, 16));
        i += 2;
      } else {
        out.push(joined.charCodeAt(i) & 0xff);
      }
    }
    return Uint8Array.from(out);
  }
  return Uint8Array.from(entity.body, (c) => c.charCodeAt(0) & 0xff);
}

function decodeText(entity: Entity): string {
  const bytes = decodeBytes(entity);
  try {
    return new TextDecoder(entity.params.get('charset') ?? 'utf-8').decode(bytes);
  } catch {
    return new TextDecoder('utf-8').decode(bytes);
  }
}

function stripTags(html: string): string {
  return html
    .replace(/<(style|script)[\s\S]*?<\/\1>/gi, '')
    .replace(/<br\s*\/?>|<\/p>|<\/div>/gi, '\n')
    .replace(/<[^>]*>/g, '')
    .replace(/&nbsp;/g, ' ')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&amp;/g, '&');
}

/** A name from a header: an encoded word (RFC 2047) or an extended parameter (RFC 2231) is read, anything else is taken as it is. */
function decodeName(value: string): string {
  const star = /^([\w-]+)'[\w-]*'(.*)$/.exec(value);
  if (star) {
    try {
      return decodeURIComponent(star[2] ?? '');
    } catch {
      return star[2] ?? '';
    }
  }
  return value.replace(
    /=\?([\w-]+)\?([bq])\?([^?]*)\?=/gi,
    (_, charset: string, kind: string, text: string) => {
      try {
        const bytes =
          kind.toLowerCase() === 'b'
            ? Uint8Array.from(atob(text), (c) => c.charCodeAt(0))
            : Uint8Array.from(
                text
                  .replace(/_/g, ' ')
                  .replace(/=([0-9A-Fa-f]{2})/g, (__, h: string) =>
                    String.fromCharCode(parseInt(h, 16)),
                  ),
                (c) => c.charCodeAt(0),
              );
        return new TextDecoder(charset).decode(bytes);
      } catch {
        return text;
      }
    },
  );
}

/** The name a file came with, cleaned: no folders, no control characters, not too long. */
function fileNameOf(entity: Entity, number: number): string {
  const raw =
    entity.dispositionParams.get('filename*') ??
    entity.dispositionParams.get('filename') ??
    entity.params.get('name*') ??
    entity.params.get('name') ??
    '';
  const name = decodeName(raw)
    // eslint-disable-next-line no-control-regex
    .replace(/[\u0000-\u001f\u007f]/g, ' ')
    .replace(/^.*[/\\]/, '')
    .trim()
    .slice(0, 200);
  return name || `attachment-${number}`;
}

interface Found {
  text: string | null;
  files: DecryptedFile[];
}

function walk(entity: Entity, depth: number, found: Found): void {
  if (depth > 6) return;
  if (entity.type.startsWith('multipart/')) {
    const boundary = entity.params.get('boundary');
    if (!boundary) return;
    entity.body
      .split(
        new RegExp(
          `\\r?\\n?--${boundary.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?:--)?[ \\t]*\\r?\\n?`,
        ),
      )
      .slice(1)
      .filter((p) => p.trim() !== '')
      .map(parseEntity)
      .forEach((part) => walk(part, depth + 1, found));
    return;
  }
  const attached = entity.disposition === 'attachment' || entity.dispositionParams.has('filename');
  if (!attached && entity.type === 'text/plain') {
    found.text ??= decodeText(entity);
  } else if (!attached && entity.type === 'text/html') {
    found.text ??= stripTags(decodeText(entity));
  } else if (found.files.length < MAX_FILES) {
    found.files.push({
      fileName: fileNameOf(entity, found.files.length + 1),
      // Only a label for the list: a file is always saved as an anonymous download, never opened as a page.
      contentType: entity.type,
      bytes: decodeBytes(entity),
    });
  }
}

/**
 * The text and the files of a decrypted PGP/MIME message, from the bytes that came out of the decryption; for a body that is not MIME at all, the text alone.
 * The text is not safe by itself: it goes through `textToHtml` before it reaches the frame.
 */
export function mimeContent(decrypted: Uint8Array): { text: string; files: DecryptedFile[] } {
  // One character per byte, so that the parts are cut and decoded without a wrong guess about the encoding of the whole.
  let source = '';
  for (let i = 0; i < decrypted.length; i += 0x8000) {
    source += String.fromCharCode(...decrypted.subarray(i, i + 0x8000));
  }
  // A body without any header line is plain text.
  if (!/^[A-Za-z-]+:/m.test(source.split(/\r?\n\r?\n/)[0] ?? '')) {
    return { text: new TextDecoder().decode(decrypted), files: [] };
  }
  const found: Found = { text: null, files: [] };
  walk(parseEntity(source), 0, found);
  return { text: found.text?.trimEnd() ?? '', files: found.files };
}

/** The readable text of a decrypted PGP/MIME message; the raw text when it is not MIME at all. */
export function mimeText(decrypted: string): string {
  return mimeContent(new TextEncoder().encode(decrypted)).text;
}

/** Text made safe for the frame: every character that means something in HTML is escaped, line breaks become `<br>`. */
export function textToHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;')
    .replace(/\r?\n/g, '<br>');
}
