import { tokens } from './tokens.js';
import { icons, icon } from './icons.js';
import { esc, sourceLink, field, toggle } from './ui.js';

export const foundationCatalog = [
  { id: 'colors', title: 'Цвета', source: 'Assets/Styles/Colors.axaml' },
  { id: 'typography', title: 'Шрифты', source: 'Assets/Styles/Typography.axaml' },
  { id: 'components', title: 'Кнопки и поля', source: 'Assets/Styles/Controls.axaml' },
  { id: 'states', title: 'Состояния контролов', source: 'Assets/Styles/Controls.axaml' },
  { id: 'icons', title: 'Иконки', source: 'Assets/Styles/Icons.axaml' },
];
const row = (name, body, source = 'Assets/Styles/Controls.axaml') => `<div class="sb-component-row" data-source="${esc(source)}"><span>${esc(name)}</span><div class="sb-component-examples">${body}</div></div>`;
const button = (text, extra = '') => `<button class="sb-button ${extra}" type="button">${esc(text)}</button>`;
export function renderFoundation(id) {
  const entry = foundationCatalog.find(item => item.id === id);
  if (!entry) throw new Error('Неизвестный раздел компонентов: ' + id);
  let body;
  if (id === 'colors') body = `<div class="sb-palette-grid">${tokens.palette.map(item => `<label class="sb-swatch" data-token="${esc(item.key)}"><i style="background:var(--${esc(item.key)})"></i><span>${esc(item.key)}<br><input class="sb-token-color" type="color" value="${esc(item.value)}" aria-label="${esc(item.key)}" data-color-token="${esc(item.key)}"> ${esc(item.value)}</span></label>`).join('')}</div>`;
  if (id === 'typography') body = tokens.fontSizes.map(item => row(`${item.key}: ${item.value}`, `<span style="font-size:var(--${esc(item.key)});${item.key === 'FontSizeMono' ? 'font-family:var(--font-mono)' : ''}">Аа Бб Вв · SmartBase · 0123456789</span>`, entry.source)).join('')
    + row('FontWeightNormal / FontWeightBold', '<span style="font-weight:400">Обычный текст</span><span style="font-weight:600">Полужирный текст</span>', entry.source)
    + row('FontFamilyBase', esc(tokens.values.FontFamilyBase), entry.source)
    + row('FontFamilyMono', `<span style="font-family:var(--font-mono)">${esc(tokens.values.FontFamilyMono)}</span>`, entry.source);
  if (id === 'components') body = row('Button.dialog · 110 × 30', button('Сохранить') + button('Отмена'))
    + row('Button.accent / Button.danger', button('Создать', 'accent') + button('Удалить', 'danger'))
    + row('TextBox · 240 × 30', field('Название', 'Рабочие материалы', 'text', 'style="width:240px"'))
    + row('ComboBox · 240 × 30', '<select class="sb-select" style="width:240px"><option>Таблица</option><option>Карточки</option></select>')
    + row('ToggleSwitch', toggle('Уведомления календаря', true) + toggle('Фоновый режим'))
    + row('CheckBox', '<label><input type="checkbox" checked> Показывать в календаре</label>', 'Controls/Widgets/AppCheckBox.axaml')
    + row('SearchInput · 240 × 32', `<label style="display:flex;align-items:center;gap:8px;width:240px;height:32px;border:1px solid var(--border);border-radius:8px;background:var(--surface-2);padding:0 10px">${icon('IconSearch',16)}<input aria-label="Поиск" placeholder="Поиск…" style="border:0;outline:0;background:transparent;min-width:0;width:100%"></label>`, 'Controls/Widgets/SearchInput.axaml')
    + row('Дата / время', '<input class="sb-input" value="03.12.2026" aria-label="Дата" style="height:34px;width:180px"><input class="sb-input" value="09:00" aria-label="Время" style="height:34px;width:120px">', 'Controls/Widgets/DateField.axaml');
  if (id === 'states') body = row('Обычное состояние', button('Сохранить') + '<input class="sb-input" value="Название коллекции" aria-label="Обычное поле">')
    + row('Наведение', '<button class="sb-button" style="border-color:var(--accent)">Сохранить</button>')
    + row('Фокус', '<input class="sb-input" value="Название коллекции" aria-label="Поле с фокусом" style="border-color:var(--accent)">')
    + row('Недоступно', '<button class="sb-button" disabled>Сохранить</button><input class="sb-input" value="Название коллекции" aria-label="Недоступное поле" disabled>')
    + row('Отмечено / снято', '<label><input type="checkbox" checked> Показывать в календаре</label><label><input type="checkbox"> Показывать в календаре</label>');
  if (id === 'icons') body = `<div class="sb-icons-grid">${Object.keys(icons).map(name => `<div data-token="${esc(name)}">${icon(name,18)}<span>${esc(name)}</span></div>`).join('')}</div>`;
  return `<section class="sb-catalog sb-stage" style="display:block;height:auto;min-height:813px" data-source="${esc(entry.source)}" data-foundation="${esc(id)}"><h2>${esc(entry.title)}</h2>${body}<p style="margin-top:24px;color:var(--muted);font-size:10px">Каталог ресурсов и контролов. Компоновка этого листа служит для редактирования образцов. Источник: ${sourceLink(entry.source)}.</p></section>`;
}
