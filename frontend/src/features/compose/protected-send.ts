import type { FileToSend } from '@/features/pgp/mime-build';
import type { DraftContent } from './draft';
import type { AttachmentItem } from './attachments';

/** What goes to the server to be sent: the message as written, or, for PGP/MIME (VIN-264), the finished encrypted or signed body in place of the text and the files. */
export type SendBody = DraftContent & { pgpMime?: string };

/** A file of the message is not in this browser (it waited on the server from before the page was opened), so it cannot be put into the encrypted message. */
export class MissingFile extends Error {
  constructor() {
    super('missing file');
  }
}

/** The files of the message, read from the browser's own copies: they are made part of the message that is encrypted or signed. */
export async function readFiles(attachments: {
  items: AttachmentItem[];
  fileOf: (key: string) => File | undefined;
}): Promise<FileToSend[]> {
  const files: FileToSend[] = [];
  for (const item of attachments.items) {
    if (item.status !== 'done') continue;
    const file = attachments.fileOf(item.key);
    if (!file) throw new MissingFile();
    files.push({
      fileName: item.fileName,
      contentType: file.type,
      bytes: new Uint8Array(await file.arrayBuffer()),
    });
  }
  return files;
}
