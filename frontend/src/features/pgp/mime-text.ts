// The text of a decrypted PGP/MIME message (VIN-226). The decrypted content is a MIME entity; only its plain text is shown, and only ever as text (it is escaped
// before it goes into the sandboxed frame), so nothing in it can run or load anything. Attachments and HTML are not opened here.

interface Entity {
  type: string;
  params: Map<string, string>;
  encoding: string;
  body: string;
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
  return {
    type: type.trim().toLowerCase(),
    params,
    encoding: (headers.get('content-transfer-encoding') ?? '7bit').trim().toLowerCase(),
    body,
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
  return new TextEncoder().encode(entity.body);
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

function textOf(entity: Entity, depth: number): string | null {
  if (depth > 6) return null;
  if (entity.type.startsWith('multipart/')) {
    const boundary = entity.params.get('boundary');
    if (!boundary) return null;
    const parts = entity.body
      .split(
        new RegExp(
          `\\r?\\n?--${boundary.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?:--)?[ \\t]*\\r?\\n?`,
        ),
      )
      .slice(1)
      .filter((p) => p.trim() !== '')
      .map(parseEntity);
    const plain = parts.map((p) => textOf(p, depth + 1)).find((t) => t !== null);
    return plain ?? null;
  }
  if (entity.type === 'text/plain') return decodeText(entity);
  if (entity.type === 'text/html') return stripTags(decodeText(entity));
  return null;
}

/** The readable text of a decrypted PGP/MIME message; the raw text when it is not MIME at all. */
export function mimeText(decrypted: string): string {
  const entity = parseEntity(decrypted);
  // A body without any header line is plain text.
  if (!/^[A-Za-z-]+:/m.test(decrypted.split(/\r?\n\r?\n/)[0] ?? '')) return decrypted;
  return textOf(entity, 0)?.trimEnd() ?? '';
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
