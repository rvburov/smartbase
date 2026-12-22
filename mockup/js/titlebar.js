import { icon } from './icons.js';
import { esc } from './ui.js';
import { liveData, selectRecord, selectCollection } from './screens.js';
import { appZoom, setAppZoom, stepAppZoom, onAppZoom, zoomLimits } from './app-zoom.js';
import { buildIndex, runSearch, suggest, snippet, highlights, kinds, refinements } from './search.js';

// Полоса заголовка главного окна. Клиентская область продлена на место системного заголовка
// (ExtendClientAreaToDecorationsHint): кнопки окна рисует система поверх полосы — справа в Windows,
// слева в macOS, полоса оставляет им место. В программе полосы пока нет: вид согласуется в макете,
// затем переносится в Views/MainWindow.axaml. Стили — styles/components/titlebar.css.

const isMac = () => document.documentElement.dataset.os === 'mac';
const keys = {
  search: () => isMac() ? '⌘⇧F' : 'Ctrl+Shift+F',
  zoomIn: () => isMac() ? '⌘+' : 'Ctrl++',
  zoomOut: () => isMac() ? '⌘−' : 'Ctrl+−',
  zoomReset: () => isMac() ? '⌘⇧0' : 'Ctrl+Shift+0',
};
const percent = value => value + '\u00a0%';
// Луны в наборе значков программы нет: геометрия новая, при переносе — ресурс IconMoon.
const moon = size => `<svg class="icon" width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false" data-icon-proposed="IconMoon"><path d="M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z"/></svg>`;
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

function renderTitlebar() {
  return `<header class="sb-titlebar" aria-label="Заголовок окна">
    <div class="sb-titlebar-start"><span class="sb-titlebar-app"><img class="sb-titlebar-icon" data-app-icon width="16" height="16" draggable="false" alt=""><span class="sb-titlebar-name">SmartBase</span></span></div>
    <div class="sb-titlebar-center">
      <button type="button" class="sb-titlebar-search" data-titlebar="search" aria-haspopup="dialog" aria-expanded="false">${icon('IconSearch', 14)}<span class="sb-titlebar-search-label">Поиск по данным</span><kbd></kbd></button>
    </div>
    <div class="sb-titlebar-end"><button type="button" class="sb-titlebar-button" data-titlebar="theme" role="switch" aria-label="Темная тема"></button><span class="sb-titlebar-rule" aria-hidden="true"></span>
      <div class="sb-titlebar-zoom" role="group" aria-label="Масштаб интерфейса">
        <button type="button" class="sb-titlebar-button" data-titlebar="zoom-out" aria-label="Уменьшить масштаб">${icon('IconMinus', 14)}</button>
        <button type="button" class="sb-titlebar-zoom-value" data-titlebar="zoom-reset"></button>
        <button type="button" class="sb-titlebar-button" data-titlebar="zoom-in" aria-label="Увеличить масштаб">${icon('IconPlus', 14)}</button>
      </div>
    </div>
    <section class="sb-search-panel" role="dialog" aria-label="Поиск по данным" hidden></section>
  </header>`;
}
// Окно целиком: полоса заголовка и прежняя клиентская область 1331 × 813, которую масштабирует ScaleHost.
export function renderWindow(content) {
  const template = document.createElement('template');
  template.innerHTML = renderTitlebar();
  labels(template.content.querySelector('.sb-titlebar'));
  appIcon(template.content.querySelector('[data-app-icon]'));
  return `<div class="sb-window" data-source="Views/MainWindow.axaml" style="--app-zoom:${appZoom() / 100}">${template.innerHTML}${content}</div>`;
}

// Подписи зависят от системы окна, темы и масштаба. При смене обновляются на месте: фокус остается на кнопке.
function labels(bar = document.querySelector('#prototype-root .sb-titlebar')) {
  if (!bar) return;
  const value = appZoom();
  const trigger = bar.querySelector('[data-titlebar="search"]');
  trigger.title = `Поиск по данным (${keys.search()})`;
  trigger.setAttribute('aria-keyshortcuts', isMac() ? 'Meta+Shift+F' : 'Control+Shift+F');
  trigger.querySelector('kbd').textContent = keys.search();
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
  if (!theme.querySelector(dark() ? '[data-icon-proposed="IconMoon"]' : '[data-icon-resource="IconSun"]')) theme.innerHTML = dark() ? moon(16) : icon('IconSun', 16);
  theme.setAttribute('aria-checked', String(dark()));
  theme.title = dark() ? 'Включить светлую тему' : 'Включить темную тему';
}

// Разделы панели: «Все» и виды данных в порядке дерева.
const scopes = [{ key: 'all', title: 'Все' }, ...kinds];
const kindOf = key => kinds.find(kind => kind.key === key);
// Путь в дереве до найденного: на строке — без базы (у группы — база), в подсказке — полный.
const pathOf = item => item.kind === 'group' ? [item.base] : item.kind === 'collection' ? [item.base, item.group] : [item.base, item.group, item.collection];

export function startTitlebar({ open }) {
  const root = document.getElementById('prototype-root');
  const state = { query: '', scope: 'all', expanded: new Set(), recent: [], active: -1, actions: [] };
  const panel = () => root.querySelector('.sb-search-panel');
  const trigger = () => root.querySelector('[data-titlebar="search"]');
  const input = () => panel()?.querySelector('.sb-search-input');
  let appFocused = false, flashTimer;

  function mark(text, terms) {
    let html = '', at = 0;
    for (const [start, end] of highlights(text, terms)) {
      html += esc(text.slice(at, start)) + '<mark>' + esc(text.slice(start, end)) + '</mark>';
      at = end;
    }
    return html + esc(text.slice(at));
  }
  function panelHtml() {
    return `<div class="sb-search-field">${icon('IconSearch', 16)}<input type="text" class="sb-search-input" role="combobox" aria-expanded="true" aria-controls="sb-search-results" aria-autocomplete="list" aria-label="Что найти" placeholder="Найти группу, коллекцию, свойство или запись" autocomplete="off" spellcheck="false"></div>
      <div class="sb-search-scopes" role="radiogroup" aria-label="Где искать">${scopes.map(scope => `<button type="button" class="sb-search-scope" role="radio" data-search-scope="${scope.key}" aria-checked="false">${scope.icon ? icon(scope.icon, 14) : ''}<span>${esc(scope.title)}</span><span class="sb-search-scope-count"></span></button>`).join('')}</div>
      <div class="sb-search-results" id="sb-search-results" role="listbox" aria-label="Найдено"></div>
      <footer class="sb-search-foot"><span class="sb-search-count" role="status"></span><span class="sb-search-keys"><kbd>↑</kbd><kbd>↓</kbd> выбрать <kbd>Enter</kbd> открыть <kbd>Esc</kbd> закрыть</span></footer>`;
  }
  const section = (title, content, note = '') => content ? `<div class="sb-search-section" role="group" aria-label="${esc(title)}"><div class="sb-search-heading" role="presentation">${esc(title)}${note ? `<span class="sb-search-heading-note">${esc(note)}</span>` : ''}</div>${content}</div>` : '';
  // Пока запрос пуст, панель говорит, где ищет поиск. Это пояснение, а не строки выбора.
  const about = () => `<div class="sb-search-about"><strong>Поиск идет только по вашим данным</strong><ul>${kinds.map(kind => `<li>${icon(kind.icon, 14)}<span><b>${esc(kind.title)}</b> — ${esc(kind.where)}</span></li>`).join('')}</ul></div>`;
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
  function resultHtml(hit) {
    const { item, terms } = hit;
    const near = pathOf(item).slice(item.kind === 'group' ? 0 : 1);
    return `${icon(item.icon, 16)}<span class="sb-search-text"><span class="sb-search-title">${mark(item.title, terms)}</span><span class="sb-search-context">${context(hit)}</span></span><span class="sb-search-place" title="${esc(pathOf(item).join(' › '))}">${esc(near.join(' › '))}</span>`;
  }
  function empty(result) {
    const scope = kindOf(state.scope);
    const elsewhere = scope ? result.total : 0;
    return `<div class="sb-search-empty"><strong>${scope ? `В разделе «${esc(scope.title)}» ничего не найдено` : 'Ничего не найдено'}</strong><span>${elsewhere ? `В других разделах — ${elsewhere}: выберите «Все».` : 'Проверьте написание или уберите часть условий.'}</span></div>`;
  }

  function update() {
    const box = panel(), field = input();
    if (!box || !field) return;
    state.query = field.value;
    const index = buildIndex(liveData());
    const result = runSearch(state.query, index, { scope: state.scope });
    const hints = suggest(state.query, field.selectionStart ?? state.query.length, index);
    const actions = [];
    const add = (action, html, kind) => {
      const number = actions.push(action) - 1;
      return `<div class="sb-search-item ${kind}" role="option" id="sb-search-option-${number}" data-search-item="${number}" aria-selected="false">${html}</div>`;
    };
    let body = section('Подсказки', hints.map(hint => add({ type: 'replace', ...hint },
      `${hint.icon ? icon(hint.icon, 14) : ''}<code class="sb-search-token">${esc(hint.label)}</code><span class="sb-search-hint">${esc(hint.hint)}</span>`, 'sb-search-suggestion')).join(''));
    if (!state.query.trim()) {
      body += about()
        + section('Недавние запросы', state.recent.map(text => add({ type: 'query', text }, `${icon('IconHistory', 14)}<span class="sb-search-hint-text">${esc(text)}</span>`, 'sb-search-recent')).join(''))
        + section('Как уточнить поиск', refinements.map(item => add({ type: 'query', text: item.example },
          `<span class="sb-search-refine">${esc(item.title)}</span><code class="sb-search-token">${esc(item.example)}</code>`, 'sb-search-example')).join(''), 'щелчок покажет пример');
    }
    if (result.effective) {
      body += result.sections.map(group => {
        // В «Все» длинные разделы свернуты; раздел, выбранный сверху, показан целиком.
        const limit = state.scope !== 'all' || state.expanded.has(group.key) ? Infinity : group.key === 'record' ? 8 : 5;
        const more = group.items.length > limit ? add({ type: 'more', group: group.key }, `<span class="sb-search-more">Показать еще ${group.items.length - limit}</span>`, 'sb-search-more-row') : '';
        return `<div class="sb-search-group" role="group" aria-label="${esc(group.title)}"><div class="sb-search-heading" role="presentation">${icon(group.icon, 14)}<strong>${esc(group.title)}</strong><span class="sb-search-group-count">${group.items.length}</span></div>${group.items.slice(0, limit).map(hit => add({ type: 'open', hit }, resultHtml(hit), 'sb-search-result')).join('')}${more}</div>`;
      }).join('') || empty(result);
    }
    state.actions = actions;
    box.querySelector('.sb-search-results').innerHTML = body;
    for (const chip of box.querySelectorAll('[data-search-scope]')) {
      const key = chip.dataset.searchScope, current = key === state.scope;
      chip.setAttribute('aria-checked', String(current));
      chip.tabIndex = current ? 0 : -1;
      chip.querySelector('.sb-search-scope-count').textContent = result.effective ? String(result.counts[key]) : '';
      chip.classList.toggle('sb-search-scope-empty', result.effective && !result.counts[key]);
    }
    const shown = state.scope === 'all' ? result.total : result.counts[state.scope];
    box.querySelector('.sb-search-count').textContent = !result.effective
      ? (state.query.trim() ? 'Допишите условие или выберите подсказку' : 'Введите название или любое значение записи')
      : result.total ? `Найдено: ${shown}${shown === result.total ? '' : ` из ${result.total}`}` : 'Ничего не найдено';
    // Первым выбран вариант, который откроет Enter: подсказка, иначе первый найденный.
    const first = actions.findIndex(action => action.type === 'replace');
    setActive(first >= 0 ? first : result.effective ? actions.findIndex(action => action.type === 'open') : -1, false);
  }
  function chooseScope(key, focusChip) {
    state.scope = key;
    update();
    if (focusChip) panel().querySelector(`[data-search-scope="${key}"]`)?.focus({ preventScroll: true });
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
  function activate(number) {
    const action = state.actions[number], field = input();
    if (!action || !field) return;
    const value = field.value;
    if (action.type === 'replace') write(value.slice(0, action.start) + action.insert + value.slice(action.end), action.start + action.insert.length);
    if (action.type === 'query') write(action.text, action.text.length);
    if (action.type === 'more') { state.expanded.add(action.group); update(); setActive(Math.min(number, state.actions.length - 1)); }
    if (action.type === 'open') reveal(action.hit);
  }
  // Найденное открывается там, где живет: запись — на странице записи, коллекция и группа — в
  // дереве, свойство — заголовком столбца в таблице коллекции.
  function reveal({ item, fields }) {
    const query = state.query.trim();
    if (query) state.recent = [query, ...state.recent.filter(text => text !== query)].slice(0, 5);
    closeSearch(false);
    const how = item.reveal;
    if (how.type === 'record') {
      selectRecord(how.id);
      open('screen/constructor-record');
      if (fields[0]) flash(`.sb-record-pane .sb-property-card[data-property="${CSS.escape(fields[0].key)}"]`);
    } else if (how.type === 'property') {
      selectCollection(how.collection);
      open('screen/constructor');
      flash(`.sb-column-heading[data-column="${CSS.escape(how.key)}"]`);
    } else {
      open(selectCollection(how.type === 'collection' ? how.name : null));
      flash(`.sb-tree-${how.type}[data-name="${CSS.escape(how.name)}"]`);
    }
  }
  // Найденное после перехода прокручено к середине своих областей и подсвечено.
  function flash(selector) {
    requestAnimationFrame(() => {
      const target = root.querySelector(selector);
      if (!target) return;
      for (let scroller = target.parentElement; scroller && scroller !== root; scroller = scroller.parentElement) {
        const style = getComputedStyle(scroller);
        const scale = scroller.getBoundingClientRect().height / scroller.offsetHeight || 1;
        const box = target.getBoundingClientRect(), frame = scroller.getBoundingClientRect();
        if (/(auto|scroll)/.test(style.overflowY) && scroller.scrollHeight > scroller.clientHeight)
          scroller.scrollTop += (box.top - frame.top - Math.max(0, (frame.height - box.height) / 2)) / scale;
        if (/(auto|scroll)/.test(style.overflowX) && scroller.scrollWidth > scroller.clientWidth)
          scroller.scrollLeft += (box.left - frame.left - Math.max(0, (frame.width - box.width) / 2)) / scale;
      }
      clearTimeout(flashTimer);
      root.querySelectorAll('.sb-search-found').forEach(element => element.classList.remove('sb-search-found'));
      target.classList.add('sb-search-found');
      flashTimer = setTimeout(() => target.classList.remove('sb-search-found'), 1800);
    });
  }
  function openSearch() {
    const box = panel();
    if (!box || document.getElementById('surface')?.dataset.state !== 'open') return false;
    if (box.hidden) {
      box.innerHTML = panelHtml();
      box.hidden = false;
      trigger().setAttribute('aria-expanded', 'true');
      input().value = state.query;
      update();
    }
    input().focus({ preventScroll: true });
    input().select();
    return true;
  }
  function closeSearch(restoreFocus) {
    const box = panel();
    if (!box || box.hidden) return;
    box.hidden = true;
    box.replaceChildren();
    trigger()?.setAttribute('aria-expanded', 'false');
    if (restoreFocus) trigger()?.focus({ preventScroll: true });
  }

  root.addEventListener('click', event => {
    const control = event.target.closest('[data-titlebar]');
    if (control) {
      const name = control.dataset.titlebar;
      if (name === 'search') { if (panel().hidden) openSearch(); else closeSearch(true); }
      if (name === 'theme') document.getElementById('theme-toggle').click();
      if (name === 'zoom-in') stepAppZoom(1);
      if (name === 'zoom-out') stepAppZoom(-1);
      if (name === 'zoom-reset') setAppZoom(zoomLimits.standard);
      return;
    }
    const scope = event.target.closest('[data-search-scope]');
    if (scope) { chooseScope(scope.dataset.searchScope, event.detail === 0); return; }
    const item = event.target.closest('[data-search-item]');
    if (item) activate(Number(item.dataset.searchItem));
    // Курсор, поставленный щелчком, меняет условие, к которому нужна подсказка.
    if (event.target.matches('.sb-search-input')) update();
  });
  // Щелчок по строкам и разделам не уводит фокус из поля запроса.
  root.addEventListener('mousedown', event => {
    if (event.target.closest('.sb-search-item,.sb-search-scope')) event.preventDefault();
  });
  root.addEventListener('pointermove', event => {
    const item = event.target.closest('.sb-search-item');
    if (item && Number(item.dataset.searchItem) !== state.active) setActive(Number(item.dataset.searchItem), false);
  });
  root.addEventListener('input', event => { if (event.target.matches('.sb-search-input')) update(); });
  // Курсор, перенесенный стрелками или щелчком, меняет условие, к которому нужна подсказка.
  root.addEventListener('keyup', event => {
    if (event.target.matches('.sb-search-input') && ['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) update();
  });
  root.addEventListener('keydown', event => {
    if (!event.target.closest('.sb-search-panel') || event.isComposing) return;
    // Escape закрывает только поиск: страница просмотра не выходит из режима без панелей.
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); closeSearch(true); return; }
    // Разделы — одна группа выбора: стрелки и Home/End переключают раздел.
    if (event.target.closest('[data-search-scope]') && ['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) {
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
    if (event.target.closest('.sb-titlebar') && !event.target.closest('button,input,.sb-search-panel')) document.getElementById('window-max')?.click();
  });
  const outside = event => {
    const box = panel();
    if (box && !box.hidden && !event.target.closest?.('.sb-search-panel,[data-titlebar="search"]')) closeSearch(false);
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
