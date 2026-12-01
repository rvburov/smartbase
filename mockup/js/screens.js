import { icon, button, field, select, checkbox, toggle, badge, escapeHtml, toast } from './ui.js';
import { openDemoDialog } from './dialogs.js';
import { navigation, records, tasks, events, extensions, history } from './data.js';

const esc = escapeHtml;
const demoToday = new Date(2026, 11, 1);
const state = {
  sidebar: true, selected: 1, recordOpen: true, preview: false, query: '',
  collection: 'Изделия', constructorView: 'table',
  calendarView: 'month', calendarDate: new Date(2026, 11, 1),
  taskFilter: 'active', taskQuery: '', settingsCategory: 'appearance', profileCategory: 'general',
  extensionQuery: '', extensionCategory: 'Все', fontDelta: 0, density: 'standard',
  zoom: 100, notification: true, background: false,
};
const settings = [
  ['general', 'Общее', 'settings'], ['appearance', 'Оформление', 'sun'],
  ['database', 'Управление базой данных', 'database'], ['backup', 'Резервное копирование', 'archive'],
  ['calendar', 'Календарь', 'calendar'], ['tasks', 'Задачи', 'check'],
  ['constructor', 'Конструктор базы данных', 'table'], ['extensions', 'Расширения', 'blocks'],
  ['shortcuts', 'Сочетания клавиш', 'keyboard'], ['guide', 'Инструкция пользователя', 'help'],
  ['logs', 'Диагностика', 'code'], ['about', 'О программе', 'info'],
];
const profile = [['general', 'Общие данные', 'user'], ['admin', 'Панель администратора', 'checkCircle'], ['secrets', 'Менеджер паролей', 'lock'], ['history', 'История изменений', 'clock']];
const monthName = date => new Intl.DateTimeFormat('ru-RU', { month: 'long', year: 'numeric' }).format(date).replace(' г.', '');
const shortDate = date => new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short' }).format(date);
const stageTone = value => ({ 'Готово': 'success', 'В работе': 'info', 'На проверке': 'warning' }[value] || 'neutral');
const iconButton = (name, label, attrs = '') => button('', { icon: name, variant: 'ghost', attrs: `aria-label="${esc(label)}" title="${esc(label)}" ${attrs}` });

function activity(active) {
  return `<nav class="sb-activity" aria-label="Разделы SmartBase">
    ${iconButton(state.sidebar ? 'chevronLeft' : 'chevronRight', 'Боковая панель', `data-screen-action="sidebar" aria-expanded="${state.sidebar}"`)}
    <span class="sb-activity-divider"></span>
    ${navigation.map(item => `<a class="sb-activity-link ${active === item.id ? 'is-active' : ''}" href="#/screens/${item.id}" aria-label="${item.title}" title="${item.title}" ${active === item.id ? 'aria-current="page"' : ''}>${icon(item.icon, 21)}</a>`).join('')}
    <div class="sb-activity-bottom">${[['profile', 'user', 'Профиль'], ['settings', 'settings', 'Настройки']].map(([id, symbol, label]) => `<a class="sb-activity-link ${active === id ? 'is-active' : ''}" href="#/screens/${id}" aria-label="${label}" title="${label}" ${active === id ? 'aria-current="page"' : ''}>${icon(symbol, 21)}</a>`).join('')}</div>
  </nav>`;
}

function treeSidebar(active) {
  const checked = active === 'calendar' || active === 'tasks';
  return `<aside class="sb-sidebar" aria-label="Коллекции">
    <div class="sb-sidebar-title">Базы данных ${iconButton('plus', 'Добавить коллекцию', 'data-dialog="collection"')}</div>
    <div class="sb-db-name">${icon('chevronDown', 13)}${icon('database', 16)}<strong>Производство</strong><span class="sb-online" title="Подключена"></span></div>
    <div class="sb-tree-group">${icon('chevronDown', 12)}${icon('folder', 16)}<span>Конструкторский отдел</span></div>
    ${['Изделия', 'Комплектующие', 'Рабочие задачи'].map((name, index) => `<button class="sb-tree-row ${state.collection === name ? 'is-selected' : ''}" data-screen-action="collection" data-collection="${name}" type="button">${checked ? `<span class="sb-mini-check ${index !== 1 ? 'is-checked' : ''}" aria-hidden="true">${index !== 1 ? icon('check', 10) : ''}</span>` : icon('table', 15)}<span>${name}</span><span class="sb-tree-count">${[12, 48, 6][index]}</span></button>`).join('')}
    <div class="sb-tree-group sb-tree-later">${icon('chevronRight', 12)}${icon('folder', 16)}<span>Производство</span></div>
    <button class="sb-tree-row sb-tree-standalone" type="button" data-screen-action="collection" data-collection="Поставщики">${icon('table', 15)}<span>Поставщики</span><span class="sb-tree-count">8</span></button>
    <div class="sb-sidebar-bottom">${icon('database', 13)}<span>1 база подключена</span></div>
  </aside>`;
}

function listSidebar(items, current, action, title) {
  return `<aside class="sb-sidebar sb-sidebar-list" aria-label="${esc(title)}"><div class="sb-sidebar-title">${esc(title)}</div>${items.map(([id, label, symbol]) => `<button type="button" class="sb-category ${id === current ? 'is-selected' : ''}" data-screen-action="${action}" data-category="${id}" ${id === current ? 'aria-current="page"' : ''}>${icon(symbol, 17)}<span>${label}</span></button>`).join('')}<div class="sb-sidebar-bottom">SmartBase <span>2.0.1</span></div></aside>`;
}

function extensionSidebar() {
  return `<aside class="sb-sidebar" aria-label="Расширения"><div class="sb-sidebar-title">Расширения</div><div class="sb-sidebar-kicker">Встроенные</div>${extensions.map(item => `<button class="sb-category" type="button" data-screen-action="extension-focus" data-extension="${item.id}">${icon(item.icon, 17)}<span>${item.name}</span></button>`).join('')}<div class="sb-sidebar-bottom">${icon('blocks', 13)}6 расширений</div></aside>`;
}

function shell(name, body, sidebar, title) {
  return `<section class="sb-demo ${state.sidebar ? '' : 'is-sidebar-collapsed'} ${state.density === 'compact' ? 'is-compact' : ''}" data-screen="${name}" aria-label="Макет: ${esc(title)}" style="--sb-font-size:${12 + state.fontDelta}px;--sb-type-scale:${(12 + state.fontDelta) / 12};--sb-zoom:${state.zoom / 100}">
    <div class="sb-app-shell">${activity(name)}${sidebar}<div class="sb-main">${body}</div></div>
  </section>`;
}

function searchBox(label, placeholder, value, kind) {
  return `<label class="sb-search">${icon('search', 16)}<input type="search" aria-label="${esc(label)}" placeholder="${esc(placeholder)}" value="${esc(value)}" data-screen-input="${kind}" autocomplete="off"></label>`;
}

function tableRows() {
  return records.map(item => `<tr data-record-row data-search="${esc(`${item.name} ${item.code} ${item.owner} ${item.stage}`.toLowerCase())}" class="${item.id === state.selected ? 'is-selected' : ''}" ${recordMatches(item) ? '' : 'hidden'}>
    <td class="sb-table-check"><input type="checkbox" aria-label="Выбрать: ${esc(item.name)}" data-screen-change="record-check" data-record-id="${item.id}" ${item.id === state.selected ? 'checked' : ''}></td>
    <td><button type="button" class="sb-record-link" data-screen-action="record-select" data-record-id="${item.id}">${icon(item.kind === 'Деталь' ? 'document' : 'blocks', 14)}<span>${esc(item.name)}</span></button></td>
    <td class="sb-code">${esc(item.code)}</td><td>${badge(item.stage, stageTone(item.stage))}</td>
    <td>${esc(item.owner)}</td><td class="sb-date">${item.date}</td>
  </tr>`).join('');
}

function recordMatches(item) {
  return `${item.name} ${item.code} ${item.owner} ${item.stage}`.toLowerCase().includes(state.query.toLowerCase().trim());
}

function descriptionPreview(description) {
  return esc(description).split('\n').map(line => {
    if (line.startsWith('# ')) return `<h3>${line.slice(2)}</h3>`;
    if (line.startsWith('- [x] ')) return `<p class="sb-markdown-check is-done">${icon('checkCircle', 14)}${line.slice(6)}</p>`;
    if (line.startsWith('- [ ] ')) return `<p class="sb-markdown-check">${icon('check', 14)}${line.slice(6)}</p>`;
    return line ? `<p>${line.replace(/\*\*(.*?)\*\*/g, '<strong>$1</strong>')}</p>` : '';
  }).join('');
}

function recordPanel() {
  const item = records.find(record => record.id === state.selected) || records[0];
  return `<aside class="sb-record-pane ${state.recordOpen ? 'is-open' : 'is-closed'}" aria-label="Страница записи">
    <header class="sb-record-heading"><span class="sb-record-kicker">Запись</span>${iconButton('close', 'Закрыть страницу записи', 'data-screen-action="record-close"')}<h2>${esc(item.name)}</h2><span class="sb-code">${esc(item.code)}</span></header>
    <div class="sb-record-properties">${[['Обозначение', item.code], ['Тип', item.kind], ['Исполнитель', item.owner], ['Срок', item.date]].map(([label, value]) => `<div><span>${label}</span><strong>${esc(value)}</strong></div>`).join('')}<div><span>Стадия</span>${badge(item.stage, stageTone(item.stage))}</div><button type="button" class="sb-add-property" data-dialog="property">${icon('plus', 14)}Добавить свойство</button></div>
    <div class="sb-description-heading">Свойство ${icon('chevronRight', 12)} <strong>Описание</strong></div>
    ${state.preview ? `<div class="sb-markdown" data-description-preview>${descriptionPreview(item.description)}</div>` : `<textarea class="sb-description-editor" aria-label="Описание записи" data-screen-input="description" spellcheck="false">${esc(item.description)}</textarea>`}
    <footer class="sb-record-footer">${iconButton(state.preview ? 'code' : 'eye', state.preview ? 'Редактировать описание' : 'Просмотр описания', 'data-screen-action="description-preview"')}<span data-save-state>Все изменения сохранены</span>${iconButton('edit', 'Изменить запись', `data-screen-action="record-edit" data-record-id="${item.id}"`)}</footer>
  </aside>`;
}

function constructor() {
  const count = records.filter(recordMatches).length;
  const listView = state.constructorView === 'cards';
  return `<header class="sb-toolbar"><div class="sb-toolbar-title">${icon('table', 18)}<h2>${esc(state.collection)}</h2>${iconButton('chevronDown', 'Настройки коллекции', 'data-dialog="collection"')}</div><div class="sb-toolbar-actions">${searchBox('Поиск записей', 'Поиск записей', state.query, 'records')}${iconButton('filter', 'Фильтр записей', 'data-dialog="filter"')}${iconButton('columns', 'Отображение столбцов', 'data-dialog="display"')}${button('Добавить', { icon: 'plus', attrs: 'data-dialog="record"' })}</div></header>
    <div class="sb-subtoolbar"><div class="segmented sb-view-switch" aria-label="Вид коллекции"><button type="button" class="${!listView ? 'is-active' : ''}" data-screen-action="constructor-view" data-view="table">${icon('table', 14)}Таблица</button><button type="button" class="${listView ? 'is-active' : ''}" data-screen-action="constructor-view" data-view="cards">${icon('blocks', 14)}Карточки</button></div><div class="sb-subtoolbar-actions">${button('Импорт', { variant: 'ghost', icon: 'import', attrs: 'data-dialog="import"' })}${button('Экспорт', { variant: 'ghost', icon: 'export', attrs: 'data-action="toast" data-message="Таблица подготовлена к экспорту"' })}</div></div>
    <div class="sb-constructor-body ${state.recordOpen ? 'has-record' : ''}"><div class="sb-records-area">${listView ? `<div class="sb-record-cards">${records.map(item => `<button type="button" class="sb-record-card ${item.id === state.selected ? 'is-selected' : ''}" data-screen-action="record-select" data-record-id="${item.id}" data-record-row data-search="${esc(`${item.name} ${item.code} ${item.owner} ${item.stage}`.toLowerCase())}" ${recordMatches(item) ? '' : 'hidden'}><span class="sb-card-document">${icon(item.kind === 'Деталь' ? 'document' : 'blocks', 20)}</span><strong>${esc(item.name)}</strong><span class="sb-code">${esc(item.code)}</span>${badge(item.stage, stageTone(item.stage))}<span class="sb-card-person">${esc(item.owner)}</span></button>`).join('')}</div>` : `<div class="sb-table-scroll"><table class="sb-data-table"><thead><tr><th class="sb-table-check"><input type="checkbox" aria-label="Выбрать все записи" data-screen-change="all-records"></th><th>Название ${icon('chevronDown', 11)}</th><th>Обозначение</th><th>Стадия</th><th>Исполнитель</th><th>Срок</th></tr></thead><tbody>${tableRows()}</tbody></table></div>`}
      <div class="sb-search-empty" data-record-empty ${count ? 'hidden' : ''}>${icon('search', 26)}<strong>Ничего не найдено</strong><span>Попробуйте изменить запрос</span></div>
      <footer class="sb-grid-footer"><span data-record-count>${count ? `1 – ${count}` : '0'} из ${count}</span><span class="sb-footer-pager">${iconButton('chevronLeft', 'Предыдущая страница', 'disabled')}${iconButton('chevronRight', 'Следующая страница', 'disabled')}</span><span>12 записей</span></footer></div>${recordPanel()}</div>`;
}

function eventButton(item) {
  return `<button type="button" class="sb-calendar-event tone-${item.tone}" data-screen-action="event-open" data-event-id="${item.id}"><span>${item.time}</span><strong>${esc(item.title)}</strong></button>`;
}

function monthGrid(date, mini = false) {
  const first = new Date(date.getFullYear(), date.getMonth(), 1);
  const offset = (first.getDay() + 6) % 7;
  const days = new Date(date.getFullYear(), date.getMonth() + 1, 0).getDate();
  const previous = new Date(date.getFullYear(), date.getMonth(), 0).getDate();
  return `<div class="sb-month-grid ${mini ? 'is-mini' : ''}" aria-label="${esc(monthName(date))}">${['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'].map(day => `<div class="sb-weekday">${day}</div>`).join('')}${Array.from({ length: 35 + (offset + days > 35 ? 7 : 0) }, (_, index) => {
    const value = index - offset + 1;
    const outside = value < 1 || value > days;
    const number = value < 1 ? previous + value : value > days ? value - days : value;
    const today = !outside && date.getFullYear() === 2026 && date.getMonth() === 11 && value === 1;
    return `<div class="sb-month-day ${outside ? 'is-outside' : ''} ${today ? 'is-today' : ''}"><span class="sb-day-number">${number}</span>${!outside && !mini ? events.filter(item => item.day === value).map(eventButton).join('') : !outside && mini && events.some(item => item.day === value) ? '<i class="sb-mini-event-dot"></i>' : ''}</div>`;
  }).join('')}</div>`;
}

function weekGrid(date, oneDay = false) {
  const first = new Date(date);
  if (!oneDay) first.setDate(date.getDate() - (date.getDay() + 6) % 7);
  const days = Array.from({ length: oneDay ? 1 : 7 }, (_, index) => new Date(first.getFullYear(), first.getMonth(), first.getDate() + index));
  return `<div class="sb-week-view" style="--sb-week-columns:${days.length}"><div class="sb-week-corner"></div>${days.map(day => `<div class="sb-week-heading ${day.getDate() === 1 && day.getMonth() === 11 ? 'is-today' : ''}"><span>${new Intl.DateTimeFormat('ru-RU', { weekday: 'short' }).format(day)}</span><strong>${day.getDate()}</strong></div>`).join('')}${Array.from({ length: 9 }, (_, row) => `<div class="sb-hour">${row + 9}:00</div>${days.map(day => `<div class="sb-week-slot">${events.filter(item => item.day === day.getDate() && Number(item.time.split(':')[0]) === row + 9).map(eventButton).join('')}</div>`).join('')}`).join('')}</div>`;
}

function schedule() {
  return `<div class="sb-schedule">${events.map(item => `<div class="sb-schedule-row"><div class="sb-schedule-date"><strong>${item.day}</strong><span>${new Intl.DateTimeFormat('ru-RU', { month: 'short' }).format(state.calendarDate)}</span></div><span class="sb-event-time">${item.time}</span><button class="sb-schedule-event" type="button" data-screen-action="event-open" data-event-id="${item.id}"><i class="sb-event-dot tone-${item.tone}"></i><strong>${esc(item.title)}</strong><span>Изделия · Производство</span></button>${badge(item.tone === 'green' ? 'Встреча' : 'Задача', item.tone === 'green' ? 'success' : 'info')}</div>`).join('')}</div>`;
}

function calendarBody() {
  if (state.calendarView === 'week') return weekGrid(state.calendarDate);
  if (state.calendarView === 'day') return weekGrid(state.calendarDate, true);
  if (state.calendarView === 'year') return `<div class="sb-year-grid">${Array.from({ length: 12 }, (_, month) => `<section><h3>${new Intl.DateTimeFormat('ru-RU', { month: 'long' }).format(new Date(state.calendarDate.getFullYear(), month, 1))}</h3>${monthGrid(new Date(state.calendarDate.getFullYear(), month, 1), true)}</section>`).join('')}</div>`;
  if (state.calendarView === 'diagram') return `<div class="sb-diagram"><div class="sb-diagram-axis"><span>Задача</span><div>${['01', '04', '08', '11', '15', '18', '22', '25', '29'].map(value => `<span>${value}</span>`).join('')}</div></div>${tasks.filter(task => !task.done).map((task, index) => `<div class="sb-diagram-row"><strong>${esc(task.title)}</strong><div><button type="button" data-screen-action="task-open" data-task-id="${task.id}" class="sb-diagram-bar tone-${['blue', 'green', 'orange'][index % 3]}" style="left:${index * 14 + 2}%;width:${22 + index * 3}%">${esc(task.owner.split(' ')[0])}</button></div></div>`).join('')}</div>`;
  if (state.calendarView === 'schedule' || state.calendarView === 'journal') return schedule();
  return monthGrid(state.calendarDate);
}

function calendar() {
  const views = [['schedule', 'Расписание'], ['journal', 'Журнал'], ['day', 'День'], ['week', 'Неделя'], ['month', 'Месяц'], ['year', 'Год'], ['diagram', 'Диаграмма']];
  return `<header class="sb-toolbar"><div class="sb-calendar-navigation">${iconButton('chevronLeft', 'Предыдущий период', 'data-screen-action="calendar-prev"')}${button('Сегодня', { variant: 'ghost', attrs: 'data-screen-action="calendar-today"' })}${iconButton('chevronRight', 'Следующий период', 'data-screen-action="calendar-next"')}<h2 class="sb-month-title">${esc(monthName(state.calendarDate))}</h2></div><div class="sb-toolbar-actions"><label class="sb-simple-select"><span class="sr-only">Вид календаря</span><select aria-label="Вид календаря" data-screen-change="calendar-view">${views.map(([value, label]) => `<option value="${value}" ${state.calendarView === value ? 'selected' : ''}>${label}</option>`).join('')}</select>${icon('chevronDown', 13)}</label>${button('Создать', { icon: 'plus', attrs: 'data-dialog="task"' })}</div></header><div class="sb-calendar-content">${calendarBody()}</div><footer class="sb-page-footer"><span>${icon('calendar', 13)}${events.length} событий</span><span>Изделия · Рабочие задачи</span></footer>`;
}

function taskMatches(task) {
  const status = state.taskFilter === 'all' || (state.taskFilter === 'done' ? task.done : !task.done);
  return status && `${task.title} ${task.record} ${task.owner}`.toLowerCase().includes(state.taskQuery.toLowerCase().trim());
}

function taskCards() {
  const visible = tasks.filter(taskMatches);
  return `${visible.map(task => `<article class="sb-task-card ${task.done ? 'is-done' : ''}" data-task-card="${task.id}"><div class="sb-task-line"><label class="sb-task-checkbox"><input type="checkbox" aria-label="Завершить задачу: ${esc(task.title)}" data-screen-change="task-done" data-task-id="${task.id}" ${task.done ? 'checked' : ''}><span></span></label><button class="sb-task-name" type="button" data-screen-action="task-open" data-task-id="${task.id}">${esc(task.title)}</button>${iconButton('more', 'Изменить задачу', `data-screen-action="task-open" data-task-id="${task.id}"`)}</div><div class="sb-task-context">${icon('document', 13)}<span>${esc(task.record)}</span><span class="sb-code">${task.code}</span></div><div class="sb-task-meta"><span class="sb-person-dot">${task.owner[0]}</span><span>${esc(task.owner)}</span><span class="sb-task-due ${task.due === 'Сегодня' ? 'is-urgent' : ''}">${icon('calendar', 12)}${task.due}</span>${badge(task.stage, stageTone(task.stage))}</div></article>`).join('')}<div class="sb-search-empty" ${visible.length ? 'hidden' : ''}>${icon('checkCircle', 28)}<strong>${state.taskQuery ? 'Ничего не найдено' : 'В этом списке пока нет задач'}</strong><span>${state.taskQuery ? 'Измените поисковый запрос' : 'Новые задачи появятся здесь'}</span></div>`;
}

function taskScreen() {
  const counts = { active: tasks.filter(task => !task.done).length, done: tasks.filter(task => task.done).length, all: tasks.length };
  return `<header class="sb-toolbar"><div class="sb-toolbar-title">${icon('check', 18)}<h2>Задачи</h2><span class="sb-toolbar-count">${tasks.filter(task => !task.done).length}</span></div><div class="sb-toolbar-actions">${searchBox('Поиск задач', 'Найти задачу', state.taskQuery, 'tasks')}${iconButton('filter', 'Фильтр задач', 'data-dialog="filter"')}${button('Создать', { icon: 'plus', attrs: 'data-dialog="task"' })}</div></header><div class="sb-task-filters" aria-label="Состояние задач">${[['active', 'Активные'], ['done', 'Завершенные'], ['all', 'Все задачи']].map(([id, label]) => `<button type="button" class="${state.taskFilter === id ? 'is-active' : ''}" data-screen-action="task-filter" data-filter="${id}">${label}<span>${counts[id]}</span></button>`).join('')}</div><div class="sb-task-content"><div class="sb-task-section-heading"><span>${state.taskFilter === 'active' ? 'В работе и запланировано' : state.taskFilter === 'done' ? 'Завершенные задачи' : 'Все задачи'}</span><span>По сроку ${icon('chevronDown', 11)}</span></div><div class="sb-task-list" data-task-list>${taskCards()}</div></div><footer class="sb-page-footer"><span data-task-count>Показано ${tasks.filter(taskMatches).length} из ${tasks.length}</span><span>Обновлено только что</span></footer>`;
}

function settingRow(title, text, control, extra = '') {
  return `<div class="sb-setting-row ${extra}"><div><strong>${title}</strong><p>${text}</p></div><div class="sb-setting-control">${control}</div></div>`;
}

function settingsBody() {
  switch (state.settingsCategory) {
    case 'appearance': return `<div class="sb-settings-block"><h3>Масштаб и текст</h3>${settingRow('Масштаб интерфейса', 'Размер элементов в окне программы', `<label class="sb-range-control"><input type="range" min="70" max="130" step="5" value="${state.zoom}" aria-label="Масштаб интерфейса" data-screen-input="zoom"><output data-zoom-label>${state.zoom}%</output></label>`)}${settingRow('Размер шрифта', 'Единый размер текста во всех разделах', `<label class="sb-range-control"><input type="range" min="-3" max="3" step="1" value="${state.fontDelta}" aria-label="Размер шрифта" data-screen-input="font"><output data-font-label>${12 + state.fontDelta} пт</output></label>`)}<h3>Разделы и представления</h3>${settingRow('Раздел при запуске', 'Открывается сразу после запуска программы', select('', { id: 'sb-start-module', value: 'constructor', options: [{ value: 'constructor', label: 'Конструктор базы данных' }, { value: 'calendar', label: 'Календарь' }, { value: 'tasks', label: 'Задачи' }, { value: 'extensions', label: 'Расширения' }], attrs: 'data-screen-change="setting"' }))}${settingRow('Плотность строк таблицы', 'Высота строк таблицы и дерева коллекций', `<div class="segmented"><button type="button" class="${state.density === 'compact' ? 'is-active' : ''}" data-screen-action="density" data-value="compact">Компактная</button><button type="button" class="${state.density === 'standard' ? 'is-active' : ''}" data-screen-action="density" data-value="standard">Обычная</button></div>`)}${settingRow('Разделы навигации', 'Отображаемые кнопки левой панели', `<div class="sb-setting-checks">${['Календарь', 'Задачи', 'Конструктор', 'Расширения'].map(label => checkbox(label, { checked: true, attrs: 'data-screen-change="setting"' })).join('')}</div>`)}</div>`;
    case 'general': return `<div class="sb-settings-block"><h3>Поведение программы</h3>${settingRow('Уведомления', 'Напоминания и результаты фоновых задач', toggle('', { checked: state.notification, attrs: 'aria-label="Уведомления" data-screen-change="notifications"' }))}${settingRow('Работа в фоне', 'Программа продолжает работу после закрытия окна', toggle('', { checked: state.background, attrs: 'aria-label="Работа в фоне" data-screen-change="background"' }))}${settingRow('Уведомлять о задачах', 'Назначение задач и изменение их состояния', toggle('', { checked: true, attrs: 'aria-label="Уведомлять о задачах" data-screen-change="setting"' }))}<h3>Запуск</h3>${settingRow('Запускать вместе с системой', 'Открывать программу при входе в систему', toggle('', { checked: false, attrs: 'aria-label="Автозапуск" data-screen-change="setting"' }))}</div>`;
    case 'database': return `<div class="sb-settings-block"><div class="sb-settings-heading"><div><h3>Подключенные базы</h3><p>Файлы на этом компьютере и базы на сервере</p></div>${button('Добавить', { icon: 'plus', attrs: 'data-dialog="database"' })}</div><div class="sb-connected-db"><span class="sb-large-icon">${icon('database', 22)}</span><div><strong>Производство</strong><span>SQLite · Производство.db</span></div>${badge('Подключена', 'success')}${iconButton('more', 'Настройки базы', 'data-dialog="database"')}</div>${settingRow('Обновление данных', 'Проверять изменения других участников', select('', { options: ['Каждые 5 секунд', 'Каждые 10 секунд', 'Каждые 30 секунд'], attrs: 'aria-label="Обновление данных" data-screen-change="setting"' }))}</div>`;
    case 'backup': return `<div class="sb-settings-block"><h3>Автоматическое копирование</h3>${settingRow('Создавать резервные копии', 'Данные сохраняются по выбранному расписанию', toggle('', { checked: true, attrs: 'aria-label="Создавать резервные копии" data-screen-change="setting"' }))}${settingRow('Расписание', 'Время создания очередной копии', select('', { options: ['Каждый день в 18:00', 'Каждую неделю', 'Вручную'], attrs: 'aria-label="Расписание копирования" data-screen-change="setting"' }))}${settingRow('Хранить последние копии', 'Старые копии удаляются после создания новых', select('', { options: ['10 копий', '20 копий', '30 копий'], attrs: 'aria-label="Число копий" data-screen-change="setting"' }))}<div class="sb-backup-status">${icon('checkCircle', 22)}<div><strong>Последняя копия создана вчера в 18:00</strong><p>Производство.db · 12,4 МБ</p></div>${button('Создать копию', { attrs: 'data-dialog="progress"' })}</div></div>`;
    case 'shortcuts': return `<div class="sb-settings-block"><h3>Сочетания клавиш</h3><p class="sb-section-description">Действия доступны в том разделе, где находится фокус.</p><div class="sb-shortcut-list">${[['Завершить программу', 'Ctrl', 'Q'], ['Создать запись', 'Ctrl', 'N'], ['Найти в таблице', 'Ctrl', 'F'], ['Копировать значения', 'Ctrl', 'C'], ['Вставить значения', 'Ctrl', 'V'], ['Увеличить масштаб', 'Ctrl', '+']].map(([label, ...keys]) => `<div><span>${label}</span><span>${keys.map(key => `<kbd>${key}</kbd>`).join(' ')}</span>${button('Изменить', { variant: 'ghost', attrs: 'data-action="toast" data-message="Нажмите новое сочетание в приложении"' })}</div>`).join('')}</div></div>`;
    case 'extensions': return `<div class="sb-settings-block"><h3>Отображаемые расширения</h3><p class="sb-section-description">Выбранные расширения доступны в разделе «Расширения».</p>${extensions.map(item => settingRow(item.name, item.description, toggle('', { checked: true, attrs: `aria-label="${item.name}" data-screen-change="setting"` }))).join('')}</div>`;
    case 'about': return `<div class="sb-about"><span class="sb-about-icon">${icon('database', 42)}</span><h2>SmartBase</h2><p>Универсальный конструктор баз данных</p>${badge('Версия 2.0.1', 'neutral')}<div class="sb-about-separator"></div><p>Коллекции, записи, календарь и задачи<br>в одном рабочем пространстве</p>${button('Проверить обновления', { icon: 'refresh', attrs: 'data-action="toast" data-message="Установлена актуальная версия"' })}</div>`;
    case 'guide': return `<div class="sb-settings-block sb-guide"><h3>С чего начать</h3><p>Создайте базу данных, добавьте коллекцию и настройте нужные свойства записей.</p><div class="sb-guide-step"><span>1</span><div><strong>Создайте коллекцию</strong><p>Коллекция объединяет записи с одинаковыми свойствами.</p></div>${button('Создать', { attrs: 'data-dialog="collection"' })}</div><div class="sb-guide-step"><span>2</span><div><strong>Добавьте свойства</strong><p>Текст, числа, даты, списки, файлы и связи между записями.</p></div>${button('Добавить', { attrs: 'data-dialog="property"' })}</div><div class="sb-guide-step"><span>3</span><div><strong>Наполните коллекцию</strong><p>Создавайте записи вручную или импортируйте таблицу.</p></div>${button('Импорт', { attrs: 'data-dialog="import"' })}</div></div>`;
    case 'logs': return `<div class="sb-settings-block"><div class="sb-settings-heading"><h3>Диагностика</h3>${button('Экспорт', { icon: 'export', attrs: 'data-action="toast" data-message="Журнал подготовлен к экспорту"' })}</div><div class="sb-log-table">${[['11:42:18', 'Информация', 'База данных подключена'], ['11:42:19', 'Информация', 'Открыта коллекция «Изделия»'], ['11:43:02', 'Информация', 'Резервная копия создана'], ['11:43:15', 'Предупреждение', 'Исходная папка временно недоступна']].map(([time, level, message]) => `<div><span class="sb-code">${time}</span>${badge(level, level === 'Предупреждение' ? 'warning' : 'neutral')}<span>${message}</span></div>`).join('')}</div></div>`;
    case 'calendar': return `<div class="sb-settings-block"><h3>Представление календаря</h3>${settingRow('Вид при открытии', 'Представление календаря по умолчанию', select('', { options: ['Месяц', 'Неделя', 'День', 'Расписание'], attrs: 'aria-label="Вид календаря при открытии" data-screen-change="setting"' }))}${settingRow('Начало недели', 'Первый день в сетке календаря', select('', { options: ['Понедельник', 'Воскресенье'], attrs: 'aria-label="Начало недели" data-screen-change="setting"' }))}${settingRow('Показывать выходные', 'Суббота и воскресенье в неделе', toggle('', { checked: true, attrs: 'aria-label="Показывать выходные" data-screen-change="setting"' }))}</div>`;
    case 'tasks': return `<div class="sb-settings-block"><h3>Новые задачи</h3>${settingRow('Стадия новой задачи', 'Значение при создании задачи', select('', { options: ['Запланировано', 'В работе'], attrs: 'aria-label="Стадия новой задачи" data-screen-change="setting"' }))}${settingRow('Показывать завершенные', 'Завершенные задачи в общем списке', toggle('', { checked: false, attrs: 'aria-label="Показывать завершенные" data-screen-change="setting"' }))}</div>`;
    default: return `<div class="sb-settings-block"><h3>Параметры конструктора</h3>${settingRow('Автосохранение правок', 'Значения записываются при изменении ячеек', toggle('', { checked: true, disabled: true, attrs: 'aria-label="Автосохранение правок"' }))}${settingRow('Перенос текста', 'Длинные значения в ячейках', toggle('', { checked: true, attrs: 'aria-label="Перенос текста" data-screen-change="setting"' }))}${settingRow('Высота строки', 'Плотность данных в таблице', select('', { options: ['Обычная', 'Компактная'], attrs: 'aria-label="Высота строки" data-screen-change="setting"' }))}${settingRow('Отображение свойств', 'Состав и порядок столбцов коллекции', button('Настроить', { attrs: 'data-dialog="display"' }))}</div>`;
  }
}

function settingsScreen() {
  const item = settings.find(([id]) => id === state.settingsCategory) || settings[0];
  return `<header class="sb-toolbar"><div class="sb-toolbar-title">${icon(item[2], 18)}<h2>${item[1]}</h2></div><span class="sb-header-note">Настройки применяются сразу</span></header><div class="sb-settings-content">${settingsBody()}</div><footer class="sb-page-footer"><span>SmartBase</span><span>Настройки приложения</span></footer>`;
}

function profileBody() {
  if (state.profileCategory === 'admin') return `<div class="sb-settings-block"><div class="sb-settings-heading"><div><h3>Участники базы</h3><p>Доступ к базе «Производство»</p></div>${button('Добавить', { icon: 'plus', attrs: 'data-action="toast" data-message="Приглашение участника подготовлено"' })}</div><div class="sb-member-table">${[['АИ', 'Александр Иванов', 'Администратор', 'success'], ['МП', 'Мария Петрова', 'Редактор', 'info'], ['ДС', 'Дмитрий Смирнов', 'Читатель', 'neutral']].map(([initials, name, role, tone]) => `<div><span class="sb-avatar small">${initials}</span><div><strong>${name}</strong><span>Доступ подтвержден</span></div>${badge(role, tone)}${iconButton('more', `Изменить права: ${name}`, 'data-action="toast" data-message="Права участника открыты для редактирования"')}</div>`).join('')}</div></div>`;
  if (state.profileCategory === 'secrets') return `<div class="sb-settings-block"><div class="sb-settings-heading"><div><h3>Менеджер паролей</h3><p>Личные записи для рабочих подключений</p></div>${button('Добавить', { icon: 'plus', attrs: 'data-dialog="password"' })}</div><div class="notice info sb-secret-notice">${icon('info', 18)}<span>Демонстрационные записи для примера оформления менеджера паролей.</span></div><div class="sb-secret-list">${[['Рабочая база', 'Подключение к серверу', 'demo_user'], ['Архив проектов', 'Сетевой ресурс', 'demo_archive']].map(([name, subtitle, user]) => `<div><span class="sb-secret-symbol">${icon('lock', 20)}</span><div><strong>${name}</strong><span>${subtitle} · ${user}</span></div><span class="sb-password-dots">••••••••</span>${iconButton('copy', 'Скопировать пример', 'data-screen-action="secret-copy"')}</div>`).join('')}</div></div>`;
  if (state.profileCategory === 'history') return `<div class="sb-settings-block"><div class="sb-settings-heading"><div><h3>История изменений</h3><p>Изменения записей в базе «Производство»</p></div>${button('Фильтр', { variant: 'ghost', icon: 'filter', attrs: 'data-dialog="filter"' })}</div><div class="sb-history-list">${history.map(item => `<div><span class="sb-history-dot">${icon('edit', 14)}</span><div><strong>${esc(item.name)}</strong><span>${item.action}</span><small>${item.author}</small></div><time>${item.time}</time></div>`).join('')}</div></div>`;
  return `<div class="sb-settings-block"><div class="sb-profile-intro"><span class="sb-avatar">АИ</span><div><h3>Александр Иванов</h3><p>Конструктор · Проектный отдел</p></div>${badge('Профиль заполнен', 'success')}</div><form class="sb-profile-form" data-profile-form>${field('Имя', { id: 'sb-profile-first', value: 'Александр', attrs: 'autocomplete="off" required' })}${field('Фамилия', { id: 'sb-profile-last', value: 'Иванов', attrs: 'autocomplete="off" required' })}${field('Подразделение', { id: 'sb-profile-department', value: 'Проектный отдел' })}${field('Должность', { id: 'sb-profile-job', value: 'Конструктор' })}<div class="sb-profile-form-actions"><button type="submit" class="btn btn-primary">Сохранить</button></div></form><h3>Рабочее пространство</h3>${settingRow('Текущая база', 'База, с которой вы сейчас работаете', '<span class="sb-current-db">'+icon('database', 16)+'Производство</span>')}${settingRow('Роль в базе', 'Определяет доступные действия с данными', badge('Администратор', 'success'))}</div>`;
}

function profileScreen() {
  const item = profile.find(([id]) => id === state.profileCategory) || profile[0];
  return `<header class="sb-toolbar"><div class="sb-toolbar-title">${icon(item[2], 18)}<h2>${item[1]}</h2></div><label class="sb-simple-select"><span class="sr-only">База профиля</span><select aria-label="База профиля" data-screen-change="setting"><option>Производство</option></select>${icon('chevronDown', 12)}</label></header><div class="sb-settings-content">${profileBody()}</div><footer class="sb-page-footer"><span>${icon('user', 13)}Александр Иванов</span><span>Профиль пользователя</span></footer>`;
}

function extensionMatches(item) {
  return (state.extensionCategory === 'Все' || item.category === state.extensionCategory) && `${item.name} ${item.description}`.toLowerCase().includes(state.extensionQuery.toLowerCase().trim());
}

function extensionCards() {
  const visible = extensions.filter(extensionMatches);
  return `${visible.map(item => `<article class="sb-extension-card" data-extension-card="${item.id}"><span class="sb-extension-icon tone-${item.tint}">${icon(item.icon, 25)}</span><div class="sb-extension-card-title"><h3>${item.name}</h3>${badge(item.category, 'neutral')}</div><p>${item.description}</p><div class="sb-extension-footer"><span>Встроенное</span>${button('Открыть', { icon: 'arrowRight', attrs: `data-screen-action="extension-open" data-extension="${item.id}"` })}</div></article>`).join('')}<div class="sb-search-empty" ${visible.length ? 'hidden' : ''}>${icon('search', 28)}<strong>Расширения не найдены</strong><span>Измените запрос или выберите другую категорию</span></div>`;
}

function extensionsScreen() {
  return `<header class="sb-toolbar"><div class="sb-toolbar-title">${icon('blocks', 18)}<h2>Расширения</h2><span class="sb-toolbar-count">6</span></div><div class="sb-toolbar-actions">${searchBox('Поиск расширений', 'Найти расширение', state.extensionQuery, 'extensions')}${button('Установить плагин', { icon: 'plus', attrs: 'data-action="toast" data-message="Выбор пакета плагина доступен в приложении"' })}</div></header><div class="sb-extension-content"><div class="sb-extension-intro"><div><span class="sb-section-kicker">ИНСТРУМЕНТЫ ДЛЯ РАБОТЫ</span><h2>Больше возможностей<br>для ваших данных</h2><p>Обработка файлов, работа с составами<br>и автоматизация повторяющихся расчетов.</p></div><span class="sb-extension-hero-icon">${icon('blocks', 65)}</span></div><div class="sb-extension-filters">${['Все', 'PDF', 'Данные', 'Файлы'].map(label => `<button type="button" class="${state.extensionCategory === label ? 'is-active' : ''}" data-screen-action="extension-category" data-category="${label}">${label}</button>`).join('')}</div><div class="sb-extension-grid" data-extension-grid>${extensionCards()}</div></div><footer class="sb-page-footer"><span data-extension-count>${extensions.filter(extensionMatches).length} расширений</span><span>Установленные инструменты</span></footer>`;
}

export function renderScreen(name) {
  if (name.startsWith('screens/')) name = name.slice(8);
  switch (name) {
    case 'calendar': return shell(name, calendar(), treeSidebar(name), 'Календарь');
    case 'tasks': return shell(name, taskScreen(), treeSidebar(name), 'Задачи');
    case 'settings': return shell(name, settingsScreen(), listSidebar(settings, state.settingsCategory, 'settings-category', 'Настройки'), 'Настройки');
    case 'profile': return shell(name, profileScreen(), listSidebar(profile, state.profileCategory, 'profile-category', 'Профиль'), 'Профиль');
    case 'extensions': return shell(name, extensionsScreen(), extensionSidebar(), 'Расширения');
    default: return shell('constructor', constructor(), treeSidebar('constructor'), 'Конструктор базы данных');
  }
}

export function bindScreen(container, route) {
  const name = route.replace(/^#?\/?screens\//, '').replace(/^\//, '');
  const refresh = () => {
    const current = container.querySelector('.sb-demo');
    const active = document.activeElement;
    const keys = active instanceof HTMLElement && current?.contains(active)
      ? [...active.attributes].filter(attribute => attribute.name.startsWith('data-screen-') || ['data-record-id', 'data-category', 'data-view', 'data-filter', 'data-value'].includes(attribute.name))
      : [];
    const selector = keys.map(attribute => `[${attribute.name}="${CSS.escape(attribute.value)}"]`).join('');
    if (current) current.outerHTML = renderScreen(name);
    if (selector) container.querySelector(selector)?.focus({ preventScroll: true });
  };
  const click = event => {
    const target = event.target.closest('[data-screen-action]');
    if (!target || !container.contains(target)) return;
    const action = target.dataset.screenAction;
    switch (action) {
      case 'sidebar': state.sidebar = !state.sidebar; refresh(); break;
      case 'collection': state.collection = target.dataset.collection; refresh(); break;
      case 'record-select': state.selected = Number(target.dataset.recordId); state.recordOpen = true; refresh(); break;
      case 'record-close': state.recordOpen = false; refresh(); break;
      case 'record-edit': {
        const item = records.find(record => record.id === Number(target.dataset.recordId));
        openDemoDialog('record', { mode: 'edit', name: item.name, value: item });
        break;
      }
      case 'description-preview': state.preview = !state.preview; refresh(); break;
      case 'constructor-view': state.constructorView = target.dataset.view; refresh(); break;
      case 'calendar-prev': case 'calendar-next': {
        const direction = action === 'calendar-prev' ? -1 : 1;
        if (state.calendarView === 'week') state.calendarDate.setDate(state.calendarDate.getDate() + direction * 7);
        else if (state.calendarView === 'day') state.calendarDate.setDate(state.calendarDate.getDate() + direction);
        else if (state.calendarView === 'year') state.calendarDate.setFullYear(state.calendarDate.getFullYear() + direction);
        else state.calendarDate = new Date(state.calendarDate.getFullYear(), state.calendarDate.getMonth() + direction, 1);
        refresh(); break;
      }
      case 'calendar-today': state.calendarDate = new Date(demoToday); refresh(); break;
      case 'event-open': {
        const item = events.find(value => value.id === Number(target.dataset.eventId));
        openDemoDialog('task', { mode: 'edit', title: item.title, value: item }); break;
      }
      case 'task-open': {
        const item = tasks.find(value => value.id === Number(target.dataset.taskId));
        openDemoDialog('task', { mode: 'edit', title: item.title, value: item }); break;
      }
      case 'task-filter': state.taskFilter = target.dataset.filter; refresh(); break;
      case 'settings-category': state.settingsCategory = target.dataset.category; refresh(); break;
      case 'profile-category': state.profileCategory = target.dataset.category; refresh(); break;
      case 'density': state.density = target.dataset.value; refresh(); toast('Плотность строк изменена'); break;
      case 'extension-category': state.extensionCategory = target.dataset.category; refresh(); break;
      case 'extension-focus': {
        const item = extensions.find(value => value.id === target.dataset.extension);
        state.extensionQuery = item.name; state.extensionCategory = 'Все'; refresh(); break;
      }
      case 'extension-open': {
        const item = extensions.find(value => value.id === target.dataset.extension);
        openDemoDialog(item.action); break;
      }
      case 'secret-copy': toast('Скопирован вымышленный пример'); break;
      default: return;
    }
    event.preventDefault();
  };
  const input = event => {
    const target = event.target;
    const action = target.dataset.screenInput;
    if (action === 'records') {
      state.query = target.value;
      const query = state.query.toLowerCase().trim();
      container.querySelectorAll('[data-record-row]').forEach(row => { row.hidden = !row.dataset.search.includes(query); });
      const count = records.filter(recordMatches).length;
      const empty = container.querySelector('[data-record-empty]');
      if (empty) empty.hidden = count > 0;
      const counter = container.querySelector('[data-record-count]');
      if (counter) counter.textContent = `${count ? `1 – ${count}` : '0'} из ${count}`;
    } else if (action === 'description') {
      const item = records.find(record => record.id === state.selected);
      item.description = target.value;
      const saved = container.querySelector('[data-save-state]');
      if (saved) saved.textContent = 'Изменения сохранены';
    } else if (action === 'tasks') {
      state.taskQuery = target.value;
      container.querySelector('[data-task-list]').innerHTML = taskCards();
      container.querySelector('[data-task-count]').textContent = `Показано ${tasks.filter(taskMatches).length} из ${tasks.length}`;
    } else if (action === 'extensions') {
      state.extensionQuery = target.value;
      container.querySelector('[data-extension-grid]').innerHTML = extensionCards();
      container.querySelector('[data-extension-count]').textContent = `${extensions.filter(extensionMatches).length} расширений`;
    } else if (action === 'font') {
      state.fontDelta = Number(target.value);
      container.querySelector('.sb-demo').style.setProperty('--sb-font-size', `${12 + state.fontDelta}px`);
      container.querySelector('.sb-demo').style.setProperty('--sb-type-scale', (12 + state.fontDelta) / 12);
      container.querySelector('[data-font-label]').textContent = `${12 + state.fontDelta} пт`;
    } else if (action === 'zoom') {
      state.zoom = Number(target.value);
      container.querySelector('[data-zoom-label]').textContent = `${state.zoom}%`;
      container.querySelector('.sb-demo').style.setProperty('--sb-zoom', state.zoom / 100);
    }
  };
  const change = event => {
    const target = event.target;
    switch (target.dataset.screenChange) {
      case 'calendar-view': state.calendarView = target.value; refresh(); break;
      case 'task-done': {
        const task = tasks.find(value => value.id === Number(target.dataset.taskId));
        task.done = target.checked; task.stage = target.checked ? 'Готово' : 'В работе';
        refresh(); toast(task.done ? 'Задача завершена' : 'Задача возвращена в работу'); break;
      }
      case 'all-records': container.querySelectorAll('[data-screen-change="record-check"]').forEach(box => { if (!box.closest('tr').hidden) box.checked = target.checked; }); break;
      case 'notifications': state.notification = target.checked; toast('Настройки уведомлений сохранены'); break;
      case 'background': state.background = target.checked; toast('Режим работы изменен'); break;
      case 'setting': toast('Настройка изменена'); break;
      default: break;
    }
  };
  const submit = event => {
    if (!event.target.matches('[data-profile-form]')) return;
    event.preventDefault();
    if (event.target.reportValidity()) toast('Данные профиля сохранены');
  };
  container.addEventListener('click', click);
  container.addEventListener('input', input);
  container.addEventListener('change', change);
  container.addEventListener('submit', submit);
  return () => {
    container.removeEventListener('click', click);
    container.removeEventListener('input', input);
    container.removeEventListener('change', change);
    container.removeEventListener('submit', submit);
  };
}
