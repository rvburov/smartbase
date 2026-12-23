import { icon } from './icons.js';
import { esc, comboGlyph } from './ui.js';
import { records as seedRecords, settingsCategories, profileCategories, profileRows, extensions } from './data.js';
import { renderSettings, bindSettings, settingValue } from './settings.js';

// Размеры, порядок и подписи: исходные AXAML. Данные — из UiCatalog/DemoWorkspace.
const clone = value => JSON.parse(JSON.stringify(value));
const state = {
  records: clone(seedRecords), selected: 1, collection: 'Рабочие материалы', collectionView: 'Таблица',
  viewProperties: { 'Список': ['status', 'date'], 'Карточки': ['status', 'date'] },
  preview: false, hideEmpty: false, treeSelection: null, treeOpen: {constructor:true, calendar:false, tasks:false}, expandedAll: {constructor:false,calendar:false,tasks:false}, databaseOpen: true, sort: 0, enabledCollections: {calendar:true,tasks:true},
  calendarDate: new Date(2026, 11, 3), calendarView: 'Месяц', calendarDiagramScale:0, calendarDiagramExpanded:false,
  taskFilter: 'Все задачи', taskView: 'Список', taskGroupOpen: true,
  profile: { LastNameBox: 'Иванов', FirstNameBox: 'Алексей', MiddleNameBox: 'Сергеевич', DepartmentBox: 'Проектный отдел', PositionBox: 'Ведущий специалист' },
  usersOpen: false, historyEmpty: false,
};
const source = path => `data-source="${esc(path)}"`;
const act = (name, extra = '') => `data-sb-action="${name}" ${extra}`;
const smallButton = (name, label, attrs = '', extra = '') => `<button type="button" class="sb-nav-button ${extra}" aria-label="${esc(label)}" title="${esc(label)}" ${attrs}>${icon(name)}</button>`;
const textButton = (text, attrs = '', extra = '') => `<button type="button" class="sb-text-button ${extra}" ${attrs}>${esc(text)}</button>`;
const select = (label, options, selected, attrs = '', width = 130) => `<span class="sb-select-wrap" style="width:${width}px"><select class="sb-screen-select" aria-label="${esc(label)}" ${attrs}>${options.map(item => `<option ${item === selected ? 'selected' : ''}>${esc(item)}</option>`).join('')}</select>${comboGlyph()}</span>`;
const search = (label, value, attrs = '') => `<label class="sb-screen-search"><input type="search" aria-label="${esc(label)}" placeholder="Поиск..." value="${esc(value)}" ${attrs}></label>`;
const heading = (text, attrs = '') => `<h1 class="sb-screen-heading" ${attrs}>${esc(text)}</h1>`;
const navbar = (title, actions = '', attrs = '', titleAttrs = '') => `<header class="sb-screen-navbar" ${attrs}>${heading(title,titleAttrs)}<div class="sb-navbar-actions">${actions}</div></header>`;
const status = (root, message) => root.dispatchEvent(new CustomEvent('prototype:status', { detail: message, bubbles: true }));
const settingsId = name => name === 'settings' ? 'general' : name.replace(/^settings-/, '');
const profileId = name => name === 'profile' ? 'general' : name.replace(/^profile-/, '');
const extensionId = name => name === 'extensions' ? extensions[0].id : name.replace(/^extensions-/, '');
const calendarViews = [['schedule','Расписание','ListView.axaml'],['journal','Журнал','JournalView.axaml'],['day','День','DayView.axaml'],['week','Неделя','WeekView.axaml'],['month','Месяц','MonthView.axaml'],['year','Год','YearView.axaml'],['diagram','Диаграмма','DiagramView.axaml']];
export const recordById = id => state.records.find(row => row.id === id);
// «Сохранить HTML» уносит записи с правками отдельно от снимка полей (js/app.js): их значения живут здесь.
export const recordData = () => clone(state.records);
export function loadRecordData(rows) { if (Array.isArray(rows) && rows.length) state.records = clone(rows); }
// Дерево конструктора: база, ее группа и коллекции. Записи макета лежат в первой коллекции.
const databaseName = 'Демонстрационная база', groupName = 'Рабочий проект';
const collectionNames = ['Рабочие материалы', 'Справочник материалов'];
// Общий поиск с полосы заголовка (js/titlebar.js) читает живые данные и открывает найденное.
export const liveData = () => [{ name: databaseName, groups: [{ name: groupName, collections: collectionNames.map(name => {
  const own = name === collectionNames[0];
  return { name, properties: own ? tableColumns : [], records: own ? state.records : [] };
}) }] }];
// Найденное выделено так же, как щелчком. Запись — в своей коллекции (строка таблицы, списка или
// карточка) и на странице записи, коллекция — строкой дерева. Ответ — экран вида коллекции.
export function selectRecord(id) { if (recordById(id)) { state.selected = id; state.collection = collectionNames[0]; state.treeSelection = null; } }
export function selectCollection(name) {
  state.databaseOpen = true;
  state.treeOpen.constructor = true;
  state.treeSelection = null;
  if (name) state.collection = name;
  return 'screen/' + viewScreen(state.collectionView);
}
// Группа раскрыта и выделена строкой дерева, как узел, выбранный щелчком с Ctrl: открытая коллекция
// остается открытой. Обычный щелчок по дереву возвращает выделение к открытой коллекции.
export function selectGroup(name) {
  selectCollection(null);
  state.treeSelection = { type: 'group', name };
  return 'screen/' + viewScreen(state.collectionView);
}
// Общий поиск открывает найденную запись там, где пользователь: событие — в календаре на его дате (вид
// календаря прежний), задачу — в списке задач. Ответ: { route } — куда перейти; { hidden } — запись
// там скрыта выключенной коллекцией или отбором задач: она откроется в конструкторе, а отбор не
// меняется; null — запись не событие или не задача. Своих полей поиска у календаря и задач нет: ищет
// общий поиск на полосе заголовка.
export function showInCalendar(id, here = '') {
  const row = recordById(id), date = row && recordDate(row);
  if (!date) return null;
  if (!state.enabledCollections.calendar) return { hidden: 'В календаре коллекция записи выключена: запись открыта в конструкторе.' };
  state.calendarDate = date;
  const view = calendarViews.find(item => item[1] === state.calendarView)?.[0] || 'month';
  return { route: here.startsWith('screen/calendar') ? here : view === 'month' ? 'screen/calendar' : 'screen/calendar-' + view, date };
}
export function showInTasks(id) {
  const row = recordById(id);
  if (!row || !String(row.executor || '').trim()) return null;
  if (!state.enabledCollections.tasks) return { hidden: 'В задачах коллекция записи выключена: запись открыта в конструкторе.' };
  if (!visibleTasks().includes(row)) return { hidden: `Задача скрыта отбором «${state.taskFilter}»: запись открыта в конструкторе, отбор не изменен.` };
  state.taskGroupOpen = true;
  return { route: 'screen/tasks' };
}
const treeSelected = (type, name) => state.treeSelection ? state.treeSelection.type === type && state.treeSelection.name === name : type === 'collection' && state.collection === name;
const selectedRecord = () => state.records.find(row => row.id === state.selected) || state.records[0];

export const screenCatalog = [
  { id: 'constructor', title: 'Конструктор — таблица', source: 'Views/ConstructorDb/ConstructorControllerView.axaml', caller: 'Views/MainWindow.axaml.cs' },
  { id: 'constructor-record', title: 'Конструктор — страница записи', source: 'Views/ConstructorDb/RecordPageView.axaml', caller: 'Views/ConstructorDb/ConstructorControllerView.axaml.cs' },
  { id: 'constructor-list', title: 'Конструктор — список', source: 'Views/ConstructorDb/ConstructorListView.axaml', caller: 'Views/ConstructorDb/ConstructorControllerView.axaml.cs' },
  { id: 'constructor-cards', title: 'Конструктор — карточки', source: 'Views/ConstructorDb/ConstructorListView.axaml', caller: 'Views/ConstructorDb/ConstructorControllerView.axaml.cs' },
  { id: 'calendar', title: 'Календарь — месяц', source: 'Views/ConstructorDb/Calendar/MonthView.axaml', caller: 'Views/ConstructorDb/Calendar/CalendarControllerView.axaml.cs' },
  { id: 'calendar-week', title: 'Календарь — неделя', source: 'Views/ConstructorDb/Calendar/WeekView.axaml', caller: 'Views/ConstructorDb/Calendar/CalendarControllerView.axaml.cs' },
  ...calendarViews.filter(item=>!['month','week'].includes(item[0])).map(([id,title,file])=>({id:`calendar-${id}`,title:`Календарь — ${title.toLowerCase()}`,source:`Views/ConstructorDb/Calendar/${file}`,caller:'Views/ConstructorDb/Calendar/CalendarControllerView.axaml.cs'})),
  { id: 'tasks', title: 'Задачи', source: 'Views/Tasks/TaskListView.axaml', caller: 'Views/Tasks/TasksControllerView.axaml.cs' },
  ...settingsCategories.map(([id, title]) => ({ id: id === 'general' ? 'settings' : `settings-${id}`, title: `Настройки — ${title}`, source: 'Views/Settings/SettingsView.axaml', caller: 'Settings/SettingsRegistry.cs' })),
  ...profileCategories.map(([id, title]) => ({ id: id === 'general' ? 'profile' : `profile-${id}`, title: `Профиль — ${title}`, source: 'Views/Profile/ProfileView.axaml', caller: 'Views/Profile/ProfileView.axaml.cs' })),
  ...extensions.map((item, index) => ({ id: index ? `extensions-${item.id}` : 'extensions', title: item.name, source: item.source, caller: 'Extensions/ExtensionRegistry.cs' })),
];

export function renderSidebar(name) {
  if (name.startsWith('settings')) return listSidebar('Настройки', settingsCategories, settingsId(name), 'settings', 'Settings/SettingsRegistry.cs');
  if (name.startsWith('profile')) return listSidebar('Профиль', profileCategories, profileId(name), 'profile', 'Views/Profile/ProfileView.axaml.cs');
  if (name.startsWith('extensions')) return listSidebar('Расширения', extensions.map(item => [item.id, item.name, 'IconBlocks']), extensionId(name), 'extensions', 'Extensions/ExtensionRegistry.cs');
  const constructor = name.startsWith('constructor');
  const treeKey = constructor ? 'constructor' : name.startsWith('calendar') ? 'calendar' : 'tasks';
  const expanded = state.treeOpen[treeKey];
  return `<div class="sb-tree-sidebar" ${source('Controls/Components/Sidebar/SidebarTree.axaml')}>
    <div class="sb-tree-toolbar">${smallButton('IconPlus', 'Создать', 'data-dialog="create-item"')}${smallButton(state.expandedAll[treeKey] ? 'IconCollapseAll' : 'IconExpandAll', state.expandedAll[treeKey] ? 'Свернуть все' : 'Развернуть все', act('tree-expand'))}${smallButton(state.sort === 2 ? 'IconSortDesc' : 'IconSortAsc', ['Сортировка по имени', 'А → Я', 'Я → А'][state.sort], act('tree-sort'))}${constructor ? '' : smallButton('IconSquareCheck', 'Выбрать все коллекции', act('tree-check'))}${smallButton('IconDownload', 'Импорт/Экспорт', 'data-dialog="import-standard"')}</div>
    <div class="sb-tree-scroll"><div class="sb-tree-items">
      <button class="sb-tree-row sb-tree-db" ${act('database-expand')} aria-expanded="${state.databaseOpen}"><span class="sb-tree-chevron">${icon(state.databaseOpen ? 'IconChevronDown' : 'IconChevronRight', 16)}</span>${icon('IconDatabase')}<span>${esc(databaseName)}</span></button>
      ${state.databaseOpen ? `<button class="sb-tree-row sb-tree-group ${constructor && treeSelected('group', groupName) ? 'sb-selected' : ''}" ${act('group-expand', `data-name="${esc(groupName)}"`)} aria-expanded="${expanded}"><span class="sb-tree-chevron">${icon(expanded ? 'IconChevronDown' : 'IconChevronRight', 16)}</span>${icon('IconFolder')}<span>${esc(groupName)}</span></button><div class="sb-tree-collections" ${expanded ? '' : 'hidden'}>${collectionRows(constructor)}</div>` : ''}
    </div></div>
  </div>`;
}
function collectionRows(constructor) {
  const names = [...collectionNames];
  if (state.sort === 2) names.reverse();
  return names.map(name => `<button class="sb-tree-row sb-tree-collection ${constructor && treeSelected('collection', name) ? 'sb-selected' : ''}" ${act('collection', `data-name="${esc(name)}"`)}>${icon('IconCollection')}<span>${esc(name)}</span></button>`).join('');
}
function listSidebar(title, items, active, prefix, path) {
  return `<div class="sb-list-sidebar" ${source('Controls/Components/Sidebar/SidebarList.axaml')}><header class="sb-sidebar-title">${esc(title)}</header><nav class="sb-sidebar-options" aria-label="${esc(title)}" ${source(path)}>${items.map(([id, title, key], index) => `<button type="button" class="sb-sidebar-option ${id === active ? 'sb-selected' : ''}" data-view="${prefix === 'extensions' ? (index ? `${prefix}-${id}` : prefix) : id === 'general' ? prefix : `${prefix}-${id}`}" ${id === active ? 'aria-current="page"' : ''}>${icon(key)}<span>${esc(title)}</span></button>`).join('')}</nav></div>`;
}

export function renderScreen(name) {
  if (name.startsWith('constructor')) {
    // Экран каталога задает вид коллекции. Страница записи открывается поверх того вида, из которого ее позвали.
    if (name !== 'constructor-record') state.collectionView = collectionViews.find(item => item[0] === name)?.[1] || 'Таблица';
    return renderConstructor(name === 'constructor-record');
  }
  if (name.startsWith('calendar')) return renderCalendar(calendarViews.find(item => item[0] === (name === 'calendar' ? 'month' : name.slice(9)))?.[1] || 'Месяц');
  if (name === 'tasks') return renderTasks();
  if (name.startsWith('settings')) {
    const category = settingsId(name), title = settingsCategories.find(item => item[0] === category)?.[1] || 'Общее';
    let actions = '';
    if (category === 'database') actions = select('Добавить базу данных', ['Добавить базу данных', 'Новая база данных', 'Подключить базу данных'], 'Добавить базу данных', 'data-sb-setting-db', 220);
    if (category === 'shortcuts') actions = search('Поиск сочетаний клавиш', '', 'data-shortcut-search-input');
    return `<section class="sb-screen sb-settings-screen ${category === 'guide' ? 'sb-guide-screen' : ''}" ${source('Views/Settings/SettingsView.axaml')}>${navbar(title, actions, source('Controls/Components/Navbar/NavbarSettings.axaml'))}${renderSettings(category)}${category === 'guide' ? '<span class="sb-guide-grip" aria-hidden="true"><i></i><i></i><i></i></span>' : ''}</section>`;
  }
  if (name.startsWith('profile')) return renderProfile(profileId(name));
  if (name.startsWith('extensions')) return renderExtension(extensionId(name));
  return '';
}

// Конструктор: таблица, список, карточки и правая страница записи.
const tableColumns = [
  ['title', 'Название', 'IconFieldText', 'Текст'], ['code', 'Обозначение', 'IconFieldText', 'Текст'], ['status', 'Статус', 'IconFieldStatus', 'Статус'], ['count', 'Количество', 'IconFieldNumber', 'Число'], ['date', 'Дата', 'IconCalendarDate', 'Дата'], ['files', 'Файлы', 'IconFieldFile', 'Файл'], ['executor', 'Исполнитель', 'IconUser', 'Пользователь'], ['assigner', 'Назначил', 'IconUser', 'Пользователь'], ['description', 'Описание', 'IconFieldText', 'Текст'],
];
function tableRows() {
  return state.records.map((row, index) => `<tr data-record-id="${row.id}" class="${state.selected === row.id ? 'sb-current-record' : ''}"><td class="sb-number-cell"><button type="button" ${act('open-record', `data-id="${row.id}"`)} aria-label="Открыть запись ${esc(row.title)}">${index + 1}</button></td>${tableColumns.map(([key]) => `<td class="${key === 'count' ? 'sb-number-value' : ''}">${key === 'files' ? `<button class="sb-file-cell" ${act('files', `data-id="${row.id}"`)}><span class="${row.files.length ? 'sb-file-link' : 'sb-empty-file'}">${row.files.length ? esc(row.files.join(', ')) : 'Выбрать файл...'}</span>${icon('IconFieldFile', 16)}</button>` : `<input class="sb-cell-input" aria-label="${esc(tableColumns.find(col => col[0] === key)[1])}: ${esc(row.title)}" data-cell="${key}" data-id="${row.id}" value="${esc(key === 'date' && row.time ? row.date + ' ' + row.time + ' - ' + String(Number(row.time.slice(0,2)) + 1).padStart(2,'0') + ':00' : row[key])}" readonly>`}</td>`).join('')}</tr>`).join('');
}
function renderTable() {
  return `<div class="sb-constructor-table-scroll" ${source('Controls/DrawnGrid/GridSurface.cs')}><table class="sb-constructor-table"><colgroup><col style="width:36px">${tableColumns.map(() => '<col style="width:160px">').join('')}</colgroup><thead><tr><th class="sb-number-cell">№</th>${tableColumns.map(([key, title, image], i) => `<th><button type="button" class="sb-column-heading ${i === 0 ? 'sb-primary-column' : ''}" ${act('column', `data-column="${key}"`)}>${icon(image, 16)}<span>${title}</span>${icon('IconChevronDown', 12)}</button></th>`).join('')}</tr></thead><tbody>${tableRows()}<tr class="sb-add-row"><td><button type="button" aria-label="Добавить запись" ${act('add-record')}>${icon('IconPlus', 16)}</button></td>${tableColumns.map(() => '<td></td>').join('')}</tr></tbody></table></div>`;
}
// Виды коллекции: экран каталога и пункт списка «Вид коллекции».
const collectionViews = [['constructor', 'Таблица'], ['constructor-list', 'Список'], ['constructor-cards', 'Карточки']];
const viewScreen = view => collectionViews.find(item => item[1] === view)?.[0] || 'constructor';
// Список и карточки: название показано всегда, остальные свойства отмечаются окном в навбаре.
// Остальное задают «Настройки → Конструктор базы данных»: сколько свойств можно отметить («Свойств
// в строке списка», «Размер карточки»), плотность и чередование строк, описание под названием,
// пустые значения на карточке, подписи свойств.
const defaultViewProperties = ['status', 'date'];
const listDensity = { 'Компактная': 28, 'Стандартная': 36, 'Просторная': 44 };
const cardSizes = {
  'Маленькая': { width: 180, titleLines: 1, limit: 2, descriptionLines: 1 },
  'Средняя': { width: 220, titleLines: 2, limit: 3, descriptionLines: 1 },
  'Большая': { width: 300, titleLines: 2, limit: 6, descriptionLines: 3 },
};
const cardSize = () => cardSizes[settingValue('ConstructorCardSizeCombo')] || cardSizes['Средняя'];
const propertyLimit = () => state.collectionView === 'Карточки' ? cardSize().limit : settingValue('ConstructorListPropertiesCombo') === 'До 5' ? 5 : 3;
// Описание под названием в списке стоит на своем месте: отдельным столбцом его тогда не выбрать.
const descriptionUnder = () => state.collectionView === 'Список' && settingValue('ConstructorListDescriptionToggle');
const viewOptions = () => tableColumns.filter(([key]) => key !== 'title' && !(key === 'description' && descriptionUnder()));
// Порядок — как у столбцов таблицы, а не как выбирали. При меньшем пределе видны первые по этому
// порядку, а выбор хранится целиком: предел вернули — вернулись и свойства.
const shownProperties = () => viewOptions().filter(([key]) => (state.viewProperties[state.collectionView] || []).includes(key)).slice(0, propertyLimit());
const chosenProperties = () => shownProperties().map(([key]) => key);
const labelled = () => settingValue('ConstructorPropertyLabelsCombo') === 'Название свойства';
const listWidths = { code: 96, status: 160, count: 72, date: 176, files: 88, executor: 176, assigner: 176, description: 240 };
const statusTone = value => value === 'Выполнено' ? 'done' : value === 'В работе' ? 'active' : 'planned';
const shortName = value => { const [last, ...rest] = String(value || '').trim().split(/\s+/).filter(Boolean); return last ? [last, ...rest.map(part => part[0] + '.')].join(' ') : ''; };
const plural = (count, one, few, many) => { const tens = count % 100, units = count % 10; return tens > 10 && tens < 20 ? many : units === 1 ? one : units > 1 && units < 5 ? few : many; };
const plainText = value => String(value || '').replace(/^\s*#.*$/gm, '').replace(/[*_`>|]+/g, ' ').replace(/^\s*(?:[-+]|\d+\.)\s+/gm, '').replace(/\s+/g, ' ').trim();
// Значение свойства в строке списка и на карточке. Перед ним значок типа или название свойства
// («Подписи свойств»). Пустое значение — пустая ячейка или текст empty (прочерк на карточке).
function viewValue(row, key, empty = '') {
  const value = row[key], [, title, image] = tableColumns.find(item => item[0] === key);
  const person = key === 'executor' || key === 'assigner';
  const text = key === 'date' ? [row.date, row.time].filter(Boolean).join(' ')
    : key === 'files' ? (row.files.length ? `${row.files.length} ${plural(row.files.length, 'файл', 'файла', 'файлов')}` : '')
    : key === 'description' ? plainText(value) : person ? shortName(value) : value;
  if (!text && !empty) return '';
  // У двух свойств-пользователей одна иконка: различает их название, и при подписях-значках тоже.
  const lead = labelled() ? `<span class="sb-view-key">${esc(title)}:</span>`
    : person ? `<span class="sb-view-key">${esc(title)}</span>` : key === 'status' ? '' : icon(image, 14);
  const body = !text ? `<span class="sb-view-text sb-view-empty">${esc(empty)}</span>`
    : key === 'status' ? `<span class="sb-view-status sb-view-${statusTone(text)}">${esc(text)}</span>` : `<span class="sb-view-text">${esc(text)}</span>`;
  return lead + body;
}
function renderList() {
  const shown = shownProperties(), under = descriptionUnder();
  // Высота строки одна на все: плотность из настроек, описание под названием добавляет 14.
  const height = (listDensity[settingValue('ConstructorListDensityCombo')] || 28) + (under ? 14 : 0);
  // Подпись-название расширяет столбец примерно на свою длину; у пользователей она уже учтена.
  const width = ([key, title]) => listWidths[key] + (labelled() && key !== 'executor' && key !== 'assigner' ? title.length * 7 + 12 : 0);
  // Узкая панель (открыта страница записи) сначала сжимает название до 140, затем свойства до 64.
  const columns = ['minmax(140px,1fr)', ...shown.map(item => `minmax(64px,${width(item)}px)`)].join(' ');
  const heading = row => under ? `<span class="sb-list-heading"><span class="sb-list-title">${esc(row.title)}</span><span class="sb-list-description">${esc(plainText(row.description))}</span></span>` : `<span class="sb-list-title">${esc(row.title)}</span>`;
  return `<div class="sb-constructor-list ${settingValue('ConstructorListStripesToggle') ? 'sb-list-stripes' : ''}" style="--list-columns:${columns};--list-row:${height}px" ${source('Views/ConstructorDb/ConstructorListView.axaml')}>${state.records.map(row => `<button type="button" class="sb-constructor-list-row ${state.selected === row.id ? 'sb-current-record' : ''}" data-record-id="${row.id}" ${act('open-record', `data-id="${row.id}"`)}>${heading(row)}${shown.map(([key]) => `<span class="sb-view-cell" data-view-property="${key}">${viewValue(row, key)}</span>`).join('')}</button>`).join('')}<button type="button" class="sb-constructor-list-add" ${act('add-record')}>${icon('IconPlus', 16)}<span>Новая запись</span></button></div>`;
}
// Высота карточки одна на все и известна заранее — по размеру и отмеченным свойствам: рамка и поля 26,
// строка названия 18, перед свойствами отступ 10, свойство — строка 22 через 6, описание в N строк —
// N × 18 + 4. По ней программа считает, какие карточки на экране, и создает только их, как строки списка.
const cardHeight = (size, keys) => 26 + size.titleLines * 18 + (keys.length ? 10 + keys.reduce((sum, key) => sum + (key === 'description' ? size.descriptionLines * 18 + 4 : 22), 0) + (keys.length - 1) * 6 : 0);
function renderCards() {
  const size = cardSize(), keys = chosenProperties();
  const empty = settingValue('ConstructorCardEmptyCombo') === 'Показывать прочерк' ? '—' : '';
  const properties = row => keys.map(key => { const value = viewValue(row, key, empty); return value ? `<span class="sb-view-cell" data-view-property="${key}">${value}</span>` : ''; }).join('');
  const style = `--card-height:${cardHeight(size, keys)}px;--card-width:${size.width}px;--card-title-lines:${size.titleLines};--card-description-lines:${size.descriptionLines}`;
  return `<div class="sb-constructor-cards" style="${style}" ${source('Views/ConstructorDb/ConstructorControllerView.axaml')}>${state.records.map(row => `<button type="button" class="sb-constructor-card ${state.selected === row.id ? 'sb-current-record' : ''}" data-record-id="${row.id}" ${act('open-record', `data-id="${row.id}"`)}><span class="sb-card-title">${esc(row.title)}</span><span class="sb-card-properties">${properties(row)}</span></button>`).join('')}<button type="button" class="sb-constructor-card-add" ${act('add-record')}>${icon('IconPlus', 16)}<span>Новая запись</span></button></div>`;
}
// Кнопка в навбаре списка и карточек: какие свойства показывать. Правка видна сразу.
function renderPropertyPicker() {
  const chosen = chosenProperties(), limit = propertyLimit(), full = chosen.length >= limit;
  const label = state.collectionView === 'Карточки' ? 'Свойства на карточке' : 'Свойства в списке';
  const option = ([key, title, image]) => { const on = chosen.includes(key); return `<label class="sb-view-property"><input type="checkbox" data-sb-view-property="${key}" ${on ? 'checked' : ''} ${!on && full ? 'disabled' : ''}>${icon(image, 16)}<span>${title}</span></label>`; };
  return `<span class="sb-view-properties"><button type="button" class="sb-nav-button" aria-label="${label}" title="${label}" aria-haspopup="dialog" aria-expanded="false" ${act('view-properties')}>${icon('IconSliders')}</button><div class="sb-view-properties-menu" role="dialog" aria-label="${label}" hidden><header class="sb-view-properties-head"><strong>${label}</strong><span data-view-properties-count>${chosen.length} из ${limit}</span></header><label class="sb-view-property sb-view-property-fixed"><input type="checkbox" checked disabled>${icon('IconFieldText', 16)}<span>Название</span><small>всегда</small></label>${viewOptions().map(option).join('')}<footer class="sb-view-properties-foot"><span>Можно выбрать до ${limit}</span><button type="button" class="sb-view-properties-reset" ${act('view-properties-reset')}>Сбросить</button></footer></div></span>`;
}
function renderCollectionBody() {
  return state.collectionView === 'Список' ? renderList() : state.collectionView === 'Карточки' ? renderCards() : renderTable();
}
function renderConstructor(open) {
  const view = state.collectionView;
  const actions = select('Вид коллекции', collectionViews.map(item => item[1]), view, 'data-sb-collection-view', 130) + (view === 'Таблица' ? '' : renderPropertyPicker()) + smallButton(open ? 'IconArrowRightToLine' : 'IconArrowLeftFromLine', open ? 'Скрыть страницу записи' : 'Показать страницу записи', `data-view="${open ? viewScreen(view) : 'constructor-record'}"`);
  return `<section class="sb-screen sb-constructor-screen ${open ? 'sb-record-open' : ''}" ${source('Views/ConstructorDb/ConstructorControllerView.axaml')}><div class="sb-collection-pane">${navbar(state.collection, actions, source('Controls/Components/Navbar/NavbarConstructor.axaml'), 'data-sb-title="collection" tabindex="0"')}<div class="sb-collection-content">${renderCollectionBody()}</div><footer class="sb-constructor-footer" ${source('Controls/Components/Footer/FooterConstructor.axaml')}><div class="sb-pager">${smallButton('IconChevronsLeft', 'Первая страница', 'disabled')}${smallButton('IconChevronLeft', 'Предыдущая страница', 'disabled')}<span>1 – ${state.records.length} из ${state.records.length}</span>${smallButton('IconChevronRight', 'Следующая страница', 'disabled')}${smallButton('IconChevronsRight', 'Последняя страница', 'disabled')}</div></footer></div>${open ? renderRecordPane() : ''}</section>`;
}
function recordValue(row, key) {
  if (key === 'status') return select('Статус записи', ['Запланировано', 'В работе', 'Выполнено'], row.status, `data-record-field="status"`, 180);
  if (key === 'files') return `<button class="sb-record-files" ${act('files', `data-id="${row.id}"`)}><span class="${row.files.length ? 'sb-file-link' : 'sb-empty-file'}">${row.files.length ? esc(row.files.join(', ')) : 'Выбрать файл...'}</span>${icon('IconFieldFile', 16)}</button>`;
  if (key === 'executor' || key === 'assigner') return select(key === 'executor' ? 'Исполнитель записи' : 'Назначил', ['', 'Иванов Алексей Сергеевич', 'Петрова Мария Андреевна'], row[key], `data-record-field="${key}"`, 180);
  return `<input class="sb-property-input" data-record-field="${key}" aria-label="${esc(tableColumns.find(item => item[0] === key)?.[1])}" value="${esc(row[key])}" ${key === 'count' ? 'type="number" min="0"' : ''}>${key === 'date' ? icon('IconCalendarDate', 16) : ''}`;
}
function renderRecordPane() {
  const row = selectedRecord();
  return `<aside class="sb-record-pane" ${source('Views/ConstructorDb/RecordPageView.axaml')}>${navbar(row.title, smallButton('IconArrowLeftToLine', 'Развернуть страницу записи', act('record-expand')), source('Controls/Components/Navbar/NavbarPage.axaml'), 'data-sb-title="record" tabindex="0"')}<div class="sb-record-properties" ${source('Controls/DrawnGrid/PropertySurface.cs')}>${tableColumns.filter(([key]) => !(state.hideEmpty && !row[key])).map(([key, title, image]) => `<div class="sb-property-card" data-property="${key}"><span class="sb-property-label">${icon(image, 16)}<span>${title}</span></span><span class="sb-property-grip" aria-hidden="true"><i></i><i></i><i></i></span><span class="sb-property-value">${recordValue(row, key)}</span></div>`).join('')}<button class="sb-property-add" data-dialog="property-new">${icon('IconPlus', 16)}<span>Добавить свойство</span></button></div><div class="sb-record-divider"><span aria-hidden="true">•••</span></div><div class="sb-record-description"><div class="sb-property-crumb">Свойство ${icon('IconChevronRight', 14)} Описание</div>${state.preview ? `<div class="sb-markdown sb-record-markdown" data-record-markdown>${markdown(row.description)}</div>` : `<textarea class="sb-markdown-editor" aria-label="Описание записи" placeholder="Пишите в Markdown..." data-record-field="description">${esc(row.description)}</textarea>`}</div><footer class="sb-record-footer">${smallButton(state.preview ? 'IconCode' : 'IconPencil', state.preview ? 'Просмотр исходного текста' : 'Динамический просмотр', act('record-preview'))}${smallButton(state.hideEmpty ? 'IconEyeClosed' : 'IconEye', 'Скрывать пустые свойства', `${act('record-empty')} aria-pressed="${state.hideEmpty}"`)}</footer></aside>`;
}

// Календарь: размеры Month/WeekSurfaces сохранены, даты демонстрационные.
const weekDays = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'];
function monday(date) { const result = new Date(date); result.setDate(result.getDate() - (result.getDay() + 6) % 7); return result; }
function sameDay(a, b) { return a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate(); }
function recordDate(row) {const match=/^(\d{1,2})\.(\d{1,2})\.(\d{4})/.exec(row.date||'');return match?new Date(Number(match[3]),Number(match[2])-1,Number(match[1])):null;}
function calendarEvents(date) { return state.enabledCollections.calendar ? state.records.filter(row => recordDate(row) && sameDay(date,recordDate(row))) : []; }
function calendarTitle(view) {
  if (view === 'Журнал') return 'Все записи';
  if (view === 'День' || view === 'Расписание') return state.calendarDate.toLocaleDateString('ru-RU',{weekday:'long',day:'numeric',month:'long',year:'numeric'}).replace(/ г\.$/,'');
  if (view === 'Год') return String(state.calendarDate.getFullYear());
  if (view === 'Диаграмма' && state.calendarDiagramScale) { const span=[0,1,5,10][state.calendarDiagramScale], year=state.calendarDate.getFullYear();return span===1?String(year):`${year-year%span}–${year-year%span+span-1}`;}
  if (view === 'Неделя') {
    const start = monday(state.calendarDate), end = new Date(start); end.setDate(end.getDate() + 6);
    const mon = ['янв.', 'февр.', 'мар.', 'апр.', 'мая', 'июн.', 'июл.', 'авг.', 'сент.', 'окт.', 'нояб.', 'дек.'];
    return `${start.getDate()} ${mon[start.getMonth()]} – ${end.getDate()} ${mon[end.getMonth()]} ${end.getFullYear()}`;
  }
  return state.calendarDate.toLocaleDateString('ru-RU', { month: 'long', year: 'numeric' }).replace(/ г\.$/, '');
}
function calendarBar(row, extra = '') { return `<button type="button" class="sb-calendar-event ${extra}" data-calendar-open="${row.id}" data-calendar-select="${row.id}" data-record-id="${row.id}" title="${esc(row.title)}">${row.time ? `<span class="sb-event-time">${row.time} </span>` : ''}<strong>${esc(row.title)}</strong></button>`; }
function renderCalendar(view) {
  state.calendarView = view;
  return `<section class="sb-screen sb-calendar-screen" ${source('Views/ConstructorDb/Calendar/CalendarControllerView.axaml')}><header class="sb-screen-navbar sb-calendar-navbar" ${source('Controls/Components/Navbar/NavbarCalendar.axaml')}><div class="sb-calendar-nav">${smallButton('IconPlus', 'Новая запись', 'data-dialog="calendar-record"')}${textButton('Сегодня', act('calendar-today'), 'sb-today-button')}${smallButton('IconArrowLeft', 'Предыдущий период', act('calendar-prev'))}${smallButton('IconArrowRight', 'Следующий период', act('calendar-next'))}</div>${heading(calendarTitle(view), view === 'Расписание' ? `style="color:${sameDay(state.calendarDate,new Date(2026,11,3))?'var(--accent)':state.calendarDate<new Date(2026,11,3)?'var(--muted)':'var(--text)'}"` : '')}<div class="sb-navbar-actions">${select('Вид календаря', ['Расписание', 'Журнал', 'День', 'Неделя', 'Месяц', 'Год', 'Диаграмма'], view, 'data-sb-calendar-view', 140)}</div></header>${view === 'Неделя' ? renderWeek() : view === 'Месяц' ? renderMonth() : `<div class="sb-calendar-extra-host" data-calendar-view="${calendarViews.find(item=>item[1]===view)?.[0]}">${renderCalendarExtra(view,{...state,records:state.enabledCollections.calendar?state.records:[]},{esc,icon,calendarEvents,calendarBar})}</div>`}</section>`;
}
function renderMonth() {
  const first = new Date(state.calendarDate.getFullYear(), state.calendarDate.getMonth(), 1), start = monday(first), today = new Date(2026, 11, 3);
  return `<div class="sb-month" data-calendar-view="month" ${source('Views/ConstructorDb/Calendar/MonthView.axaml')}><div class="sb-month-weekdays">${weekDays.map((day, i) => `<div class="${i > 4 ? 'sb-weekend' : ''}">${day}</div>`).join('')}</div><div class="sb-month-grid">${Array.from({ length: 42 }, (_, index) => { const date = new Date(start); date.setDate(start.getDate() + index); return `<div class="sb-month-cell ${date.getMonth() !== first.getMonth() ? 'sb-outside-month' : ''}" data-calendar-day="${date.toISOString().slice(0, 10)}"><button class="sb-day-number ${sameDay(date, today) ? 'sb-today-date' : ''}" ${act('calendar-day', `data-date="${date.toISOString()}"`)}>${date.getDate()}</button><div class="sb-month-events">${calendarEvents(date).map(row => calendarBar(row)).join('')}</div></div>`; }).join('')}</div></div>`;
}
function renderWeek() {
  const start = monday(state.calendarDate), dates = Array.from({ length: 7 }, (_, index) => { const date = new Date(start); date.setDate(start.getDate() + index); return date; });
  return `<div class="sb-week" data-calendar-view="week" ${source('Views/ConstructorDb/Calendar/WeekView.axaml')}><div class="sb-week-heading"><div></div>${dates.map((date, i) => `<div class="${sameDay(date, new Date(2026, 11, 3)) ? 'sb-week-today' : ''} ${i > 4 ? 'sb-weekend' : ''}">${weekDays[i]} ${date.getDate()}</div>`).join('')}<div></div></div><div class="sb-week-all-day"><span>весь день</span>${dates.map(date => `<div>${calendarEvents(date).filter(row => row.allDay).map(row => calendarBar(row)).join('')}</div>`).join('')}<div></div></div><div class="sb-week-scroll"><div class="sb-week-hours">${Array.from({ length: 24 }, (_, hour) => `<div style="top:${hour * 60}px">${String(hour).padStart(2, '0')}:00</div>`).join('')}</div><div class="sb-week-slots">${dates.map((date, i) => `<div class="sb-week-column ${i > 4 ? 'sb-weekend-column' : ''}" data-calendar-day="${date.toISOString().slice(0, 10)}">${calendarEvents(date).filter(row => !row.allDay).map(row => `<button class="sb-week-event" data-calendar-open="${row.id}" data-calendar-select="${row.id}" style="top:${Number(row.time.slice(0, 2)) * 60}px;height:60px"><strong>${esc(row.title)}</strong><span>${row.time} – ${String(Number(row.time.slice(0, 2)) + 1).padStart(2, '0')}:00</span></button>`).join('')}${sameDay(date, new Date(2026, 11, 3)) ? '<div class="sb-time-now" style="top:650px"></div>' : ''}</div>`).join('')}</div></div></div>`;
}

// Задачи: реальный TaskQuickEntry (создание без неиспользуемого TaskDialog).
const taskFilters = ['Все задачи', 'Сегодня', 'Мне назначено', 'Без срока', 'Просрочено', 'Запланировано', 'В работе', 'Выполнено'];
function visibleTasks() { return state.enabledCollections.tasks ? state.records.filter(row => {
  const date=recordDate(row), today=new Date(2026,11,3);
  return (state.taskFilter === 'Все задачи' || state.taskFilter === 'Мне назначено' || state.taskFilter === 'Сегодня' && date && sameDay(date,today) || state.taskFilter === 'Без срока' && !date || state.taskFilter === 'Просрочено' && date && date<today && row.status !== 'Выполнено' || row.status === state.taskFilter);
}).sort((a,b)=>(recordDate(a)?.getTime()??Number.MAX_SAFE_INTEGER)-(recordDate(b)?.getTime()??Number.MAX_SAFE_INTEGER)) : []; }
function dueLabel(row) { const date=recordDate(row); return date ? `${date.getDate()} ${['янв','фев','мар','апр','мая','июн','июл','авг','сен','окт','ноя','дек'][date.getMonth()]}${row.time ? `, ${row.time}` : ''}` : 'без даты'; }
function taskRemaining(row) { const date=recordDate(row);if(!date||row.status==='Выполнено')return '';const days=Math.round((date-new Date(2026,11,3))/86400000);return days<0?`Просрочено на ${-days} дн.`:days===0?'Сегодня':`Осталось ${days} дн.`; }
function taskCard(row) {
  const tone = row.status === 'Выполнено' ? 'done' : row.status === 'В работе' ? 'active' : 'planned';
  return `<article class="sb-task-card sb-task-${tone}" data-record-id="${row.id}" tabindex="0" role="button" aria-label="Изменить задачу ${esc(row.title)}" data-sb-task-edit><span class="sb-task-stripe"></span><div class="sb-task-text"><span class="sb-task-title">${esc(row.title)}</span><span class="sb-task-people">Исполнитель <b>${esc(row.executor)}</b> · Назначил <b>${esc(row.assigner)}</b></span></div><div class="sb-task-right"><span class="sb-task-due">${dueLabel(row)}</span><div class="sb-task-chips"><button class="sb-task-stage" ${act('task-stage', `data-id="${row.id}"`)} aria-label="Сменить стадию задачи ${esc(row.title)}">${esc(row.status)}</button>${taskRemaining(row) ? `<span class="sb-task-remaining ${recordDate(row) && recordDate(row)<new Date(2026,11,3) ? 'sb-overdue' : ''}">${taskRemaining(row)}</span>` : ''}</div></div></article>`;
}
function renderTasks() {
  const rows = visibleTasks(), done = rows.filter(row => row.status === 'Выполнено').length;
  const filter = `<span class="sb-task-filter"><span class="sb-task-filter-icon">${icon('IconSquareCheck')}</span><select class="sb-screen-select" aria-label="Фильтр задач" data-sb-task-filter>${taskFilters.map(item => `<option ${item === state.taskFilter ? 'selected' : ''}>${item}</option>`).join('')}</select><span class="sb-task-filter-count">${rows.length}</span>${comboGlyph()}</span>`;
  return `<section class="sb-screen sb-tasks-screen" ${source('Views/Tasks/TasksControllerView.axaml')}>${navbar('Задачи', filter + select('Вид задач', ['Список'], state.taskView, 'data-sb-task-view', 140), source('Controls/Components/Navbar/NavbarTasks.axaml'))}<div class="sb-tasks-body" ${source('Views/Tasks/TaskListView.axaml')}><form class="sb-task-quick" data-sb-task-quick><input class="sb-quick-title" name="title" aria-label="Название новой задачи" placeholder="Новая задача — название и Enter" autocomplete="off"><div class="sb-quick-controls"><label><span>Срок</span><span class="sb-quick-field sb-quick-date"><input name="date" aria-label="Срок новой задачи" placeholder="дд.мм.гггг" inputmode="numeric"><button type="button" aria-label="Выбрать дату задачи" ${act('quick-date')}>${icon('IconCalendarDate',16)}</button></span><span class="sb-quick-field sb-quick-time"><input name="time" value="18:00" aria-label="Время новой задачи" inputmode="numeric"><span>${icon('IconClock',16)}</span></span></label><label><span>Исполнитель</span>${select('Исполнитель новой задачи', ['Иванов Алексей Сергеевич', 'Петрова Мария Андреевна'], 'Иванов Алексей Сергеевич', 'name="executor"', 150)}</label><label><span>Коллекция</span>${select('Коллекция новой задачи', ['Рабочие материалы', 'Справочник материалов'], 'Рабочие материалы', 'name="collection"', 150)}</label><button class="sb-quick-add" type="submit">Добавить</button></div></form><div class="sb-task-list-scroll"><header class="sb-task-group-heading" ${rows.length ? '' : 'hidden'}><button ${act('task-group')} aria-expanded="${state.taskGroupOpen}">${icon(state.taskGroupOpen ? 'IconChevronDown' : 'IconChevronRight', 16)}<span>Рабочие материалы</span></button><div class="sb-task-progress"><span><i style="width:${rows.length ? done / rows.length * 100 : 0}%"></i></span><small>${done} из ${rows.length}</small></div></header><div class="sb-task-cards" ${state.taskGroupOpen ? '' : 'hidden'}>${rows.map(taskCard).join('')}</div>${rows.length ? '' : `<div class="sb-tasks-empty">${state.taskFilter!=='Все задачи'?'Нет задач: '+esc(state.taskFilter.toLowerCase()):!state.enabledCollections.tasks?'Отметьте коллекции в боковой панели':'Нет задач'}</div>`}</div></div></section>`;
}

// Общие данные, администрирование, опись секретов и история — четыре живых раздела ProfileView.
function settingRow(title, desc, control, extra = '') { return `<div class="sb-profile-setting-row"><div class="sb-profile-setting-copy"><div class="sb-profile-setting-title">${esc(title)}</div>${extra}${desc ? `<div class="sb-profile-setting-desc">${esc(desc)}</div>` : ''}</div><div class="sb-profile-setting-control">${control}</div></div>`; }
function renderProfile(category) {
  const title = profileCategories.find(item => item[0] === category)?.[1] || 'Общие данные';
  if (category === 'admin' && state.usersOpen) return renderUsers();
  const database = `<span class="sb-navbar-small">Базы данных</span>${select('База данных', ['Демонстрационная база'], 'Демонстрационная база', '', 220)}`;
  const actions = category === 'admin' || category === 'history' ? database + (category === 'history' ? smallButton('IconDownload', 'Выгрузить в CSV', act('history-export')) : '') : '';
  let content;
  if (category === 'admin') content = renderAdmin();
  else if (category === 'secrets') content = renderSecrets();
  else if (category === 'history') content = renderHistory();
  else content = `<div class="sb-profile-settings">${profileRows.map(row => settingRow(row.title, row.description, row.control === 'MachineNameText' ? '<div class="sb-machine-value"><span>SMARTBASE-DEMO</span><small>demo@SMARTBASE-DEMO</small></div>' : row.control === 'DisplayNameText' ? `<span data-profile-display-name>${esc(profileName())}</span>` : `<input class="sb-screen-input sb-profile-input" aria-label="${row.title}" data-profile-field="${row.control}" value="${esc(state.profile[row.control])}">`)).join('')}</div>`;
  return `<section class="sb-screen sb-profile-screen" ${source('Views/Profile/ProfileView.axaml')}>${navbar(title, actions, source('Controls/Components/Navbar/NavbarProfile.axaml'))}<div class="sb-profile-content">${content}</div></section>`;
}
function profileName() { return [state.profile.LastNameBox, state.profile.FirstNameBox, state.profile.MiddleNameBox].filter(Boolean).join(' ') || 'demo@SMARTBASE-DEMO'; }
function renderAdmin() {
  return `<div class="sb-profile-settings">${settingRow('Способ входа нового пользователя', 'Чем пользователь получает допуск при первом открытии базы. Хранится в базе, действует на всех машинах.', select('Способ входа нового пользователя', ['Подтверждение администратора', 'Вход по паролю'], 'Подтверждение администратора', '', 250))}${settingRow('Пароль базы данных', 'Требуется для входа по паролю.', textButton('Установить пароль', 'data-dialog="password-set"', 'sb-auto-button'), '<div class="sb-profile-setting-state">не установлен</div>')}${settingRow('Пользователи', 'Роли, допуск и права в базе и в коллекциях.', textButton('Открыть', act('users-open')), '<div class="sb-profile-setting-state">1 пользователь</div>')}${settingRow('Срок хранения истории изменений', 'Записи старше срока удаляются при открытии базы на любой машине.', select('Срок хранения истории изменений', ['Бессрочно', '3 месяца', '6 месяцев', '12 месяцев', '24 месяца'], 'Бессрочно', '', 180))}${settingRow('Очистить историю изменений', 'Разовое удаление записей за выбранный период. Необратимо.', select('Период очистки истории', ['Старше 1 месяца', 'Старше 3 месяцев', 'Старше 6 месяцев', 'Старше 12 месяцев', 'Весь журнал'], 'Старше 12 месяцев', '', 190) + textButton('Очистить', act('history-clear')))}</div>`;
}
function renderSecrets() {
  return `<div class="sb-profile-settings" ${source('Controls/Components/Security/SecretsView.cs')}><div class="sb-secret-row"><span class="sb-secret-icon">${icon('IconDatabase')}</span><div><div class="sb-profile-setting-title">Пароль базы SQLite «Демонстрационная база»</div><div class="sb-profile-setting-desc">не установлен</div><div class="sb-profile-setting-desc">Настройка: «Профиль → Панель администратора»</div><div class="sb-profile-setting-desc">Демонстрационная база.db</div></div><div class="sb-secret-actions">${smallButton('IconSettings', 'Установить пароль', 'data-dialog="password-set"')}</div></div></div>`;
}
const historyColumns = [['Пользователь', 'IconUser'], ['Действие', 'IconPencil'], ['Тип', 'IconBlocks'], ['Объект', 'IconFieldText'], ['Коллекция', 'IconCollection'], ['Дата и время', 'IconClock']];
function renderHistory() {
  return `<div class="sb-service-table-scroll" ${source('Views/Profile/ProfileHistoryTable.cs')}><table class="sb-service-table"><thead><tr>${historyColumns.map(([text, image]) => `<th>${icon(image, 16)}<span>${text}</span>${icon('IconChevronDown', 12)}</th>`).join('')}</tr></thead><tbody>${state.historyEmpty ? '' : state.records.map(row => `<tr><td>Иванов Алексей Сергеевич</td><td>Создание</td><td>Запись</td><td>${esc(row.title)}</td><td>Рабочие материалы</td><td>03.12.2026 10:00</td></tr>`).join('')}</tbody></table>${state.historyEmpty ? '<p class="sb-service-empty">Записей в журнале пока нет.</p>' : ''}</div>`;
}
function renderUsers() {
  const cols = [['Пользователь', 'IconUser', 250], ['Идентификатор', 'IconFieldText', 200], ['Роль', 'IconShieldUser', 170], ['Доступ', 'IconLock', 170], ['Просмотр коллекции', 'IconCollection', 210], ['Изменение коллекции', 'IconCollection', 210], ['Удаление коллекции', 'IconCollection', 210], ['Дублирование коллекции', 'IconCollection', 210], ['Создание коллекции', 'IconCollection', 210], ['Создание записи', 'IconBlocks', 210], ['Изменение записи', 'IconBlocks', 210], ['Удаление записи', 'IconBlocks', 210], ['Дублирование записи', 'IconBlocks', 210], ['Создание свойства', 'IconSliders', 210], ['Изменение свойства', 'IconSliders', 210], ['Удаление свойства', 'IconSliders', 210], ['Дублирование свойства', 'IconSliders', 210], ['Подключен','IconClock',150], ['Последняя активность','IconHistory',190], ['Удаление пользователя','IconTrash',210]];
  return `<section class="sb-screen sb-profile-screen" ${source('Views/Profile/ProfileAdminUsers.cs')}>${navbar('Пользователи', '<span class="sb-navbar-small">Базы данных</span>' + select('База прав пользователей', ['Демонстрационная база'], 'Демонстрационная база', '', 220) + '<span class="sb-navbar-small">Права</span>' + select('Область прав', ['Вся база данных', 'Рабочие материалы', 'Справочник материалов'], 'Вся база данных', '', 200) + smallButton('IconClose', 'Закрыть пользователей', act('users-close')))}<div class="sb-service-table-scroll"><table class="sb-service-table sb-users-table"><colgroup>${cols.map(col => `<col style="width:${col[2]}px">`).join('')}</colgroup><thead><tr>${cols.map(([text, image]) => `<th>${icon(image, 16)}<span>${text}</span>${icon('IconChevronDown', 12)}</th>`).join('')}</tr></thead><tbody><tr><td>Иванов Алексей Сергеевич (вы)</td><td>demo@SMARTBASE-DEMO</td><td>Администратор</td><td>Выдан</td>${cols.slice(4,17).map(() => '<td class="sb-permission-cell"><input type="checkbox" checked disabled aria-label="Право администратора"></td>').join('')}<td>03.12.2026</td><td>03.12.2026 10:00</td><td>${smallButton('IconTrash','Удаление пользователя','disabled')}</td></tr></tbody></table></div></section>`;
}

// Контент расширений — исходный MarkdownDescription, не заново сочиненная витрина.
function renderExtension(id) {
  const item = extensions.find(item => item.id === id) || extensions[0];
  return `<section class="sb-screen sb-extensions-screen" ${source('Views/Extensions/ExtensionsView.axaml')}>${navbar(item.name, textButton('Запустить', act('extension-run', `data-extension="${item.id}"`)), source('Controls/Components/Navbar/NavbarExtensions.axaml'))}<div class="sb-extension-scroll"><article class="sb-markdown sb-extension-markdown" ${source(item.source)}>${markdown(item.description)}</article></div></section>`;
}
function inlineMarkdown(text) { return esc(text).replace(/\*\*(.+?)\*\*/g, '<strong>$1</strong>').replace(/`([^`]+)`/g, '<code>$1</code>').replace(/(?<!\*)\*([^*]+)\*(?!\*)/g, '<em>$1</em>'); }
function markdown(text) {
  const lines = String(text || '').replace(/\r/g, '').split('\n');
  let output = '', paragraph = [], list = null, code = false, table = [];
  const flush = () => { if (paragraph.length) { output += `<p>${inlineMarkdown(paragraph.join(' '))}</p>`; paragraph = []; } };
  const closeList = () => {
    if (list) { output += `</${list}>`; list = null; }
    if (table.length) {
      output += `<table>${table.map((cells, row) => { const tag = row ? 'td' : 'th'; return `<tr>${cells.map(cell => `<${tag}>${inlineMarkdown(cell)}</${tag}>`).join('')}</tr>`; }).join('')}</table>`;
      table = [];
    }
  };
  for (const line of lines) {
    if (/^\s*```/.test(line)) { flush(); closeList(); output += code ? '</code></pre>' : '<pre><code>'; code = !code; continue; }
    if (code) { output += esc(line) + '\n'; continue; }
    if (line.startsWith('|')) {
      flush(); if (list) closeList();
      if (!/^\|[\s:|-]+\|?$/.test(line)) table.push(line.trim().replace(/^\||\|$/g, '').split('|').map(cell => cell.trim()));
      continue;
    }
    const title = /^(#{1,6})\s+(.+)/.exec(line), bullet = /^\s*(?:[-*]|\d+\.)\s+(.+)/.exec(line);
    if (title) { flush(); closeList(); output += `<h${title[1].length}>${inlineMarkdown(title[2])}</h${title[1].length}>`; }
    else if (bullet) { flush(); const kind = /^\s*\d/.test(line) ? 'ol' : 'ul'; if (list !== kind) { closeList(); output += `<${kind}>`; list = kind; } output += `<li>${inlineMarkdown(bullet[1])}</li>`; }
    else if (!line.trim()) { flush(); closeList(); }
    else if (/^\s*---+\s*$/.test(line)) { flush(); closeList(); output += '<hr>'; }
    else { closeList(); paragraph.push(line.trim()); }
  }
  flush(); closeList(); return output;
}

export function bindScreen(root, name) {
  const stage = root.closest?.('.sb-stage') || root;
  const main = root.matches?.('.sb-main') ? root : root.querySelector('.sb-main') || root;
  const repaint = () => { main.innerHTML = renderScreen(name); initialize(); };
  const repaintSidebar = () => { const sidebar = stage.querySelector('.sb-sidebar'); if (sidebar) sidebar.innerHTML = renderSidebar(name); };
  const requestView = view => { const button = document.createElement('button'); button.hidden = true; button.dataset.view = view; main.append(button); button.click(); button.remove(); };
  // Окно свойств списка и карточек: перерисовывается только тело коллекции, чтобы окно и фокус остались на месте.
  const propertyMenu = () => main.querySelector('.sb-view-properties-menu');
  const setPicker = (open, focus = false) => {
    const menu = propertyMenu(), button = main.querySelector('[data-sb-action="view-properties"]');
    if (!menu || !button) return;
    menu.hidden = !open; button.setAttribute('aria-expanded', String(open));
    if (open) menu.querySelector('input:not(:disabled)')?.focus(); else if (focus) button.focus();
  };
  const refreshView = () => {
    const content = main.querySelector('.sb-collection-content'); if (content) content.innerHTML = renderCollectionBody();
    const chosen = chosenProperties(), full = chosen.length >= propertyLimit();
    main.querySelectorAll('[data-sb-view-property]').forEach(box => { box.checked = chosen.includes(box.dataset.sbViewProperty); box.disabled = full && !box.checked; });
    const count = main.querySelector('[data-view-properties-count]'); if (count) count.textContent = `${chosen.length} из ${propertyLimit()}`;
  };
  const click = event => {
    if (propertyMenu() && !propertyMenu().hidden && !event.target.closest('.sb-view-properties')) setPicker(false);
    if(!event.target.closest('.sb-extra-year-cell')) main.querySelectorAll('.sb-extra-year-cell[open]').forEach(item=>item.open=false);
    const calendarItem=event.target.closest('[data-calendar-select]'); if(calendarItem){ main.querySelectorAll('[data-calendar-select]').forEach(item=>item.setAttribute('aria-selected',String(item===calendarItem))); }
    const taskItem=event.target.closest('[data-sb-task-edit]'); if(taskItem&&!event.target.closest('[data-sb-action]')) main.querySelectorAll('[data-sb-task-edit]').forEach(item=>item.classList.toggle('sb-task-selected',item===taskItem));
    const control = event.target.closest('[data-sb-action]');
    if (!control || !stage.contains(control)) return;
    const action = control.dataset.sbAction;
    if (action === 'open-record') { state.selected = Number(control.dataset.id); if (name === 'constructor-record') repaint(); else requestView('constructor-record'); }
    else if (action === 'add-record') { const id = Math.max(...state.records.map(row => row.id)) + 1; state.records.push({ ...clone(seedRecords[0]), id, title: 'Новая запись', code: '', status: 'Запланировано', count: '0', files: [], description: '' }); repaint(); status(stage, 'Новая демонстрационная запись создана. Изменения хранятся только на этой странице.'); }
    else if (action === 'view-properties') setPicker(control.getAttribute('aria-expanded') !== 'true');
    else if (action === 'view-properties-reset') { state.viewProperties[state.collectionView] = [...defaultViewProperties]; refreshView(); }
    else if (action === 'record-preview') { state.preview = !state.preview; repaint(); }
    else if (action === 'record-empty') { state.hideEmpty = !state.hideEmpty; repaint(); }
    else if (action === 'record-expand') { main.querySelector('.sb-constructor-screen')?.classList.toggle('sb-record-expanded'); }
    else if (action === 'files') { status(stage, 'Выбор файлов в HTML-макете не обращается к файлам рабочей базы.'); }
    else if (action === 'column') { status(stage, `Выбрано свойство «${tableColumns.find(item => item[0] === control.dataset.column)?.[1]}». Ячейки редактируются двойным щелчком.`); }
    else if (action === 'tree-expand' || action === 'group-expand') {
      const key = name.startsWith('constructor') ? 'constructor' : name.startsWith('calendar') ? 'calendar' : 'tasks';
      state.treeSelection = null;
      if (action === 'tree-expand') { state.expandedAll[key] = !state.expandedAll[key]; state.treeOpen[key] = state.expandedAll[key]; }
      else state.treeOpen[key] = !state.treeOpen[key];
      repaintSidebar();
    }
    else if (action === 'database-expand') { state.databaseOpen = !state.databaseOpen; state.treeSelection = null; repaintSidebar(); }
    else if (action === 'tree-sort') { state.sort = (state.sort + 1) % 3; const container = stage.querySelector('.sb-tree-collections'); if (container) container.innerHTML = collectionRows(name.startsWith('constructor')); control.innerHTML = icon(state.sort === 2 ? 'IconSortDesc' : 'IconSortAsc'); control.title = ['Сортировка по имени', 'А → Я', 'Я → А'][state.sort]; }
    else if (action === 'tree-check') { const key = name.startsWith('calendar') ? 'calendar' : 'tasks'; state.enabledCollections[key] = !state.enabledCollections[key]; repaint(); status(stage, state.enabledCollections[key] ? 'Показаны все коллекции.' : 'Коллекции скрыты.'); }
    else if (action === 'collection') { state.collection = control.dataset.name; state.treeSelection = null; stage.querySelectorAll('.sb-tree-group').forEach(row => row.classList.remove('sb-selected')); stage.querySelectorAll('.sb-tree-collection').forEach(row => row.classList.toggle('sb-selected', row === control)); if (name.startsWith('constructor')) repaint(); else { const key = name.startsWith('calendar') ? 'calendar' : 'tasks'; state.enabledCollections[key] = !state.enabledCollections[key]; repaint(); } }
    else if (action === 'calendar-today' || action === 'calendar-prev' || action === 'calendar-next') {
      const direction = action === 'calendar-prev' ? -1 : 1;
      if (action === 'calendar-today') state.calendarDate = new Date(2026, 11, 3);
      else if (['День','Расписание','Журнал'].includes(state.calendarView)) state.calendarDate.setDate(state.calendarDate.getDate()+direction);
      else if (state.calendarView === 'Неделя') state.calendarDate.setDate(state.calendarDate.getDate()+direction*7);
      else if (state.calendarView === 'Год') state.calendarDate.setFullYear(state.calendarDate.getFullYear()+direction);
      else if (state.calendarView === 'Диаграмма' && state.calendarDiagramScale) state.calendarDate.setFullYear(state.calendarDate.getFullYear()+direction*[0,1,5,10][state.calendarDiagramScale]);
      else state.calendarDate.setMonth(state.calendarDate.getMonth()+direction);
      repaint();
    }
    else if (action === 'calendar-diagram-scale') { state.calendarDiagramScale=Math.max(0,Math.min(3,state.calendarDiagramScale+Number(control.dataset.delta))); repaint(); }
    else if (action === 'calendar-day') {const proxy=document.createElement('button');proxy.dataset.dialog='calendar-record';proxy.dataset.date=control.dataset.date;proxy.hidden=true;main.append(proxy);proxy.click();proxy.remove();}
    else if (action === 'task-group') { state.taskGroupOpen = !state.taskGroupOpen; repaint(); }
    else if (action === 'task-stage') { event.stopPropagation(); const row = state.records.find(row => row.id === Number(control.dataset.id)); const values = ['Запланировано', 'В работе', 'Выполнено']; row.status = values[(values.indexOf(row.status) + 1) % values.length]; repaint(); }
    else if (action === 'users-open') { state.usersOpen = true; repaint(); }
    else if (action === 'users-close') { state.usersOpen = false; repaint(); }
    else if (action === 'history-clear') { state.historyEmpty = true; status(stage, 'Очищена только вымышленная история макета.'); }
    else if (action === 'history-export') { const csv = '\uFEFF' + historyColumns.map(item => item[0]).join(';') + '\n' + state.records.map(row => `Иванов Алексей Сергеевич;Создание;Запись;${row.title};Рабочие материалы;03.12.2026 10:00`).join('\n'); const url = URL.createObjectURL(new Blob([csv], { type: 'text/csv;charset=utf-8' })); const link = document.createElement('a'); link.href = url; link.download = 'Демонстрационная история.csv'; link.click(); setTimeout(() => URL.revokeObjectURL(url), 1000); }
    else if (action === 'quick-date') { const input = main.querySelector('.sb-task-quick [name="date"]'); input.value = '03.12.2026'; input.focus(); }
    else if (action === 'extension-run') { const names = { productcompare: 'product-compare', assemblycalc: 'assembly-calc', pdfanalyzer: 'pdf-analyzer', docscollection: 'docs-collection', timecollector: 'time-collector', pdfwatermark: 'pdf-watermark' }; const proxy = document.createElement('button'); proxy.dataset.dialog = names[control.dataset.extension]; proxy.hidden = true; main.append(proxy); proxy.click(); proxy.remove(); }
  };
  const input = event => {
    const target = event.target;
    if (target.matches('[data-sb-title]')) { if (target.dataset.sbTitle === 'collection') state.collection = target.textContent; else { selectedRecord().title = target.textContent; const title = main.querySelector('[data-record-field="title"]'); if(title)title.value = target.textContent; } }
    else if (target.matches('[data-profile-field]')) { state.profile[target.dataset.profileField] = target.value; const display = main.querySelector('[data-profile-display-name]'); if (display) display.textContent = profileName(); }
    else if (target.matches('[data-year-day-search]')) {const query=target.value.toLocaleLowerCase('ru'); target.closest('.sb-extra-year-popup').querySelectorAll('[data-year-event-title]').forEach(item=>{item.hidden=!item.dataset.yearEventTitle.toLocaleLowerCase('ru').includes(query);});}
    else if (target.matches('[data-record-field]')) { selectedRecord()[target.dataset.recordField] = target.value; }
    else if (target.matches('[data-cell]')) { const row = state.records.find(row => row.id === Number(target.dataset.id)); if (row) row[target.dataset.cell] = target.value; }
  };
  const change = event => {
    const target = event.target;
    // У каждого вида свой экран каталога. Со страницей записи вид меняется на месте, запись остается открытой.
    if (target.matches('[data-sb-collection-view]')) { if (name === 'constructor-record') { state.collectionView = target.value; repaint(); } else requestView(viewScreen(target.value)); }
    else if (target.matches('[data-sb-view-property]')) {
      const key = target.dataset.sbViewProperty, chosen = chosenProperties();
      const next = target.checked ? [...new Set([...chosen, key])] : chosen.filter(item => item !== key);
      if (next.length <= propertyLimit()) state.viewProperties[state.collectionView] = next;
      refreshView();
    }
    else if (target.matches('[data-sb-task-filter]')) { state.taskFilter = target.value; repaint(); }
    else if (target.matches('[data-sb-calendar-view]')) {const key=calendarViews.find(item=>item[1]===target.value)?.[0]||'month'; requestView(key==='month'?'calendar':`calendar-${key}`);}
    else if (target.matches('[data-sb-task-view]')) { target.value = 'Список'; status(stage, 'Этот экран воспроизводит исходный TaskListView.'); }
    else if (target.matches('[data-sb-setting-db]')) { if (target.selectedIndex === 1) { const proxy = document.createElement('button'); proxy.dataset.dialog = 'database-new'; proxy.hidden = true; main.append(proxy); proxy.click(); proxy.remove(); } else if (target.selectedIndex === 2) status(stage, 'В макете используется вымышленная локальная база.'); target.selectedIndex = 0; }
  };
  const dblclick = event => {
    const title = event.target.closest('[data-sb-title]'); if (title) { title.contentEditable = 'true'; title.focus(); }
    const cell = event.target.closest('[data-cell]'); if (cell) { cell.readOnly = false; cell.focus(); cell.select(); }
    const calendar = event.target.closest('[data-calendar-open]'); if(calendar){const proxy=document.createElement('button');proxy.dataset.dialog='calendar-record-edit';proxy.dataset.recordId=calendar.dataset.calendarOpen;proxy.hidden=true;main.append(proxy);proxy.click();proxy.remove();}
    const task = event.target.closest('[data-sb-task-edit]'); if (task && !event.target.closest('[data-sb-action]')) { const proxy = document.createElement('button'); proxy.dataset.dialog = 'task-edit'; proxy.hidden = true; main.append(proxy); proxy.click(); proxy.remove(); }
    if (event.target.closest('[data-calendar-day],[data-calendar-create-day]') && !event.target.closest('[data-calendar-open],[data-dialog]')) { const proxy = document.createElement('button'); proxy.dataset.dialog = 'calendar-record'; proxy.hidden = true; main.append(proxy); proxy.click(); proxy.remove(); }
  };
  const focusout = event => { if (event.target.matches('[data-cell]')) event.target.readOnly = true; if(event.target.matches('[data-sb-title]')) event.target.contentEditable = 'false'; };
  const keydown = event => { if (event.key === 'Escape' && propertyMenu() && !propertyMenu().hidden) { event.preventDefault(); event.stopPropagation(); setPicker(false, true); return; } if(event.key==='Escape')main.querySelectorAll('.sb-extra-year-cell[open]').forEach(item=>item.open=false); if(event.key==='Enter'&&event.target.matches('[data-calendar-open]')){const proxy=document.createElement('button');proxy.dataset.dialog='calendar-record-edit';proxy.dataset.recordId=event.target.dataset.calendarOpen;proxy.hidden=true;main.append(proxy);proxy.click();proxy.remove();} if (event.key === 'Enter' && event.target.matches('[data-cell],[data-sb-title]')) {event.preventDefault();event.target.blur();} if (event.key === 'Enter' && event.target.matches('[data-sb-task-edit]')) { const proxy = document.createElement('button'); proxy.dataset.dialog = 'task-edit'; proxy.hidden = true; main.append(proxy); proxy.click(); proxy.remove(); } };
  const submit = event => { if (!event.target.matches('[data-sb-task-quick]')) return; event.preventDefault(); const fields = new FormData(event.target), title = String(fields.get('title') || '').trim(); if (!title) { event.target.querySelector('[name="title"]').focus(); return; } const id = Math.max(...state.records.map(row => row.id)) + 1, date = String(fields.get('date') || ''), parts = date.split(/[.\/-]/); if (parts[0]?.length === 4) parts.reverse(); state.records.push({ ...clone(seedRecords[0]), id, title, code: '', status: 'Запланировано', count: '0', day: date?Number(parts[0]):null, date: date?parts.join('.'):'', time: String(fields.get('time') || ''), allDay: false, executor: String(fields.get('executor')), files: [], description: '' }); repaint(); status(stage, 'Создана демонстрационная задача. Рабочие базы не изменены.'); };
  const toggle = event => {
    if(event.target.matches('.sb-extra-diagram-group')) state.calendarDiagramExpanded=event.target.open;
    if(event.target.matches('.sb-extra-year-cell') && event.target.open) {
      main.querySelectorAll('.sb-extra-year-cell[open]').forEach(item=>{if(item!==event.target)item.open=false;});
      requestAnimationFrame(()=>{const popup=event.target.querySelector('.sb-extra-year-popup');if(!popup)return;popup.style.left='0px';popup.style.top='28px';const rect=popup.getBoundingClientRect(),bounds=main.getBoundingClientRect(),scale=rect.width/popup.offsetWidth; if(rect.right>bounds.right-8)popup.style.left=(bounds.right-8-rect.right)/scale+'px';if(rect.bottom>bounds.bottom-8)popup.style.top=(-popup.offsetHeight-4)+'px';});
    }
  };
  let settingsCleanup;
  function initialize() { const scroll = main.querySelector('.sb-week-scroll,.sb-extra-day-scroll'); if (scroll) scroll.scrollTop = 470; const journal=main.querySelector('.sb-extra-journal');if(journal){const date=state.calendarDate.toISOString().slice(0,10), day=journal.querySelector(`[data-calendar-create-day="${date}"]`);if(day)journal.scrollTop=day.offsetTop-journal.offsetTop;} }
  initialize();
  if (name.startsWith('settings')) settingsCleanup = bindSettings(main, settingsId(name));
  stage.addEventListener('click', click); stage.addEventListener('input', input); stage.addEventListener('change', change); stage.addEventListener('dblclick', dblclick); stage.addEventListener('focusout', focusout); stage.addEventListener('keydown', keydown); stage.addEventListener('submit', submit); stage.addEventListener('toggle',toggle,true);
  return () => { settingsCleanup?.(); stage.removeEventListener('click', click); stage.removeEventListener('input', input); stage.removeEventListener('change', change); stage.removeEventListener('dblclick', dblclick); stage.removeEventListener('focusout', focusout); stage.removeEventListener('keydown', keydown); stage.removeEventListener('submit', submit); stage.removeEventListener('toggle',toggle,true); };
}

// Только тело вида под NavbarCalendar. Источники и интеграция описаны в соседнем .md.
// helpers: {esc, icon, calendarEvents(date), calendarBar(row, extraClass)}.
function renderCalendarExtra(view, state, helpers) {
  const {esc, icon, calendarEvents, calendarBar}=helpers;
  const current=new Date(state.calendarDate), today=new Date(2026,11,3);
  const days=['Пн','Вт','Ср','Чт','Пт','Сб','Вс'];
  const months=['Январь','Февраль','Март','Апрель','Май','Июнь','Июль','Август','Сентябрь','Октябрь','Ноябрь','Декабрь'];
  const iso=d=>`${d.getFullYear()}-${String(d.getMonth()+1).padStart(2,'0')}-${String(d.getDate()).padStart(2,'0')}`;
  const equal=(a,b)=>iso(a)===iso(b);
  const dateOf=row=>{if(row.date){const p=row.date.split('.').map(Number);return new Date(p[2],p[1]-1,p[0]);}return new Date(2026,11,row.day);};
  const records=state.records||[];
  const ordered=list=>[...list].sort((a,b)=>(a.allDay?-1:b.allDay?1:0)||(a.time||'').localeCompare(b.time||'')||a.title.localeCompare(b.title,'ru'));
  const endTime=row=>row.endTime||`${String((Number((row.time||'00:00').split(':')[0])+1)%24).padStart(2,'0')}:${(row.time||'00:00').split(':')[1]}`;
  const timeText=row=>row.allDay?'Весь день':`${row.time} – ${endTime(row)}`;
  const displayColor=row=>row.color&&row.color!=='#007AFF'?row.color:'var(--event-line)';
  const source=name=>`data-source="Views/ConstructorDb/Calendar/${name}" data-caller="Views/ConstructorDb/Calendar/CalendarControllerView.axaml.cs"`;
  const rowHTML=(row,date)=>`<button type="button" class="sb-extra-list-row ${date<today&&!equal(date,today)?'sb-extra-past':''}" data-record-id="${row.id}" data-calendar-select="${row.id}" data-calendar-open="${row.id}" style="--calendar-event-color:${esc(displayColor(row))}" title="${esc(row.title)}"><span class="sb-extra-color-strip"></span><span class="sb-extra-list-copy"><span>${esc(row.title)}</span><span class="sb-extra-row-time">${esc(timeText(row))}</span></span></button>`;
  if(view==='Расписание'){
    const events=ordered(calendarEvents(current));
    return `<div class="sb-extra-list" ${source('ListView.axaml')} data-calendar-create-day="${iso(current)}">${events.length?events.map(row=>rowHTML(row,current)).join(''):'<div class="sb-extra-empty">Нет записей</div>'}</div>`;
  }
  if(view==='Журнал'){
    const dates=new Map([[iso(today),today]]);records.forEach(row=>{const date=dateOf(row);dates.set(iso(date),date);});
    return `<div class="sb-extra-list sb-extra-journal" ${source('JournalView.axaml')}>${[...dates.values()].sort((a,b)=>a-b).map(date=>{const events=ordered(records.filter(row=>equal(dateOf(row),date)));const title=date.toLocaleDateString('ru-RU',{weekday:'long'})+' – '+date.toLocaleDateString('ru-RU',{day:'numeric',month:'long',year:'numeric'}).replace(/ г\.$/,'');return `<div class="sb-extra-journal-day" data-calendar-create-day="${iso(date)}"><div class="sb-extra-day-heading ${equal(date,today)?'sb-extra-today':date<today?'sb-extra-past':''}">${esc(title)}</div>${events.length?events.map(row=>rowHTML(row,date)).join(''):'<div class="sb-extra-day-hint">Нет записей на сегодня</div>'}</div>`;}).join('')}</div>`;
  }
  if(view==='День'){
    const events=calendarEvents(current), all=ordered(events.filter(row=>row.allDay)), timed=ordered(events.filter(row=>!row.allDay));
    return `<div class="sb-extra-day" ${source('DayView.axaml')}><div class="sb-extra-all-day"><div>весь день</div><div class="sb-extra-all-day-events">${all.map(row=>calendarBar(row)).join('')}</div><span class="sb-extra-all-day-grip">···</span></div><div class="sb-extra-day-scroll"><div class="sb-extra-day-hours">${Array.from({length:23},(_,index)=>`<div style="top:${(index+1)*60}px">${String(index+1).padStart(2,'0')}:00</div>`).join('')}</div><div class="sb-extra-day-slots" data-calendar-create-day="${iso(current)}">${Array.from({length:24},(_,hour)=>`<div class="sb-extra-hour" style="top:${hour*60}px"></div>`).join('')}${timed.map(row=>{const [hour,min]=row.time.split(':').map(Number);return `<button class="sb-extra-day-event" type="button" data-record-id="${row.id}" data-calendar-select="${row.id}" data-calendar-open="${row.id}" style="top:${hour*60+min}px;height:58px;--calendar-event-color:${esc(displayColor(row))}"><strong>${esc(row.title)}</strong><span>${row.time}–${endTime(row)}</span></button>`;}).join('')}${equal(current,today)?'<div class="sb-extra-now" style="top:650px"></div>':''}</div></div></div>`;
  }
  if(view==='Год'){
    return `<div class="sb-extra-year" ${source('YearView.axaml')}><div class="sb-extra-year-grid">${Array.from({length:12},(_,month)=>{const first=new Date(current.getFullYear(),month,1),start=new Date(first);start.setDate(1-(first.getDay()+6)%7);return `<section class="sb-extra-year-month"><div class="sb-extra-year-title ${current.getFullYear()===today.getFullYear()&&month===today.getMonth()?'sb-extra-today':''}">${months[month]}</div><div class="sb-extra-year-days">${days.map((day,i)=>`<span class="sb-extra-year-weekday ${i>4?'sb-extra-today':''}">${day}</span>`).join('')}${Array.from({length:42},(_,i)=>{const date=new Date(start);date.setDate(start.getDate()+i);const inside=date.getMonth()===month;const events=inside?ordered(calendarEvents(date)):[];const count=events.length;const cls=!inside?'sb-extra-year-outside':equal(date,today)?'sb-extra-year-current':count?'sb-extra-heat-'+(count===1?1:count<=5?2:count<=8?3:4):i%7>=5?'sb-extra-year-weekend':'';if(!inside)return `<span class="sb-extra-year-date ${cls}">${date.getDate()}</span>`;return `<details class="sb-extra-year-cell"><summary class="sb-extra-year-date ${cls}" aria-label="${date.toLocaleDateString('ru-RU')}">${date.getDate()}</summary><div class="sb-extra-year-popup"><strong>${esc(date.toLocaleDateString('ru-RU',{day:'numeric',month:'long',year:'numeric'}))}</strong><input type="search" aria-label="Поиск событий дня" placeholder="Поиск" data-year-day-search><div class="sb-extra-year-popup-list">${events.length?events.map(row=>`<button type="button" data-dialog="calendar-record-edit" data-record-id="${row.id}" data-year-event-title="${esc(row.title)}" style="--calendar-event-color:${esc(displayColor(row))}"><strong>${esc(row.title)}</strong><span>${esc(timeText(row))}</span></button>`).join(''):'<span>Нет записей</span>'}</div></div></details>`;}).join('')}</div></section>`;}).join('')}</div></div>`;
  }
  if(view==='Диаграмма'){
    const scale=Math.max(0,Math.min(3,state.calendarDiagramScale||0)),years=[0,1,5,10][scale];
    const begin=years?new Date(current.getFullYear()-current.getFullYear()%years,0,1):new Date(current.getFullYear(),current.getMonth(),1);
    const end=years?new Date(begin.getFullYear()+years,0,1):new Date(begin.getFullYear(),begin.getMonth()+1,1);
    const totalDays=Math.round((end-begin)/86400000),axis=[];
    if(!years){for(let day=0;day<totalDays;day++){const date=new Date(begin);date.setDate(day+1);axis.push(`<div style="width:${100/totalDays}%" class="${equal(date,today)?'sb-extra-axis-today':date.getDay()===0||date.getDay()===6?'sb-extra-axis-weekend':''}"><span>${days[(date.getDay()+6)%7]}</span><span>${date.getDate()}</span></div>`);}}
    else if(years===1){for(let month=0;month<12;month++)axis.push(`<div style="width:${new Date(begin.getFullYear(),month+1,0).getDate()/totalDays*100}%">${months[month]}</div>`);}
    else for(let year=0;year<years;year++)axis.push(`<div style="width:${100/years}%">${begin.getFullYear()+year}</div>`);
    const events=records.filter(row=>dateOf(row)>=begin&&dateOf(row)<end).sort((a,b)=>dateOf(a)-dateOf(b));
    const group=state.collection||'Рабочие материалы';
    const position=row=>(Math.round((dateOf(row)-begin)/86400000)+.5)/totalDays*100;
    const eventLine=row=>`<div class="sb-extra-diagram-record"><button class="sb-extra-diagram-name" data-calendar-select="${row.id}" data-calendar-open="${row.id}" data-record-id="${row.id}">${esc(row.title)}</button><div class="sb-extra-diagram-time" style="--calendar-axis-count:${!years?totalDays:years===1?12:years}"><button class="sb-extra-diagram-dot" style="left:${position(row)}%;--calendar-event-color:${esc(displayColor(row))}" data-calendar-select="${row.id}" data-calendar-open="${row.id}" data-record-id="${row.id}" title="${esc(row.title)}"></button><span class="sb-extra-diagram-duration" style="left:calc(${position(row)}% + 16px)">${row.allDay?'24 часа':'1 час'}</span></div></div>`;
    const min=events.length?position(events[0]):0,max=events.length?position(events[events.length-1]):0;
    return `<div class="sb-extra-diagram" ${source('DiagramView.axaml')}><div class="sb-extra-diagram-header"><div class="sb-extra-diagram-tools"><span>ВСЕ КОЛЛЕКЦИИ</span><button data-sb-action="calendar-diagram-scale" data-delta="1" title="Уменьшить масштаб" ${scale===3?'disabled':''}>${icon('IconMinus',18)}</button><button data-sb-action="calendar-diagram-scale" data-delta="-1" title="Увеличить масштаб" ${scale===0?'disabled':''}>${icon('IconPlus',18)}</button></div><div class="sb-extra-diagram-axis">${axis.join('')}</div></div><div class="sb-extra-diagram-scroll"><details class="sb-extra-diagram-group" ${state.calendarDiagramExpanded?'open':''}><summary><span class="sb-extra-diagram-group-name">${icon('IconChevronRight',16)}<strong>${esc(group)}</strong><small>${events.length}</small></span><span class="sb-extra-diagram-summary" style="--calendar-axis-count:${!years?totalDays:years===1?12:years}">${events.length?`<span class="sb-extra-diagram-group-bar" style="left:${min}%;width:max(20px,${max-min}%);"></span>`:''}</span></summary>${events.map(eventLine).join('')}</details></div></div>`;
  }
  return '';
}
