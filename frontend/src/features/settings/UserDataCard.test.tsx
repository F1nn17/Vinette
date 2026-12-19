import { render, screen } from '@testing-library/react';
import { UserDataCard, USER_DATA_URL } from './UserDataCard';

describe('UserDataCard', () => {
  it('offers the file as a download of the data address', () => {
    render(<UserDataCard />);

    const link = screen.getByRole('link', { name: /Скачать мои настройки/ });
    expect(link).toHaveAttribute('href', USER_DATA_URL);
    expect(link).toHaveAttribute('download');
    expect(screen.queryByRole('heading')).toBeNull();
  });

  it('says what is in the file and what is not', () => {
    render(<UserDataCard />);

    expect(screen.getByText(/Пароля, самих ключей и писем в нём нет/)).toBeInTheDocument();
  });

  it('can carry its own heading', () => {
    render(<UserDataCard withHeading />);

    expect(screen.getByRole('heading', { name: 'Ваши настройки' })).toBeInTheDocument();
  });
});
