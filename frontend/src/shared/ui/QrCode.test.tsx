import { render, screen } from '@testing-library/react';
import { QrCode } from './QrCode';

describe('QrCode', () => {
  it('draws the code as one picture with a name, in the colors of a code and not of the theme', () => {
    render(<QrCode value="otpauth://totp/x?secret=ABC" label="Code for the app" />);

    const picture = screen.getByRole('img', { name: 'Code for the app' });
    expect(picture).toHaveClass('bg-qr-bg');
    expect(picture.querySelector('path')).toHaveClass('fill-qr-fg');
    expect(picture.querySelector('path')?.getAttribute('d')).toMatch(/^M4 4h7v1h-7z/);
    // 29 modules (version 3) and the quiet zone on each side
    expect(picture).toHaveAttribute('viewBox', '0 0 37 37');
  });

  it('draws nothing for a text that does not fit', () => {
    render(<QrCode value={'x'.repeat(300)} label="Code" />);

    expect(screen.queryByRole('img')).toBeNull();
  });
});
