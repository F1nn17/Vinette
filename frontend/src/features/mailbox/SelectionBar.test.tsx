import { render, screen } from '@testing-library/react';
import { SelectionBar } from './SelectionBar';

const props = {
  count: 2,
  allSelected: false,
  capped: false,
  onSelectAll: () => {},
  onClear: () => {},
  onAction: () => {},
};

describe('SelectionBar', () => {
  it('offers the actions on messages of a folder that can be changed', () => {
    render(<SelectionBar {...props} folderRole="inbox" />);

    for (const name of ['В архив', 'В спам', 'Удалить', 'Отметить прочитанными']) {
      expect(screen.getByRole('button', { name })).toBeInTheDocument();
    }
  });

  it('offers none of them in a folder that cannot be changed, only the count, "select all" and "clear" (VIN-256)', () => {
    render(
      <SelectionBar {...props} readOnly labels={{ open: false, onToggle: () => {}, menu: null }} />,
    );

    for (const name of ['В архив', 'В спам', 'Удалить', 'Отметить прочитанными', 'Метки']) {
      expect(screen.queryByRole('button', { name })).not.toBeInTheDocument();
    }
    expect(screen.getByRole('button', { name: 'Выбрать все' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Снять выбор' })).toBeInTheDocument();
  });
});
