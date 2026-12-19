import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { vi } from 'vitest';
import type { MessageDetail } from '@/features/message/api';

const ring = {
  loading: false,
  address: 'bob@vinette.test',
  own: { address: 'bob@vinette.test', fingerprint: 'AB', privateKey: 'p', publicKey: 'q' } as
    object | undefined,
  isUnlocked: false,
  publicKeys: [],
  keysFor: vi.fn(() => [{ armored: 'ALICE-PUBLIC' }]),
};
const unlockOwn = vi.fn(() => Promise.resolve({}));
const decryptMessage = vi.fn();
const verifyCleartext = vi.fn();
const verifyDetached = vi.fn();
const apiGet = vi.fn();

vi.mock('./keyring', () => ({
  useKeyring: () => ring,
  unlockOwn: (...a: unknown[]) => unlockOwn(...(a as [])),
  unlockedKeyOf: () => undefined,
}));
vi.mock('./crypto', async (original) => ({
  ...(await original<typeof import('./crypto')>()),
  decryptMessage: (...a: unknown[]) => decryptMessage(...a),
  verifyCleartext: (...a: unknown[]) => verifyCleartext(...a),
  verifyDetached: (...a: unknown[]) => verifyDetached(...a),
}));
vi.mock('@/shared/api/client', async (original) => ({
  ...(await original<typeof import('@/shared/api/client')>()),
  apiGet: (...a: unknown[]) => apiGet(...a),
}));

import { PgpError } from './crypto';
import { PgpNotice, SmimeNotice } from './PgpNotice';

const message = (over: Partial<MessageDetail> = {}) =>
  ({
    id: 'M1',
    pgp: 'encrypted',
    from: { name: 'Alice', address: 'alice@vinette.test' },
    attachments: [],
    ...over,
  }) as MessageDetail;

function show(m: MessageDetail, onOpened = vi.fn()) {
  render(
    <MemoryRouter>
      <PgpNotice message={m} onOpened={onOpened} />
    </MemoryRouter>,
  );
  return onOpened;
}

beforeEach(() => {
  vi.clearAllMocks();
  ring.own = { address: 'bob@vinette.test' };
  ring.isUnlocked = false;
  apiGet.mockResolvedValue({ kind: 'encrypted', armored: 'ARMOR', signedText: null, mime: false });
});

describe('PgpNotice', () => {
  it('asks for the passphrase, decrypts in the browser and shows the text as escaped HTML', async () => {
    decryptMessage.mockResolvedValue({ text: '<b>Hi</b>\nthere', signature: 'good' });
    const opened = show(message());
    await userEvent.type(screen.getByLabelText('Пароль к вашему ключу'), 'secret phrase');
    await userEvent.click(screen.getByRole('button', { name: 'Расшифровать' }));

    await waitFor(() => expect(opened).toHaveBeenCalledWith('&lt;b&gt;Hi&lt;/b&gt;<br>there'));
    expect(unlockOwn).toHaveBeenCalledWith('bob@vinette.test', 'secret phrase');
    expect(decryptMessage).toHaveBeenCalledWith('ARMOR', expect.anything(), ['ALICE-PUBLIC']);
    expect(await screen.findByText(/Подпись верна: письмо от Alice/)).toBeInTheDocument();
    expect(screen.queryByLabelText('Пароль к вашему ключу')).not.toBeInTheDocument();
  });

  it('lists the files of a PGP/MIME message and saves one as an anonymous download', async () => {
    const entity = [
      'Content-Type: multipart/mixed; boundary="B"',
      '',
      '--B',
      'Content-Type: text/plain',
      '',
      'Hello <i>there</i>',
      '--B',
      'Content-Type: text/html',
      'Content-Disposition: attachment; filename="page.html"',
      'Content-Transfer-Encoding: base64',
      '',
      'PHNjcmlwdD4x',
      '--B--',
    ].join('\r\n');
    apiGet.mockResolvedValue({ kind: 'encrypted', armored: 'ARMOR', signedText: null, mime: true });
    decryptMessage.mockResolvedValue({
      text: entity,
      bytes: new TextEncoder().encode(entity),
      signature: 'none',
    });
    const created: Blob[] = [];
    vi.stubGlobal('URL', {
      ...URL,
      createObjectURL: (b: Blob) => (created.push(b), 'blob:x'),
      revokeObjectURL: vi.fn(),
    });
    const clicked: { download: string; href: string }[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
      this: HTMLAnchorElement,
    ) {
      clicked.push({ download: this.download, href: this.href });
    });
    const opened = show(message());
    await userEvent.type(screen.getByLabelText('Пароль к вашему ключу'), 'secret phrase');
    await userEvent.click(screen.getByRole('button', { name: 'Расшифровать' }));

    await waitFor(() => expect(opened).toHaveBeenCalledWith('Hello &lt;i&gt;there&lt;/i&gt;'));
    expect(await screen.findByText('Расшифрованные вложения')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: /page\.html/ }));

    expect(clicked).toEqual([{ download: 'page.html', href: 'blob:x' }]);
    expect(created[0]!.type).toBe('application/octet-stream'); // never opened as a page, whatever it says it is
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('says so when the passphrase does not fit', async () => {
    unlockOwn.mockRejectedValueOnce(new PgpError('badPassphrase'));
    const opened = show(message());
    await userEvent.type(screen.getByLabelText('Пароль к вашему ключу'), 'wrong');
    await userEvent.click(screen.getByRole('button', { name: 'Расшифровать' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Пароль не подошёл.');
    expect(opened).not.toHaveBeenCalled();
  });

  it('says so when the message is not for the key', async () => {
    decryptMessage.mockRejectedValue(new PgpError('cannotDecrypt'));
    show(message());
    await userEvent.type(screen.getByLabelText('Пароль к вашему ключу'), 'x');
    await userEvent.click(screen.getByRole('button', { name: 'Расшифровать' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Не получилось расшифровать');
  });

  it('tells the reader to make a key when there is none', () => {
    ring.own = undefined;
    show(message());
    expect(screen.getByRole('link', { name: /создайте или добавьте свой ключ/ })).toHaveAttribute(
      'href',
      '/settings',
    );
    expect(screen.queryByRole('button', { name: 'Расшифровать' })).not.toBeInTheDocument();
  });

  it('warns that search cannot see encrypted text', () => {
    show(message());
    expect(screen.getByText(/Поиск не видит текст зашифрованных писем/)).toBeInTheDocument();
  });

  it('checks a cleartext signature without a passphrase', async () => {
    apiGet.mockResolvedValue({ kind: 'signed', armored: 'SIGNED', signedText: null, mime: false });
    verifyCleartext.mockResolvedValue({ text: 'Signed text', signature: 'bad' });
    const opened = show(message({ pgp: 'signed' }));
    await userEvent.click(screen.getByRole('button', { name: 'Проверить подпись' }));
    await waitFor(() => expect(opened).toHaveBeenCalledWith('Signed text'));
    expect(await screen.findByText(/Подпись не сходится/)).toBeInTheDocument();
  });

  it('checks a detached signature and leaves the body as the server showed it', async () => {
    apiGet.mockResolvedValue({ kind: 'signed', armored: 'SIG', signedText: 'text', mime: true });
    verifyDetached.mockResolvedValue('unknown');
    const opened = show(message({ pgp: 'signed' }));
    await userEvent.click(screen.getByRole('button', { name: 'Проверить подпись' }));
    expect(await screen.findByText(/нет открытого ключа отправителя/)).toBeInTheDocument();
    expect(opened).not.toHaveBeenCalled();
  });
});

describe('SmimeNotice', () => {
  const show2 = (signature: MessageDetail['signature']) =>
    render(<SmimeNotice message={message({ signature })} />);

  it('shows nothing for a message without a signature check', () => {
    const { container } = show2(null);
    expect(container).toBeEmptyDOMElement();
  });

  it('confirms a good signature of the sender', () => {
    show2({
      status: 'valid',
      signerName: 'Alice',
      signerAddress: 'alice@vinette.test',
      addressMatches: true,
    });
    expect(screen.getByRole('status')).toHaveTextContent(
      'Подпись проверена: письмо подписал Alice alice@vinette.test.',
    );
  });

  it("does not confirm the sender when the certificate is somebody else's", () => {
    show2({
      status: 'valid',
      signerName: 'Eve',
      signerAddress: 'eve@x.test',
      addressMatches: false,
    });
    expect(screen.getByRole('status')).toHaveTextContent('Это не подтверждает отправителя');
  });

  it.each([
    ['untrusted', 'подписавшему нет доверия'],
    ['invalid', 'могли изменить после подписи'],
  ])('warns about a %s signature', (status, text) => {
    show2({ status, signerName: null, signerAddress: null, addressMatches: false });
    expect(screen.getByRole('status')).toHaveTextContent(text);
  });
});
