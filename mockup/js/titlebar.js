import { icon } from './icons.js';
import { esc } from './ui.js';
import { liveData, selectRecord, selectCollection, selectGroup, showInCalendar, showInTasks } from './screens.js';
import { appZoom, setAppZoom, stepAppZoom, onAppZoom, zoomLimits } from './app-zoom.js';
import { buildIndex, runSearch, suggest, snippet, highlights, kinds } from './search.js';

// Полоса заголовка главного окна. Клиентская область продлена на место системного заголовка
// (ExtendClientAreaToDecorationsHint): кнопки окна рисует система поверх полосы — справа в Windows,
// слева в macOS, полоса оставляет им место. В программе — Controls/Components/AppTitleBar.axaml и
// DataSearchPanel.axaml в Views/MainWindow.axaml. Стили — styles/components/titlebar.css.

const isMac = () => document.documentElement.dataset.os === 'mac';
// Подписи клавиш — как у программы (ShortcutGesture.Display): на Mac «Ctrl» читается как «Cmd».
const keys = {
  search: () => isMac() ? 'Cmd+Shift+F' : 'Ctrl+Shift+F',
  zoomIn: () => isMac() ? 'Cmd++' : 'Ctrl++',
  zoomOut: () => isMac() ? 'Cmd+-' : 'Ctrl+-',
  zoomReset: () => isMac() ? 'Cmd+Shift+0' : 'Ctrl+Shift+0',
};
const percent = value => value + '\u00a0%';
const dark = () => document.documentElement.dataset.theme === 'dark';

// Значок программы — Assets/Branding/icon.ico: кадры 16 и 32, браузер берет нужный по плотности
// экрана, как система у заголовка окна. Оба кадра хранятся один раз — в ссылках на значок страницы.
export function appIcon(image) {
  const links = [...document.querySelectorAll('link[rel="icon"]')];
  const small = links.find(link => link.sizes.value === '16x16') || links[0];
  const large = links.find(link => link.sizes.value === '32x32');
  if (!image || !small) return;
  image.src = small.href;
  if (large) image.srcset = `${small.href} 1x, ${large.href} 2x`;
}

// Поле поиска — обычное поле ввода: щелчок ставит в него курсор, рамка становится синей, найденное
// раскрывается списком под полем. Панель найденного стоит в разметке сразу за полем: Tab из поля ведет
// к ее разделам. Кнопки темы и масштаба — без рамки, под указателем серая подложка; черты отделяют тему
// от масштаба и масштаб от кнопок окна Windows. Пока открыт поиск, полоса затемнена вместе с окном и
// местом кнопок окна: яркими остаются поле и список найденного, кнопки окна рамка рисует поверх.
function renderTitlebar() {
  return `<header class="sb-titlebar" aria-label="Заголовок окна"><div class="sb-search-scrim" hidden></div>
    <div class="sb-titlebar-start"><span class="sb-titlebar-app"><img class="sb-titlebar-icon" data-app-icon width="16" height="16" draggable="false" alt=""><span class="sb-titlebar-name">SmartBase</span></span></div>
    <div class="sb-titlebar-center">
      <div class="sb-screen-search sb-titlebar-search" data-titlebar="search">${icon('IconSearch', 16)}<input type="text" class="sb-search-input" role="combobox" aria-expanded="false" aria-haspopup="dialog" aria-controls="sb-search-results" aria-autocomplete="list" aria-label="Поиск по данным" placeholder="Поиск по данным" autocomplete="off" spellcheck="false"><kbd></kbd></div>
      <section class="sb-search-panel" role="dialog" aria-label="Поиск по данным" hidden></section>
    </div>
    <div class="sb-titlebar-end"><button type="button" class="sb-titlebar-button" data-titlebar="theme" role="switch" aria-label="Темная тема"></button><span class="sb-titlebar-rule" aria-hidden="true"></span>
      <div class="sb-titlebar-zoom" role="group" aria-label="Масштаб интерфейса">
        <button type="button" class="sb-titlebar-button" data-titlebar="zoom-out" aria-label="Уменьшить масштаб">${icon('IconMinus', 16)}</button>
        <button type="button" class="sb-titlebar-zoom-value" data-titlebar="zoom-reset"></button>
        <button type="button" class="sb-titlebar-button" data-titlebar="zoom-in" aria-label="Увеличить масштаб">${icon('IconPlus', 16)}</button>
      </div><span class="sb-titlebar-rule sb-titlebar-rule-caption" aria-hidden="true"></span>
    </div>
  </header>`;
}
// Окно целиком: полоса заголовка и прежняя клиентская область 1331 × 813, которую масштабирует ScaleHost.
export function renderWindow(content) {
  const template = document.createElement('template');
  template.innerHTML = renderTitlebar();
  labels(template.content.querySelector('.sb-titlebar'));
  appIcon(template.content.querySelector('[data-app-icon]'));
  // Затемнение: пока открыт поиск, рабочая область за списком найденного темнее, полоса — тоже.
  return `<div class="sb-window" data-source="Views/MainWindow.axaml" style="--app-zoom:${appZoom() / 100}">${template.innerHTML}${content}<div class="sb-search-scrim" hidden></div></div>`;
}

// Подписи зависят от системы окна, темы и масштаба. При смене обновляются на месте: фокус остается на кнопке.
function labels(bar = document.querySelector('#prototype-root .sb-titlebar')) {
  if (!bar) return;
  const value = appZoom();
  const field = bar.querySelector('[data-titlebar="search"]'), query = field.querySelector('.sb-search-input');
  query.title = `Поиск по данным (${keys.search()})`;
  query.setAttribute('aria-keyshortcuts', isMac() ? 'Meta+Shift+F' : 'Control+Shift+F');
  field.querySelector('kbd').textContent = keys.search();
  const out = bar.querySelector('[data-titlebar="zoom-out"]'), into = bar.querySelector('[data-titlebar="zoom-in"]');
  const reset = bar.querySelector('[data-titlebar="zoom-reset"]');
  out.title = `Уменьшить масштаб (${keys.zoomOut()})`;
  into.title = `Увеличить масштаб (${keys.zoomIn()})`;
  out.disabled = value <= zoomLimits.min;
  into.disabled = value >= zoomLimits.max;
  reset.textContent = percent(value);
  reset.title = `Вернуть 100 % (${keys.zoomReset()})`;
  reset.setAttribute('aria-label', `Масштаб ${percent(value)}, вернуть 100 %`);
  const theme = bar.querySelector('[data-titlebar="theme"]');
  const themeIcon = dark() ? 'IconMoon' : 'IconSun';
  if (!theme.querySelector(`[data-icon-resource="${themeIcon}"]`)) theme.innerHTML = icon(themeIcon, 16);
  theme.setAttribute('aria-checked', String(dark()));
  theme.title = dark() ? 'Включить светлую тему' : 'Включить темную тему';
}

// Записи ищет база: в программе — через 250 мс после паузы в наборе, в фоне, на своем подключении
// (Database/DataSearchService.cs), а группы, коллекции и свойства находятся в памяти сразу. Макет
// ждет столько же и еще время чтения, чтобы было видно, как панель ждет базу. Адрес с
// ?search-delay=3000 показывает медленную базу: ответ через 3 с.
function recordsDelay() {
  const value = new URLSearchParams(location.search).get('search-delay');
  return value !== null && value.trim() !== '' && Number.isFinite(Number(value)) ? Math.max(0, Number(value)) : 250 + 550;
}
// Разделы панели: «Все» и виды данных в порядке дерева.
const scopes = [{ key: 'all', title: 'Все' }, ...kinds];
const kindOf = key => kinds.find(kind => kind.key === key);
// Путь в дереве до найденного: на строке — без базы (у группы — база), в подсказке — полный.
const pathOf = item => item.kind === 'group' ? [item.base] : item.kind === 'collection' ? [item.base, item.group] : [item.base, item.group, item.collection];

// open — перейти к разделу макета, where — ключ открытого раздела («screen/calendar», «screen/tasks»…).
export function startTitlebar({ open, where = () => '' }) {
  const root = document.getElementById('prototype-root');
  const state = { query: '', scope: 'all', expanded: new Set(), recent: [], active: -1, actions: [], recordsFor: null, recordsQuery: null };
  const panel = () => root.querySelector('.sb-search-panel');
  // Запрос набирают в самом поле на полосе: оно не прячется и не меняет размер, у него синеет рамка.
  const input = () => root.querySelector('.sb-titlebar-search .sb-search-input');
  // Затемнение окна и полосы открывается и закрывается вместе со списком найденного.
  const scrim = open => { for (const layer of root.querySelectorAll('.sb-search-scrim')) layer.hidden = !open; };
  // Куда вернуть фокус по Escape: последний элемент вне поиска, на котором он был.
  let appFocused = false, flashTimer, recordsTimer, returnTo = null;

  function mark(text, terms) {
    let html = '', at = 0;
    for (const [start, end] of highlights(text, terms)) {
      html += esc(text.slice(at, start)) + '<mark>' + esc(text.slice(start, end)) + '</mark>';
      at = end;
    }
    return html + esc(text.slice(at));
  }
  function panelHtml() {
    return `<div class="sb-search-scopes" role="radiogroup" aria-label="Где искать">${scopes.map(scope => `<button type="button" class="sb-search-scope" role="radio" data-search-scope="${scope.key}" aria-checked="false">${scope.icon ? icon(scope.icon, 14) : ''}<span>${esc(scope.title)}</span><span class="sb-search-scope-count"></span></button>`).join('')}</div>
      <div class="sb-search-results" id="sb-search-results" role="listbox" aria-label="Найдено"></div>
      <footer class="sb-search-foot"><span class="sb-search-count" role="status"></span><span class="sb-search-keys">${keyHint([arrow('IconArrowUp', 'Вверх'), arrow('IconArrowDown', 'Вниз')], 'выбрать')}${keyHint(['<kbd>Enter</kbd>'], 'открыть')}${keyHint(['<kbd>Esc</kbd>'], 'закрыть')}</span></footer>`;
  }
  // Клавиши в нижней строке — маленькие плашки одной высоты; стрелки — значками, а не знаками шрифта.
  const arrow = (name, label) => `<kbd class="sb-search-arrow" aria-label="${label}">${icon(name, 12, 'bold')}</kbd>`;
  const keyHint = (keys, text) => `<span class="sb-search-key">${keys.join('')}<span>${text}</span></span>`;
  // extra — пояснение или ссылка-действие справа в заголовке раздела.
  const section = (title, content, extra = '') => content ? `<div class="sb-search-section" role="group" aria-label="${esc(title)}"><div class="sb-search-heading" role="presentation">${esc(title)}${extra}</div>${content}</div>` : '';
  const note = text => `<span class="sb-search-heading-note">${esc(text)}</span>`;
  const headingAction = (attributes, text) => `<button type="button" class="sb-search-heading-action" ${attributes}>${esc(text)}</button>`;
  // Пока запрос пуст, «Где искать» — плитки разделов: что в разделе ищется и сколько этого в базе. Выбранная
  // плитка — раздел поиска, тот же, что у кнопок разделов над найденным; полностью «где ищет» — в подсказке.
  const tileScopes = [{ key: 'all', title: 'Все', icon: 'IconDatabase', hint: 'везде сразу', where: 'группы, коллекции, свойства и записи' }, ...kinds];
  const tiles = index => `<div class="sb-search-tiles" role="radiogroup" aria-label="Где искать">${tileScopes.map(scope => {
    const current = scope.key === state.scope;
    const amount = scope.key === 'all' ? index.items.length : index.items.filter(item => item.kind === scope.key).length;
    return `<button type="button" class="sb-search-tile" role="radio" data-search-tile="${scope.key}" aria-checked="${current}" tabindex="${current ? 0 : -1}" title="${esc(`${scope.title}: ${scope.where}`)}">`
      + `<span class="sb-search-tile-top">${icon(scope.icon, 16)}<span class="sb-search-tile-title">${esc(scope.title)}</span></span>`
      + `<span class="sb-search-tile-low"><span class="sb-search-tile-hint">${esc(scope.hint)}</span><span class="sb-search-tile-count">${amount}</span></span></button>`;
  }).join('')}</div>`;
  // Вторая строка: у записи — в каком свойстве совпало, у остальных — что это и сколько в нем.
  function context({ item, fields, terms }) {
    if (item.kind === 'record') {
      // Одно свойство с совпадением; если совпало только название — статус и дата для узнавания.
      const shown = fields.length ? fields.slice(0, 1) : item.fields.filter(field => ['status', 'date'].includes(field.key) && field.text);
      return shown.map(field => `<span class="sb-search-match">${icon(field.icon, 14)}<span class="sb-search-field-name">${esc(field.name)}:</span> ${fields.length ? mark(snippet(field.text, terms, 80), terms) : esc(field.text)}</span>`).join('');
    }
    if (item.kind === 'property') return `<span class="sb-search-match">Тип «${mark(item.type, terms)}» · ${esc(item.info)}</span>`;
    return item.info ? `<span class="sb-search-match">${esc(item.info)}</span>` : '';
  }
  // Где живет запись — значками разделов, в том же порядке и цвете, что в левой панели: календарь (если
  // у записи есть дата календаря), задачи (если есть исполнитель) и конструктор (всегда). Дата,
  // исполнитель и стадия — в подсказке. Щелчок по значку открывает запись именно там.
  const marksHtml = marks => [['calendar', 'IconCalendarDate', 'Календарь'], ['task', 'IconSquareCheck', 'Задача'], ['constructor', 'IconDatabaseCheck', 'Конструктор']]
    .map(([key, image, title]) => [key, image, title, key === 'constructor' ? '' : marks?.[key]])
    .filter(([key, , , detail]) => key === 'constructor' || detail).map(([key, image, title, detail]) =>
      `<span class="sb-search-mark" data-search-open="${key}" title="${esc(detail ? `${title} · ${detail}` : title)}">${icon(image, 14)}</span>`).join('');
  function resultHtml(hit) {
    const { item, terms } = hit;
    const near = pathOf(item).slice(item.kind === 'group' ? 0 : 1);
    const place = `<span class="sb-search-place" title="${esc(pathOf(item).join(' › '))}">${esc(near.join(' › '))}</span>`;
    const marks = item.kind === 'record' ? marksHtml(item.marks) : '';
    return `${icon(item.icon, 16)}<span class="sb-search-text"><span class="sb-search-title">${mark(item.title, terms)}</span><span class="sb-search-context">${context(hit)}</span></span>${marks ? `<span class="sb-search-side">${place}<span class="sb-search-marks">${marks}</span></span>` : place}`;
  }
  // Ответ «нет» и ожидание базы стоят только по центру панели: нижняя строка их не повторяет.
  function empty(result) {
    const scope = kindOf(state.scope);
    const elsewhere = scope ? result.total : 0;
    return `<div class="sb-search-empty"><strong>${scope ? `В разделе «${esc(scope.title)}» таких данных нет` : 'Таких данных нет'}</strong><span>${elsewhere ? `В других разделах — ${elsewhere}: выберите «Все».` : 'Проверьте написание или уберите часть условий.'}</span></div>`;
  }
  const searching = () => '<div class="sb-search-empty sb-search-searching"><strong>Поиск…</strong></div>';
  // Группы, коллекции и свойства уже найдены, записи еще ищутся — под найденным.
  const searchingMore = () => '<div class="sb-search-pending">Поиск…</div>';
  // Ответ без записей: так панель выглядит, пока база их ищет.
  function withoutRecords(result) {
    const counts = { ...result.counts, record: 0 };
    counts.all = result.counts.all - result.counts.record;
    return { ...result, sections: result.sections.filter(section => section.key !== 'record'), counts, total: counts.all };
  }
  // Поиск записей ждет паузы в наборе; запрос без условий записей не ищет. Новый текст отменяет прежний поиск.
  function queueRecords(effective) {
    if (!effective) { clearTimeout(recordsTimer); state.recordsFor = state.query; state.recordsQuery = null; return; }
    if (state.query === state.recordsFor || state.query === state.recordsQuery) return;
    clearTimeout(recordsTimer);
    state.recordsQuery = state.query;
    recordsTimer = setTimeout(() => {
      state.recordsFor = state.recordsQuery;
      state.recordsQuery = null;
      update({ keep: true });
    }, recordsDelay());
  }
  // Строка выбора узнается по смыслу: пришедшие записи не сбивают выбранную строку.
  const keyOf = action => !action ? null : action.type === 'open' ? 'open:' + action.hit.item.id
    : action.type === 'more' ? 'more:' + action.group : action.type + ':' + (action.text ?? action.insert);

  function update({ keep = false } = {}) {
    const box = panel(), field = input();
    if (!box || box.hidden || !field) return;
    const before = keep ? keyOf(state.actions[state.active]) : null;
    state.query = field.value;
    const index = buildIndex(liveData());
    const full = runSearch(state.query, index, { scope: state.scope });
    queueRecords(full.effective);
    const waiting = full.effective && state.recordsFor !== state.query;
    const result = waiting ? withoutRecords(full) : full;
    // Числа «Все» и «Записи» известны, когда база ответила; ожидание видно в разделах «Все» и «Записи».
    const pending = key => waiting && (key === 'all' || key === 'record');
    const hints = suggest(state.query, field.selectionStart ?? state.query.length, index);
    const actions = [];
    const add = (action, html, kind) => {
      const number = actions.push(action) - 1;
      return `<div class="sb-search-item ${kind}" role="option" id="sb-search-option-${number}" data-search-item="${number}" aria-selected="false">${html}</div>`;
    };
    let body = section('Подсказки', hints.map(hint => add({ type: 'replace', ...hint },
      `${hint.icon ? icon(hint.icon, 14) : ''}<code class="sb-search-token">${esc(hint.label)}</code><span class="sb-search-hint">${esc(hint.hint)}</span>`, 'sb-search-suggestion')).join(''));
    if (!state.query.trim()) {
      // Пустой запрос: «Где искать» и недавние запросы. Справки по записи запроса в панели нет.
      body += section('Где искать', tiles(index), note('щелчок — искать только там'))
        + section('Недавние запросы', state.recent.map(text => add({ type: 'query', text }, `${icon('IconHistory', 14)}<span class="sb-search-hint-text">${esc(text)}</span>`, 'sb-search-recent')).join(''),
          headingAction('data-search-clear="recent"', 'Очистить'));
    }
    if (result.effective) {
      const found = result.sections.map(group => {
        // В «Все» длинные разделы свернуты; раздел, выбранный сверху, показан целиком.
        const limit = state.scope !== 'all' || state.expanded.has(group.key) ? Infinity : group.key === 'record' ? 8 : 5;
        const more = group.items.length > limit ? add({ type: 'more', group: group.key }, `<span class="sb-search-more">Показать еще ${group.items.length - limit}</span>`, 'sb-search-more-row') : '';
        return `<div class="sb-search-group" role="group" aria-label="${esc(group.title)}"><div class="sb-search-heading" role="presentation">${icon(group.icon, 14)}<strong>${esc(group.title)}</strong><span class="sb-search-group-count">${group.items.length}</span></div>${group.items.slice(0, limit).map(hit => add({ type: 'open', hit }, resultHtml(hit), 'sb-search-result')).join('')}${more}</div>`;
      }).join('');
      body += found ? found + (pending(state.scope) ? searchingMore() : '') : pending(state.scope) ? searching() : empty(result);
    }
    state.actions = actions;
    box.querySelector('.sb-search-results').innerHTML = body;
    box.querySelector('.sb-search-scopes').hidden = !state.query.trim();
    for (const chip of box.querySelectorAll('[data-search-scope]')) {
      const key = chip.dataset.searchScope, current = key === state.scope;
      chip.setAttribute('aria-checked', String(current));
      chip.tabIndex = current ? 0 : -1;
      const known = result.effective && !pending(key);
      chip.querySelector('.sb-search-scope-count').textContent = known ? String(result.counts[key]) : '';
      chip.classList.toggle('sb-search-scope-empty', known && !result.counts[key]);
    }
    // Нижняя строка — только сколько найдено: «Поиск…» и «Таких данных нет» стоят по центру панели.
    const shown = state.scope === 'all' ? result.total : result.counts[state.scope];
    box.querySelector('.sb-search-count').textContent = !result.effective
      ? (state.query.trim() ? 'Допишите условие или выберите подсказку' : 'Введите название или любое значение записи')
      : shown ? `Найдено: ${shown}${shown === result.total || waiting ? '' : ` из ${result.total}`}` : '';
    // Первым выбран вариант, который откроет Enter: подсказка, иначе первый найденный. Пришедшие
    // записи выбор не сбивают: выбранная строка остается выбранной и на новом месте.
    const kept = before ? actions.findIndex(action => keyOf(action) === before) : -1;
    const first = actions.findIndex(action => action.type === 'replace');
    setActive(kept >= 0 ? kept : first >= 0 ? first : result.effective ? actions.findIndex(action => action.type === 'open') : -1, false);
  }
  function chooseScope(key, focusChip) {
    state.scope = key;
    update();
    // Пока запрос пуст, разделы — плитки, иначе — кнопки над найденным.
    if (focusChip) panel().querySelector(`[data-search-tile="${key}"], .sb-search-scopes:not([hidden]) [data-search-scope="${key}"]`)?.focus({ preventScroll: true });
    else input()?.focus({ preventScroll: true });
  }
  function setActive(number, scroll = true) {
    const box = panel();
    if (!box) return;
    state.active = number;
    for (const item of box.querySelectorAll('[data-search-item]')) item.setAttribute('aria-selected', String(Number(item.dataset.searchItem) === number));
    const current = box.querySelector(`[data-search-item="${number}"]`);
    input()?.setAttribute('aria-activedescendant', current ? current.id : '');
    if (current && scroll) current.scrollIntoView({ block: 'nearest' });
  }
  function move(direction) {
    const count = state.actions.length;
    if (!count) return;
    setActive(state.active < 0 ? (direction > 0 ? 0 : count - 1) : (state.active + direction + count) % count);
  }
  function write(text, caret) {
    const field = input();
    field.value = text;
    field.focus({ preventScroll: true });
    field.setSelectionRange(caret, caret);
    update();
  }
  // target — куда открыть запись по щелчку на значке раздела: calendar, task или constructor; без него —
  // там, где пользователь.
  function activate(number, target) {
    const action = state.actions[number], field = input();
    if (!action || !field) return;
    const value = field.value;
    if (action.type === 'replace') write(value.slice(0, action.start) + action.insert + value.slice(action.end), action.start + action.insert.length);
    if (action.type === 'query') write(action.text, action.text.length);
    if (action.type === 'more') { state.expanded.add(action.group); update(); setActive(Math.min(number, state.actions.length - 1)); }
    if (action.type === 'open') reveal(action.hit, target);
  }
  // Найденное открывается там, где живет, и выделено так же, как щелчком по нему: группа и коллекция —
  // строкой дерева, запись — строкой таблицы, списка или карточкой своей коллекции и страницей записи
  // справа, свойство — заголовком столбца в таблице коллекции. Запись открывается там, где пользователь:
  // в календаре — событием на его дате, в задачах — карточкой задачи; иначе и если она там скрыта —
  // в конструкторе. Значок раздела в строке выбирает место явно.
  function reveal({ item, fields }, target) {
    const query = state.query.trim();
    if (query) state.recent = [query, ...state.recent.filter(text => text !== query)].slice(0, 5);
    closeSearch(false);
    const how = item.reveal;
    if (how.type === 'record') {
      const here = where();
      const goal = target || (here.startsWith('screen/calendar') && item.marks?.calendar ? 'calendar' : here === 'screen/tasks' && item.marks?.task ? 'task' : 'constructor');
      if (goal !== 'constructor' && revealIn(goal, how.id, here)) return;
      selectRecord(how.id);
      open('screen/constructor-record');
      requestAnimationFrame(() => {
        const row = root.querySelector(`.sb-collection-content [data-record-id="${how.id}"]`);
        // Запись, скрытую отбором столбца, видно только на странице записи: отбор не сбрасывается.
        if (row?.hidden) root.dispatchEvent(new CustomEvent('prototype:status', { detail: 'Запись скрыта отбором таблицы: она открыта на странице записи, отбор не изменен.', bubbles: true }));
        else if (row) toMiddle(row);
        if (fields[0]) flash(`.sb-record-pane .sb-property-card[data-property="${CSS.escape(fields[0].key)}"]`);
      });
    } else if (how.type === 'property') {
      selectCollection(how.collection);
      open('screen/constructor');
      flash(`.sb-column-heading[data-column="${CSS.escape(how.key)}"]`);
    } else {
      open(how.type === 'group' ? selectGroup(how.name) : selectCollection(how.name));
      requestAnimationFrame(() => toMiddle(root.querySelector(`.sb-tree-${how.type}[data-name="${CSS.escape(how.name)}"]`)));
    }
  }
  // Событие выделено в календаре, как щелчком по нему; в «Годе» событий нет — раскрыт его день. Задача —
  // карточкой в списке задач. false — запись там скрыта: она откроется в конструкторе с пояснением.
  function revealIn(goal, id, here) {
    const shown = goal === 'calendar' ? showInCalendar(id, here) : showInTasks(id);
    if (!shown) return false;
    if (shown.hidden) { say(shown.hidden); return false; }
    open(shown.route);
    requestAnimationFrame(() => {
      const stage = root.querySelector('.sb-stage') || root;
      let found;
      if (goal === 'calendar') {
        const items = [...stage.querySelectorAll('[data-calendar-select]')];
        items.forEach(element => element.setAttribute('aria-selected', String(element.dataset.calendarSelect === String(id))));
        found = items.find(element => element.dataset.calendarSelect === String(id));
        if (!found) {
          const day = [...stage.querySelectorAll('.sb-extra-year-cell > summary')].find(summary => summary.getAttribute('aria-label') === shown.date.toLocaleDateString('ru-RU'));
          if (day) { day.parentElement.open = true; found = day; }
        }
      } else {
        const cards = [...stage.querySelectorAll('[data-sb-task-edit]')];
        cards.forEach(card => card.classList.toggle('sb-task-selected', card.dataset.recordId === String(id)));
        found = cards.find(card => card.dataset.recordId === String(id));
      }
      if (found) { toMiddle(found); found.focus({ preventScroll: true }); }
    });
    return true;
  }
  const say = message => root.dispatchEvent(new CustomEvent('prototype:status', { detail: message, bubbles: true }));
  // Найденное после перехода прокручено к середине своих областей.
  function toMiddle(target) {
    for (let scroller = target?.parentElement; scroller && scroller !== root; scroller = scroller.parentElement) {
      const style = getComputedStyle(scroller);
      const scale = scroller.getBoundingClientRect().height / scroller.offsetHeight || 1;
      const box = target.getBoundingClientRect(), frame = scroller.getBoundingClientRect();
      if (/(auto|scroll)/.test(style.overflowY) && scroller.scrollHeight > scroller.clientHeight)
        scroller.scrollTop += (box.top - frame.top - Math.max(0, (frame.height - box.height) / 2)) / scale;
      if (/(auto|scroll)/.test(style.overflowX) && scroller.scrollWidth > scroller.clientWidth)
        scroller.scrollLeft += (box.left - frame.left - Math.max(0, (frame.width - box.width) / 2)) / scale;
    }
  }
  // Свойство, в котором совпало, и столбец свойства подсвечиваются ненадолго.
  function flash(selector) {
    requestAnimationFrame(() => {
      const target = root.querySelector(selector);
      if (!target) return;
      toMiddle(target);
      clearTimeout(flashTimer);
      root.querySelectorAll('.sb-search-found').forEach(element => element.classList.remove('sb-search-found'));
      target.classList.add('sb-search-found');
      flashTimer = setTimeout(() => target.classList.remove('sb-search-found'), 1800);
    });
  }
  // Открытое поле показывает прежний запрос выделенным: набор его заменяет. Закрытое — подпись «Поиск по данным».
  function openSearch({ select = true } = {}) {
    const box = panel(), field = input();
    if (!box || !field || document.getElementById('surface')?.dataset.state !== 'open') return false;
    if (box.hidden) {
      box.innerHTML = panelHtml();
      box.hidden = false;
      scrim(true);
      // Строение и записи читаются заново при каждом открытии панели, как в программе.
      state.recordsFor = null;
      field.setAttribute('aria-expanded', 'true');
      field.value = state.query;
      update();
    }
    if (document.activeElement !== field) field.focus({ preventScroll: true });
    if (select) field.select();
    return true;
  }
  // Escape и щелчок по затемнению возвращают фокус туда, где он был до поиска; переход к найденному и
  // щелчок по полосе уводят его из поля.
  function closeSearch(restoreFocus) {
    const box = panel(), field = input();
    if (!box || box.hidden) return;
    box.hidden = true;
    box.replaceChildren();
    scrim(false);
    clearTimeout(recordsTimer);
    state.recordsQuery = null;
    if (!field) return;
    field.value = '';
    field.setAttribute('aria-expanded', 'false');
    field.removeAttribute('aria-activedescendant');
    if (document.activeElement !== field) return;
    if (restoreFocus && returnTo?.isConnected && !returnTo.closest('[hidden]')) returnTo.focus({ preventScroll: true });
    if (document.activeElement === field) field.blur();
  }

  // Щелчок по закрытому полю открывает поиск: курсор не ставится в место щелчка, прежний запрос выделен целиком.
  root.addEventListener('mousedown', event => {
    const field = event.target.closest('[data-titlebar="search"]');
    if (!field || event.button !== 0) return;
    if (panel().hidden) { event.preventDefault(); openSearch(); }
    else if (!event.target.matches('.sb-search-input')) { event.preventDefault(); input().focus({ preventScroll: true }); }
  });
  // Фокус с клавиатуры (Tab) тоже открывает поиск.
  root.addEventListener('focusin', event => { if (event.target.matches('.sb-titlebar-search .sb-search-input') && panel().hidden) openSearch(); });
  document.addEventListener('focusin', event => { if (event.target instanceof Element && !event.target.closest('.sb-titlebar-search,.sb-search-panel')) returnTo = event.target; }, true);

  root.addEventListener('click', event => {
    const control = event.target.closest('[data-titlebar]');
    if (control && control.dataset.titlebar !== 'search') {
      const name = control.dataset.titlebar;
      if (name === 'theme') document.getElementById('theme-toggle').click();
      if (name === 'zoom-in') stepAppZoom(1);
      if (name === 'zoom-out') stepAppZoom(-1);
      if (name === 'zoom-reset') setAppZoom(zoomLimits.standard);
      return;
    }
    const scope = event.target.closest('[data-search-scope],[data-search-tile]');
    if (scope) { chooseScope(scope.dataset.searchScope ?? scope.dataset.searchTile, event.detail === 0); return; }
    // «Очистить» у недавних запросов: раздел пропадает, курсор возвращается в поле.
    if (event.target.closest('[data-search-clear]')) {
      state.recent = [];
      update();
      input()?.focus({ preventScroll: true });
      return;
    }
    const item = event.target.closest('[data-search-item]');
    if (item) activate(Number(item.dataset.searchItem), event.target.closest('[data-search-open]')?.dataset.searchOpen);
    // Курсор, поставленный щелчком, меняет условие, к которому нужна подсказка.
    if (event.target.matches('.sb-search-input') && event.target.selectionStart === event.target.selectionEnd) update();
  });
  // Щелчок по строкам и разделам не уводит фокус из поля запроса.
  root.addEventListener('mousedown', event => {
    if (event.target.closest('.sb-search-item,.sb-search-scope,.sb-search-tile,.sb-search-heading-action,.sb-search-scrim')) event.preventDefault();
  });
  root.addEventListener('pointermove', event => {
    const item = event.target.closest('.sb-search-item');
    if (item && Number(item.dataset.searchItem) !== state.active) setActive(Number(item.dataset.searchItem), false);
  });
  // Набор в поле, у которого список уже закрыт, открывает его с набранным текстом.
  root.addEventListener('input', event => {
    if (!event.target.matches('.sb-search-input')) return;
    if (panel().hidden) { state.query = event.target.value; openSearch({ select: false }); } else update();
  });
  // Курсор, перенесенный стрелками или щелчком, меняет условие, к которому нужна подсказка.
  root.addEventListener('keyup', event => {
    if (event.target.matches('.sb-search-input') && ['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) update();
  });
  root.addEventListener('keydown', event => {
    if (!event.target.closest('.sb-search-panel,.sb-titlebar-search') || panel().hidden || event.isComposing) return;
    // Escape закрывает только поиск: страница просмотра не выходит из режима без панелей.
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); closeSearch(true); return; }
    // Разделы — одна группа выбора: стрелки и Home/End переключают раздел.
    if (event.target.closest('[data-search-scope],[data-search-tile]') && ['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) {
      event.preventDefault();
      const order = scopes.map(scope => scope.key), at = order.indexOf(state.scope);
      chooseScope(order[event.key === 'Home' ? 0 : event.key === 'End' ? order.length - 1 : (at + (event.key === 'ArrowRight' ? 1 : -1) + order.length) % order.length], true);
      return;
    }
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') { event.preventDefault(); move(event.key === 'ArrowDown' ? 1 : -1); return; }
    if (!event.target.matches('.sb-search-input')) return;
    if (event.key === 'Enter') { event.preventDefault(); activate(state.active); return; }
    if (event.key === 'Tab' && !event.shiftKey) {
      const hint = state.actions[state.active]?.type === 'replace' ? state.active : state.actions.findIndex(action => action.type === 'replace');
      if (hint >= 0) { event.preventDefault(); activate(hint); }
    }
  });
  root.addEventListener('dblclick', event => {
    // Двойной щелчок по пустому месту полосы разворачивает окно, как по системному заголовку.
    if (event.target.closest('.sb-titlebar') && !event.target.closest('button,input,.sb-titlebar-search,.sb-search-panel')) document.getElementById('window-max')?.click();
  });
  // Щелчок мимо списка закрывает поиск. Щелчок по затемнению только закрывает: то, что под ним, не
  // нажимается и фокус не получает.
  const outside = event => {
    const box = panel();
    if (box && !box.hidden && !event.target.closest?.('.sb-search-panel,[data-titlebar="search"]')) closeSearch(Boolean(event.target.closest?.('.sb-search-scrim')));
  };
  document.addEventListener('pointerdown', outside, true);
  document.addEventListener('focusin', outside);
  // Сочетания масштаба работают, когда последним нажимали в окне программы, а не на странице просмотра.
  const track = event => { appFocused = Boolean(event.target.closest?.('#app-window')); };
  document.addEventListener('pointerdown', track, true);
  document.addEventListener('focusin', track, true);
  document.addEventListener('keydown', event => {
    if (event.defaultPrevented || event.isComposing || !document.getElementById('modal-layer').hidden) return;
    // Поля страницы просмотра (редактор CSS, каталог) оставляют клавиши себе.
    if (event.target.closest?.('.studio') && event.target.matches('input,textarea,select,[contenteditable=true]')) return;
    const command = event.ctrlKey || event.metaKey;
    if (command && event.shiftKey && !event.altKey && event.code === 'KeyF') {
      if (openSearch()) event.preventDefault();
      return;
    }
    if (!command || event.altKey || !appFocused || !root.querySelector('.sb-window')) return;
    if (event.code === 'Equal' || event.code === 'NumpadAdd') { event.preventDefault(); stepAppZoom(1); }
    else if ((event.code === 'Minus' || event.code === 'NumpadSubtract') && !event.shiftKey) { event.preventDefault(); stepAppZoom(-1); }
    else if (event.code === 'Digit0' && event.shiftKey) { event.preventDefault(); setAppZoom(zoomLimits.standard); }
  });
  onAppZoom(value => {
    root.querySelector('.sb-window')?.style.setProperty('--app-zoom', String(value / 100));
    labels();
    root.dispatchEvent(new CustomEvent('prototype:status', { detail: `Масштаб интерфейса ${percent(value)}`, bubbles: true }));
  });
  new MutationObserver(() => labels()).observe(document.documentElement, { attributeFilter: ['data-theme', 'data-os'] });
}
