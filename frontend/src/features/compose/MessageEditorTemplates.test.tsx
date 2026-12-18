import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { MemoryRouter } from 'react-router';
import { EMPTY_BODY, type ComposeBody } from './editor-text';
import { MessageEditor } from './MessageEditor';

const templates = [
  { id: 'r1', name: 'Thanks', text: 'Thank you!\nBest' },
  { id: 'r2', name: 'Markup', text: '<b>not bold</b> & <script>x</script>' },
];

function Harness({ initial = EMPTY_BODY, seen }: { initial?: ComposeBody; seen: ComposeBody[] }) {
  const [value, setValue] = useState(initial);
  return (
    <MemoryRouter>
      <MessageEditor
        value={value}
        templates={templates}
        onChange={(v) => {
          setValue(v);
          seen.push(v);
        }}
      />
    </MemoryRouter>
  );
}

describe('MessageEditor templates', () => {
  it('puts the template where the cursor is in a formatted body', async () => {
    const seen: ComposeBody[] = [];
    render(<Harness seen={seen} />);
    await userEvent.click(await screen.findByRole('textbox', { name: 'Текст письма' }));
    await userEvent.keyboard('Hi. ');

    await userEvent.click(screen.getByRole('button', { name: 'Шаблон' }));
    await userEvent.click(screen.getByRole('button', { name: 'Thanks' }));

    expect(seen.at(-1)!.text).toBe('Hi. Thank you!\nBest');
    expect(screen.queryByRole('button', { name: 'Thanks' })).not.toBeInTheDocument();
  });

  it('takes the template as text, never as markup', async () => {
    const seen: ComposeBody[] = [];
    render(<Harness seen={seen} />);
    await userEvent.click(await screen.findByRole('textbox', { name: 'Текст письма' }));

    await userEvent.click(screen.getByRole('button', { name: 'Шаблон' }));
    await userEvent.click(screen.getByRole('button', { name: 'Markup' }));

    const body = screen.getByRole('textbox', { name: 'Текст письма' });
    expect(body.querySelector('b, script')).toBeNull();
    expect(seen.at(-1)!.text).toBe('<b>not bold</b> & <script>x</script>');
    expect(seen.at(-1)!.html).not.toContain('<script');
  });

  it('puts the template in place of the selection in plain text', async () => {
    const seen: ComposeBody[] = [];
    render(<Harness initial={{ plain: true, html: '', text: 'Hello XXX world' }} seen={seen} />);
    const area = screen.getByRole('textbox', { name: 'Текст письма' }) as HTMLTextAreaElement;
    area.focus();
    area.setSelectionRange(6, 9);

    await userEvent.click(screen.getByRole('button', { name: 'Шаблон' }));
    await userEvent.click(screen.getByRole('button', { name: 'Thanks' }));

    expect(seen.at(-1)!.text).toBe('Hello Thank you!\nBest world');
  });

  it('closes the list on Escape', async () => {
    render(<Harness seen={[]} />);
    await userEvent.click(await screen.findByRole('button', { name: 'Шаблон' }));
    expect(screen.getByRole('button', { name: 'Thanks' })).toBeInTheDocument();

    await userEvent.keyboard('{Escape}');

    expect(screen.queryByRole('button', { name: 'Thanks' })).not.toBeInTheDocument();
  });
});
