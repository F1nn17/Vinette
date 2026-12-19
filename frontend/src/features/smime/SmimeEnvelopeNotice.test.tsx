import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { vi } from 'vitest';
import type { MessageDetail } from '@/features/message/api';
import { SmimeError } from './errors';

const ring = {
  loading: false,
  address: 'bob@vinette.test',
  own: {} as object | undefined,
  isUnlocked: false,
};
const unlockSmime = vi.fn();
const decryptEnveloped = vi.fn();
const apiGet = vi.fn();

vi.mock('./identity', () => ({
  useSmime: () => ring,
  unlockedIdentityOf: () => undefined,
  unlockSmime: (...a: unknown[]) => unlockSmime(...a),
}));
vi.mock('./cms', () => ({ decryptEnveloped: (...a: unknown[]) => decryptEnveloped(...a) }));
vi.mock('@/shared/api/client', async (original) => ({
  ...(await original<typeof import('@/shared/api/client')>()),
  apiGet: (...a: unknown[]) => apiGet(...a),
}));

import { SmimeEnvelopeNotice } from './SmimeEnvelopeNotice';

const message = { id: 'M1', pgp: 'smime-encrypted', attachments: [] } as unknown as MessageDetail;
const mime = (text: string) =>
  new TextEncoder().encode(`Content-Type: text/plain; charset=utf-8\r\n\r\n${text}`);

function show() {
  const onOpened = vi.fn();
  render(
    <MemoryRouter>
      <SmimeEnvelopeNotice message={message} onOpened={onOpened} />
    </MemoryRouter>,
  );
  return onOpened;
}

beforeEach(() => {
  vi.clearAllMocks();
  ring.own = {};
  ring.isUnlocked = false;
  apiGet.mockResolvedValue({ kind: 'smime-encrypted', armored: btoa('DER'), mime: true });
  unlockSmime.mockResolvedValue({});
});

describe('SmimeEnvelopeNotice', () => {
  it('sends the reader to Settings when there is no identity', () => {
    ring.own = undefined;
    show();
    expect(screen.getByRole('link', { name: /добавьте удостоверение/ })).toHaveAttribute(
      'href',
      '/settings',
    );
  });

  it('opens the message with the password and shows the text', async () => {
    decryptEnveloped.mockResolvedValue(mime('Привет'));
    const onOpened = show();
    await userEvent.type(screen.getByLabelText('Пароль к удостоверению'), 'pw');
    await userEvent.click(screen.getByRole('button', { name: 'Открыть письмо' }));
    await waitFor(() => expect(onOpened).toHaveBeenCalled());
    expect(unlockSmime).toHaveBeenCalledWith('bob@vinette.test', 'pw');
    expect(String(onOpened.mock.calls[0]?.[0])).toContain('Привет');
    expect(await screen.findByText('Показан расшифрованный текст.')).toBeInTheDocument();
  });

  it.each([
    ['notForYou', /не для вашего удостоверения/],
    ['cannotDecrypt', /способ шифрования не поддерживается/],
  ] as const)('says why it cannot be opened: %s', async (kind, text) => {
    decryptEnveloped.mockRejectedValueOnce(new SmimeError(kind));
    show();
    await userEvent.type(screen.getByLabelText('Пароль к удостоверению'), 'pw');
    await userEvent.click(screen.getByRole('button', { name: 'Открыть письмо' }));
    expect(await screen.findByRole('alert')).toHaveTextContent(text);
  });

  it('tells a wrong password apart', async () => {
    unlockSmime.mockRejectedValueOnce(new SmimeError('badPassword'));
    show();
    await userEvent.type(screen.getByLabelText('Пароль к удостоверению'), 'no');
    await userEvent.click(screen.getByRole('button', { name: 'Открыть письмо' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Пароль не подошёл.');
  });
});
