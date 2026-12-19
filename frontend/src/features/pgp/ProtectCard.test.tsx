import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { vi } from 'vitest';
import type { SmimeRing } from '@/features/smime/identity';
import type { Keyring } from './keyring';
import { ProtectCard } from './ProtectCard';

const ring = (over: Partial<Keyring> = {}) =>
  ({ loading: false, own: { address: 'a' }, isUnlocked: false, ...over }) as Keyring;

const smimeRing = (over: Partial<SmimeRing> = {}) =>
  ({ loading: false, address: 'a', own: undefined, isUnlocked: false, ...over }) as SmimeRing;

function show(
  r: Keyring,
  value: { encrypt: boolean; sign: boolean; inline?: boolean; smime?: boolean } = {
    encrypt: false,
    sign: false,
  },
  missing: string[] = [],
  s: SmimeRing = smimeRing(),
) {
  const onChange = vi.fn();
  render(
    <MemoryRouter>
      <ProtectCard
        ring={r}
        smime={s}
        value={value}
        onChange={onChange}
        missing={missing}
        passphrase=""
        onPassphrase={vi.fn()}
        error={null}
      />
    </MemoryRouter>,
  );
  return onChange;
}

describe('ProtectCard', () => {
  it('sends the user to Settings when there is no key', () => {
    show(ring({ own: undefined }));
    expect(screen.getByRole('link', { name: /создайте свой ключ/ })).toHaveAttribute(
      'href',
      '/settings',
    );
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
  });

  it('turns encryption and signing on', async () => {
    const onChange = show(ring());
    await userEvent.click(screen.getByRole('checkbox', { name: 'Зашифровать' }));
    expect(onChange).toHaveBeenCalledWith({ encrypt: true, sign: false });
    await userEvent.click(screen.getByRole('checkbox', { name: 'Подписать' }));
    expect(onChange).toHaveBeenCalledWith({ encrypt: false, sign: true });
  });

  it('names recipients without a key, asks for the passphrase and says what is not hidden', () => {
    show(ring(), { encrypt: true, sign: false }, ['carol@vinette.test']);
    expect(screen.getByRole('alert')).toHaveTextContent('carol@vinette.test');
    expect(screen.getByLabelText('Пароль к вашему ключу')).toBeInTheDocument();
    expect(screen.getByText(/Тема и адреса не шифруются/)).toBeInTheDocument();
    expect(screen.getByText(/черновик не сохраняется/)).toBeInTheDocument();
  });

  it('offers the old inline form and says what each form protects', async () => {
    const onChange = show(ring(), { encrypt: true, sign: false });
    expect(screen.getByText(/Текст и вложения шифруются/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('checkbox', { name: /Встроенная форма/ }));
    expect(onChange).toHaveBeenCalledWith({ encrypt: true, sign: false, inline: true });
  });

  it('says that only the text is encrypted in the inline form', () => {
    show(ring(), { encrypt: true, sign: false, inline: true } as never);
    expect(screen.getByText(/Вложения не шифруются/)).toBeInTheDocument();
  });

  it('does not ask for the passphrase when the key is already open', () => {
    show(ring({ isUnlocked: true }), { encrypt: false, sign: true });
    expect(screen.queryByLabelText('Пароль к вашему ключу')).not.toBeInTheDocument();
  });

  describe('with a certificate for mail', () => {
    const cert = smimeRing({ own: { address: 'a' } as SmimeRing['own'] });

    it('offers only a signature when there is a certificate but no key', async () => {
      const onChange = show(ring({ own: undefined }), { encrypt: false, sign: false }, [], cert);
      expect(screen.queryByRole('checkbox', { name: 'Зашифровать' })).not.toBeInTheDocument();
      await userEvent.click(screen.getByRole('checkbox', { name: 'Подписать удостоверением' }));
      expect(onChange).toHaveBeenCalledWith({ encrypt: false, sign: true, smime: true });
    });

    it('asks for the password of the certificate while it is locked', () => {
      show(ring({ own: undefined }), { encrypt: false, sign: true, smime: true }, [], cert);
      expect(screen.getByLabelText('Пароль к удостоверению')).toBeInTheDocument();
      expect(screen.getByText(/Текст остаётся открытым/)).toBeInTheDocument();
    });

    it('lets a signature by the key be swapped for the certificate, but not an encrypted message', async () => {
      const onChange = show(ring(), { encrypt: false, sign: true }, [], cert);
      await userEvent.click(screen.getByRole('checkbox', { name: 'Подписать удостоверением' }));
      expect(onChange).toHaveBeenCalledWith({
        encrypt: false,
        sign: true,
        smime: true,
        inline: false,
      });
    });

    it('does not offer the certificate for an encrypted message', () => {
      show(ring(), { encrypt: true, sign: true }, [], cert);
      expect(
        screen.queryByRole('checkbox', { name: 'Подписать удостоверением' }),
      ).not.toBeInTheDocument();
    });

    it('turns the certificate off when the key is asked to encrypt', async () => {
      const onChange = show(ring(), { encrypt: false, sign: true, smime: true }, [], cert);
      expect(screen.queryByRole('checkbox', { name: /Встроенная форма/ })).not.toBeInTheDocument();
      await userEvent.click(screen.getByRole('checkbox', { name: 'Зашифровать' }));
      expect(onChange).toHaveBeenCalledWith({ encrypt: true, sign: true, smime: false });
    });
  });
});
