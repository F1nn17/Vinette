import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider, useLocation } from 'react-router';
import { AccountMenu, type AccountMenuProps } from './AccountMenu';

function Where() {
  return <output data-testid="where">{useLocation().pathname}</output>;
}

function show(props: Partial<AccountMenuProps> = {}) {
  const router = createMemoryRouter(
    [
      {
        path: '*',
        element: (
          <>
            <AccountMenu address="alice@vinette.test" {...props} />
            <Where />
          </>
        ),
      },
    ],
    { initialEntries: ['/mail/inbox'] },
  );
  render(<RouterProvider router={router} />);
}

const button = () => screen.getByRole('button', { name: /Меню аккаунта/u });

describe('AccountMenu', () => {
  it('opens on the button: the current account is marked, then Settings and Sign out', async () => {
    const user = userEvent.setup();
    show({ onSignOut: () => undefined });

    await user.click(button());

    const menu = screen.getByRole('menu', { name: 'Аккаунт' });
    expect(button()).toHaveAttribute('aria-expanded', 'true');
    expect(menu).toContainElement(
      screen.getByRole('menuitemradio', { name: /alice@vinette.test/ }),
    );
    expect(screen.getByRole('menuitemradio')).toHaveAttribute('aria-checked', 'true');
    expect(screen.getAllByRole('menuitem').map((i) => i.textContent)).toEqual([
      'Настройки',
      'Выйти',
      'Выйти на всех устройствах',
    ]);
  });

  it('puts the focus on the first item and moves it with the arrow keys, Home and End, round the ends', async () => {
    const user = userEvent.setup();
    show({ onSignOut: () => undefined });

    await user.click(button());
    expect(screen.getByRole('menuitem', { name: 'Настройки' })).toHaveFocus();

    await user.keyboard('{ArrowDown}');
    expect(screen.getByRole('menuitem', { name: 'Выйти' })).toHaveFocus();
    await user.keyboard('{ArrowDown}');
    expect(screen.getByRole('menuitem', { name: 'Выйти на всех устройствах' })).toHaveFocus();
    await user.keyboard('{ArrowDown}');
    expect(screen.getByRole('menuitem', { name: 'Настройки' })).toHaveFocus();
    await user.keyboard('{ArrowUp}');
    expect(screen.getByRole('menuitem', { name: 'Выйти на всех устройствах' })).toHaveFocus();
    await user.keyboard('{Home}');
    expect(screen.getByRole('menuitem', { name: 'Настройки' })).toHaveFocus();
    await user.keyboard('{End}');
    expect(screen.getByRole('menuitem', { name: 'Выйти на всех устройствах' })).toHaveFocus();
  });

  it('closes on Escape and gives the focus back to the button', async () => {
    const user = userEvent.setup();
    show();

    await user.click(button());
    await user.keyboard('{Escape}');

    expect(screen.queryByRole('menu')).toBeNull();
    expect(button()).toHaveFocus();
    expect(button()).toHaveAttribute('aria-expanded', 'false');
  });

  it('closes on a click outside and on the button again', async () => {
    const user = userEvent.setup();
    show();

    await user.click(button());
    await user.click(document.body);
    expect(screen.queryByRole('menu')).toBeNull();

    await user.click(button());
    await user.click(button());
    expect(screen.queryByRole('menu')).toBeNull();
  });

  it('signs out from the menu, and closes it', async () => {
    const user = userEvent.setup();
    const onSignOut = vi.fn();
    const onNavigate = vi.fn();
    show({ onSignOut, onNavigate });

    await user.click(button());
    await user.click(screen.getByRole('menuitem', { name: 'Выйти' }));

    expect(onSignOut).toHaveBeenCalledOnce();
    expect(onSignOut).toHaveBeenCalledWith();
    expect(onNavigate).toHaveBeenCalledOnce();
    expect(screen.queryByRole('menu')).toBeNull();
  });

  it('signs out on all devices from the menu, and closes it', async () => {
    const user = userEvent.setup();
    const onSignOut = vi.fn();
    show({ onSignOut });

    await user.click(button());
    await user.click(screen.getByRole('menuitem', { name: 'Выйти на всех устройствах' }));

    expect(onSignOut).toHaveBeenCalledExactlyOnceWith(true);
    expect(screen.queryByRole('menu')).toBeNull();
  });

  it('leads to the settings, and closes the menu', async () => {
    const user = userEvent.setup();
    show();

    await user.click(button());
    await user.click(screen.getByRole('menuitem', { name: 'Настройки' }));

    expect(screen.getByTestId('where')).toHaveTextContent('/settings');
    expect(screen.queryByRole('menu')).toBeNull();
  });

  it('has no "Sign out" when there is no session to end', async () => {
    const user = userEvent.setup();
    show();

    await user.click(button());

    expect(screen.queryByRole('menuitem', { name: 'Выйти' })).toBeNull();
  });

  it('on the rail is a round button with the initials, named by the address, with the same menu', async () => {
    const user = userEvent.setup();
    show({ variant: 'rail', onSignOut: () => undefined });

    expect(button()).toHaveAttribute('title', 'alice@vinette.test');
    expect(button()).toHaveTextContent('A');

    await user.click(button());

    expect(screen.getAllByRole('menuitem')).toHaveLength(3);
  });

  describe('with connected mailboxes', () => {
    const switcher = (over: Partial<NonNullable<AccountMenuProps['switcher']>> = {}) => ({
      primary: 'alice@vinette.test',
      accounts: [{ handle: 'h1', address: 'bob@vinette.test' }],
      active: null as string | null,
      canAdd: true,
      onSwitch: vi.fn(),
      onAdd: vi.fn(),
      onDisconnect: vi.fn(),
      ...over,
    });

    it('lists the main and the connected mailboxes, marks the shown one and switches on a click', async () => {
      const user = userEvent.setup();
      const s = switcher();
      show({ switcher: s });

      await user.click(button());
      const [main, other] = screen.getAllByRole('menuitemradio');
      expect(main).toHaveAttribute('aria-checked', 'true');
      expect(other).toHaveAttribute('aria-checked', 'false');
      expect(other).toHaveAccessibleName('bob@vinette.test');

      await user.click(other!);

      expect(s.onSwitch).toHaveBeenCalledWith('h1');
      expect(screen.queryByRole('menu')).toBeNull();
    });

    it('marks the connected mailbox when it is the shown one and goes back to the main on a click', async () => {
      const user = userEvent.setup();
      const s = switcher({ active: 'h1' });
      show({ switcher: s });

      await user.click(button());
      const [main, other] = screen.getAllByRole('menuitemradio');
      expect(other).toHaveAttribute('aria-checked', 'true');
      await user.click(main!);

      expect(s.onSwitch).toHaveBeenCalledWith(null);
    });

    it('offers "Add a mailbox" only while there is room, and disconnects by the cross', async () => {
      const user = userEvent.setup();
      const s = switcher();
      show({ switcher: s });

      await user.click(button());
      await user.click(screen.getByRole('menuitem', { name: 'Добавить ящик' }));
      expect(s.onAdd).toHaveBeenCalled();

      await user.click(button());
      await user.click(screen.getByRole('menuitem', { name: 'Отключить ящик bob@vinette.test' }));
      expect(s.onDisconnect).toHaveBeenCalledWith('h1');
    });

    it('has no "Add a mailbox" when no more can be added, and keys reach every row', async () => {
      const user = userEvent.setup();
      show({ switcher: switcher({ canAdd: false }) });

      await user.click(button());

      expect(screen.queryByRole('menuitem', { name: 'Добавить ящик' })).toBeNull();
      expect(screen.getAllByRole('menuitemradio')[0]).toHaveFocus();
      await user.keyboard('{ArrowDown}');
      expect(screen.getAllByRole('menuitemradio')[1]).toHaveFocus();
    });
  });
});
