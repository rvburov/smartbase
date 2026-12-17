import { tokens } from './tokens.js';
import { icons, icon } from './icons.js';
import { esc, sourceLink, field, comboGlyph } from './ui.js';

// Каталог системы дизайна: токены и компоненты теми же классами, что в разделах.
// Правка образца здесь меняет и экраны — стили общие (styles/components/).
export const foundationCatalog = [
  { id: 'colors', title: 'Цвета', source: 'Assets/Styles/Colors.axaml' },
  { id: 'typography', title: 'Шрифты', source: 'Assets/Styles/Typography.axaml' },
  { id: 'metrics', title: 'Размеры и радиусы', source: 'Assets/Styles/Controls.axaml' },
  { id: 'components', title: 'Компоненты главного окна', source: 'Assets/Styles/Controls.axaml' },
  { id: 'states', title: 'Состояния контролов', source: 'Assets/Styles/Controls.axaml' },
  { id: 'icons', title: 'Иконки', source: 'Assets/Styles/Icons.axaml' },
];

const row = (name, body, source = 'Assets/Styles/Controls.axaml') =>
  `<div class="sb-component-row" data-source="${esc(source)}"><span>${esc(name)}</span><div class="sb-component-examples">${body}</div></div>`;
const heading = text => `<h3 class="sb-catalog-heading">${esc(text)}</h3>`;
const cssColor = value => /^#[\da-f]{8}$/i.test(value) ? '#' + value.slice(3) + value.slice(1, 3) : value;
const swatch = value => `<i class="sb-catalog-swatch" style="background:${esc(value)}"></i>`;

// Кнопки и поля — разметка разделов (js/screens.js), чтобы образец не расходился с экраном.
const navButton = (name, label, attrs = '', style = '') =>
  `<button type="button" class="sb-nav-button" aria-label="${esc(label)}" title="${esc(label)}" ${attrs} ${style ? `style="${style}"` : ''}>${icon(name)}</button>`;
const textButton = (text, style = '') => `<button type="button" class="sb-text-button" ${style ? `style="${style}"` : ''}>${esc(text)}</button>`;
const combo = (value, width = 130, style = '') =>
  `<span class="sb-select-wrap" style="width:${width}px"><select class="sb-screen-select" aria-label="${esc(value)}" ${style ? `style="${style}"` : ''}><option>${esc(value)}</option></select>${comboGlyph()}</span>`;
const search = (style = '') => `<label class="sb-screen-search" ${style ? `style="${style}"` : ''}><input type="search" aria-label="Поиск" placeholder="Поиск..."></label>`;
const toggle = (label, on = false, disabled = false) =>
  `<input class="sb-settings-toggle" type="checkbox" role="switch" aria-label="${esc(label)}" ${on ? 'checked' : ''} ${disabled ? 'disabled' : ''}>`;

function colors() {
  const table = (head, rows) => `<table class="sb-catalog-table"><thead><tr>${head.map(name => `<th>${name}</th>`).join('')}</tr></thead><tbody>${rows.join('')}</tbody></table>`;
  const value = text => text ? swatch(cssColor(text)) + `<span class="sb-catalog-value">${esc(text)}</span>` : '<span class="sb-catalog-muted">как в программе</span>';
  // Пипетка правит цвет той темы, в чьей колонке стоит.
  const edit = (key, theme, text) => text ? `${swatch(cssColor(text))}<label class="sb-catalog-value"><input class="sb-token-color" type="color" value="${esc(cssColor(text).slice(0, 7))}" aria-label="${esc(key)}: ${theme === 'light' ? 'светлая' : 'темная'} тема" data-color-token="${esc(key)}" data-color-theme="${theme}"> ${esc(text)}</label>` : value('');
  const resources = table(['Светлая', 'Темная', 'Сейчас в программе', 'Токен', 'Назначение', 'Источник'], tokens.palette.map(item =>
    `<tr data-token="${esc(item.key)}"><td>${edit(item.key, 'light', item.light)}</td><td>${edit(item.key, 'dark', item.dark)}</td><td>${value(item.value)}${item.programDark ? ' ' + value(item.programDark) : ''}</td>`
    + `<td><code>${esc(item.key)}</code></td><td>${esc(item.label === item.key ? '' : item.label)}</td><td>${esc(item.source.replace('Assets/Styles/', ''))}</td></tr>`));
  const extra = tokens.mockupOnly || {};
  const only = table(['Светлая', 'Темная', 'Переменная'], Object.keys(extra.light || {}).map(key =>
    `<tr data-token="${esc(key)}"><td>${value(extra.light[key])}</td><td>${value(extra.dark?.[key])}</td><td><code>--${esc(key)}</code></td></tr>`));
  const aliases = Object.entries(tokens.aliases || {}).map(([alias, key]) => `<code>--${esc(alias)}</code> → ${esc(key)}`).join('<br>');
  return `<p class="sb-catalog-note">Значения — <code>mockup/tokens/tokens.json</code>. У каждого цвета программы два значения — для светлой и темной темы (<code>Colors.axaml</code>). Пробный цвет макета пишется в <code>themes</code>, в программу его переносят <code>adopt</code> и <code>push</code>. Пипетка меняет цвет на время сеанса, правка насовсем — в tokens.json.</p>`
    + heading('Ресурсы программы') + resources
    + heading('Значения без своего ресурса в программе') + only
    + heading('Смысловые имена для стилей') + `<p class="sb-catalog-aliases">${aliases}</p>`;
}

function typography(entry) {
  return tokens.fontSizes.map(item => row(`${item.key}: ${item.value} — ${item.label}`, `<span style="font-size:var(--${esc(item.key)});${item.key === 'FontSizeMono' ? 'font-family:var(--font-mono)' : ''}">Аа Бб Вв · SmartBase · 0123456789</span>`, entry.source)).join('')
    + row('FontWeightNormal / FontWeightBold', '<span style="font-weight:var(--font-weight-normal)">Обычный текст</span><span style="font-weight:var(--font-weight-bold)">Полужирный текст</span>', entry.source)
    + row('FontFamilyBase', esc(tokens.values.FontFamilyBase), entry.source)
    + row('FontFamilyMono', `<span style="font-family:var(--font-mono)">${esc(tokens.values.FontFamilyMono)}</span>`, entry.source);
}

function metrics(entry) {
  const box = (label, style) => `<span class="sb-catalog-box" style="${style}">${esc(label)}</span>`;
  return heading('Радиусы') + tokens.radii.map(item => row(`${item.key}: ${item.value}`, box(item.cssValue, `border-radius:var(--${item.key})`), entry.source)).join('')
    + heading('Высоты и ширины') + tokens.metrics.map(item => row(`${item.key}: ${item.value} — ${item.label}`, `<span class="sb-catalog-bar" style="width:min(var(--${item.key}), 760px)"></span>`, item.source)).join('')
    + heading('Шаг отступов, найденный в разметке') + `<p class="sb-catalog-aliases">${tokens.spacing.map(item => `<code>--${esc(item.key)}</code> ${esc(item.value)}`).join(' · ')}</p>`;
}

function components() {
  const tree = `<div class="sb-catalog-sidebar"><div class="sb-tree-items">
    <button class="sb-tree-row sb-tree-db" aria-expanded="true"><span class="sb-tree-chevron">${icon('IconChevronDown', 16)}</span>${icon('IconDatabase')}<span>Демонстрационная база</span></button>
    <button class="sb-tree-row sb-tree-group" aria-expanded="true"><span class="sb-tree-chevron">${icon('IconChevronDown', 16)}</span>${icon('IconFolder')}<span>Рабочий проект</span></button>
    <button class="sb-tree-row sb-tree-collection sb-selected">${icon('IconCollection')}<span>Рабочие материалы</span></button>
    <button class="sb-tree-row sb-tree-collection">${icon('IconCollection')}<span>Справочник материалов</span></button></div></div>`;
  const list = `<div class="sb-catalog-sidebar"><nav class="sb-sidebar-options" aria-label="Пример списка">
    <button type="button" class="sb-sidebar-option sb-selected">${icon('IconSliders')}<span>Общее</span></button>
    <button type="button" class="sb-sidebar-option">${icon('IconSun')}<span>Оформление</span></button></nav></div>`;
  const pager = `<div class="sb-pager">${navButton('IconChevronsLeft', 'Первая страница', 'disabled')}${navButton('IconChevronLeft', 'Предыдущая страница', 'disabled')}<span>1 – 7 из 7</span>${navButton('IconChevronRight', 'Следующая страница', 'disabled')}${navButton('IconChevronsRight', 'Последняя страница', 'disabled')}</div>`;
  const scroll = `<div class="sb-catalog-scroll"><div></div></div>`;
  return row('Кнопка навбара · navbtn 30 × 30', navButton('IconPlus', 'Создать') + navButton('IconExpandAll', 'Развернуть') + navButton('IconPanelClose', 'Закрыть панель'))
    + row('Текстовая кнопка · 110 × 30', textButton('Сегодня') + textButton('Импорт'))
    + row('Выпадающий список · ComboBox', combo('Таблица') + combo('Неделя', 140), 'Assets/Styles/ComboBoxTheme.axaml')
    + row('Поиск · SearchInput', search(), 'Controls/Widgets/SearchInput.axaml')
    + row('Переключатель · ToggleSwitch', toggle('Включено', true) + toggle('Выключено') + toggle('Недоступно', false, true), 'Views/Settings/SettingsView.axaml')
    + row('Поле диалога · TextBox', field('Название', 'Рабочие материалы', 'text', 'style="width:240px"'), 'Assets/Styles/Controls.axaml')
    + row('Листание таблицы · FooterConstructor', pager, 'Controls/Components/Footer/FooterConstructor.axaml')
    + row('Дерево базы · SidebarTree', tree, 'Controls/Components/Sidebar/SidebarTree.axaml')
    + row('Список категорий · SidebarList', list, 'Controls/Components/Sidebar/SidebarList.axaml')
    + row('Полоса прокрутки · ScrollBar', scroll, 'Assets/Styles/Controls.axaml');
}

function states() {
  const hover = 'border-color:var(--accent);color:var(--accent)';
  return row('Обычное', navButton('IconPlus', 'Создать') + textButton('Сегодня') + combo('Таблица') + search())
    + row('Наведение: синеет рамка и значок', navButton('IconPlus', 'Создать', '', hover) + textButton('Сегодня', 'border-color:var(--accent)') + combo('Таблица', 130, 'border-color:var(--accent)'))
    + row('Фокус', search('border-color:var(--accent)') + combo('Таблица', 130, 'border-color:var(--accent)'))
    + row('Недоступно', navButton('IconChevronLeft', 'Назад', 'disabled') + navButton('IconChevronRight', 'Вперед', 'disabled'))
    + row('Выбрано в списке', `<div class="sb-catalog-sidebar"><nav class="sb-sidebar-options" aria-label="Выбор"><button type="button" class="sb-sidebar-option sb-selected">${icon('IconSliders')}<span>Общее</span></button></nav></div>`);
}

export function renderFoundation(id) {
  const entry = foundationCatalog.find(item => item.id === id);
  if (!entry) throw new Error('Неизвестный раздел компонентов: ' + id);
  const body = {
    colors, typography: () => typography(entry), metrics: () => metrics(entry), components, states,
    icons: () => `<div class="sb-icons-grid">${Object.keys(icons).map(name => `<div data-token="${esc(name)}">${icon(name, 18)}<span>${esc(name)}</span></div>`).join('')}</div>`,
  }[id]();
  return `<section class="sb-catalog sb-stage" data-source="${esc(entry.source)}" data-foundation="${esc(id)}"><h2>${esc(entry.title)}</h2>${body}<p class="sb-catalog-footnote">Каталог системы дизайна: образцы собраны из тех же классов и токенов, что и разделы. Источник: ${sourceLink(entry.source)}.</p></section>`;
}
