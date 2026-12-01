import { icon, button, badge, escapeHtml, toast, closeModal } from './ui.js';
import { renderCatalog, bindCatalog } from './catalog.js';
import { renderWindows, openDemoDialog } from './dialogs.js';
import { renderScreen, bindScreen } from './screens.js';

const navigation = [
  { group: 'Система дизайна', items: [
    ['overview', 'Обзор', 'blocks'], ['foundations', 'Цвета и размеры', 'palette'],
    ['components', 'Компоненты', 'table'], ['states', 'Состояния', 'checkCircle'],
    ['windows', 'Окна и диалоги', 'columns'],
  ] },
  { group: 'Макеты приложения', items: [
    ['screens/constructor', 'Конструктор', 'database'], ['screens/calendar', 'Календарь', 'calendar'],
    ['screens/tasks', 'Задачи', 'check'], ['screens/settings', 'Настройки', 'settings'],
    ['screens/profile', 'Профиль', 'user'], ['screens/extensions', 'Расширения', 'blocks'],
  ] },
];
const allItems = navigation.flatMap(group => group.items.map(([route, label, name]) => ({ route, label, name, group: group.group })));
const shortcutLabel = /Mac|iPhone|iPad/.test(navigator.platform) ? '⌘ K' : 'Ctrl K';
const app = document.querySelector('#app');
app.innerHTML = `<div class="sidebar-scrim" data-action="close-nav"></div><aside class="catalog-sidebar" aria-label="Каталог системы дизайна"><a class="brand" href="#/overview"><span class="brand-mark">${icon('table', 21)}</span><span><span class="brand-name">SmartBase</span><small>Система дизайна</small></span></a><nav class="catalog-nav" aria-label="Разделы каталога">${navigation.map(group => `<div class="nav-group">${group.group}</div>${group.items.map(([route, label, name]) => `<a href="#/${route}" data-route="${route}">${icon(name, 17)}<span>${label}</span></a>`).join('')}`).join('')}</nav><div class="sidebar-footer"><div><i class="status-dot"></i>Светлая тема</div><span>Единый язык интерфейса</span></div></aside><header class="catalog-topbar"><div class="sample-row"><button type="button" class="btn btn-icon btn-ghost mobile-menu" data-action="toggle-nav" aria-label="Открыть навигацию" aria-expanded="false">${icon('columns')}</button><div class="breadcrumb"><span>Система дизайна</span>${icon('chevronRight', 13)}<strong id="breadcrumb-current">Обзор</strong></div></div><div class="topbar-actions"><div class="catalog-search">${icon('search', 14)}<input type="search" id="catalog-search" aria-label="Поиск по каталогу" placeholder="Найти в каталоге" autocomplete="off" aria-controls="search-results" aria-expanded="false"><kbd>${shortcutLabel}</kbd><div id="search-results" class="search-results" hidden></div></div>${badge('SmartBase · 2.0.1', 'neutral')}</div></header><main id="main" class="catalog-main" tabindex="-1"></main>`;
const main = document.querySelector('#main');
const searchInput = document.querySelector('#catalog-search');
const results = document.querySelector('#search-results');
let disposeScreen;
document.querySelector('.skip-link').addEventListener('click', event => { event.preventDefault(); main.focus(); });

function currentRoute() {
  const path = location.hash.replace(/^#\/?/, '');
  return allItems.some(item => item.route === path) ? path : 'overview';
}
function render() {
  const route = currentRoute();
  if (location.hash !== `#/${route}`) history.replaceState(null, '', `#/${route}`);
  closeModal();
  disposeScreen?.();
  disposeScreen = undefined;
  const item = allItems.find(entry => entry.route === route);
  document.title = `${item.label} — система дизайна SmartBase`;
  document.querySelector('#breadcrumb-current').textContent = item.label;
  document.querySelectorAll('[data-route]').forEach(link => {
    if (link.dataset.route === route) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
  });
  if (route.startsWith('screens/')) {
    const name = route.split('/')[1];
    main.innerHTML = `<div class="page-heading screen-heading"><div><div class="eyebrow">Макеты приложения</div><h1>${item.label}</h1><p>Окна, элементы и состояния в привычной рабочей среде.</p></div><div class="preview-modes">${badge('Кликабельный макет', 'info')}${button('Создать запись', { icon: 'plus', variant: 'primary', attrs: 'data-dialog="record"' })}</div></div><div class="app-preview-frame"><div class="preview-titlebar"><span><span class="preview-dots"><i></i><i></i><i></i></span>SmartBase</span><span>Демонстрационная база</span></div><div id="screen-content">${renderScreen(name)}</div></div><div class="preview-note">${icon('info', 14)}Пример интерфейса с демонстрационными данными.</div>`;
    disposeScreen = bindScreen(document.querySelector('#screen-content'), name);
  } else {
    main.innerHTML = route === 'windows' ? renderWindows() : renderCatalog(route);
    if (route !== 'windows') disposeScreen = bindCatalog(main);
  }
  main.insertAdjacentHTML('beforeend', `<footer class="catalog-bottom"><span>SmartBase · Система дизайна</span><span>Общие элементы. Знакомые сценарии. ${icon('blocks', 13)}</span></footer>`);
  document.body.classList.remove('nav-open');
  document.querySelector('[data-action="toggle-nav"]').setAttribute('aria-expanded', 'false');
  hideResults();
  window.scrollTo({ top: 0, behavior: 'instant' });
}
function hideResults() { results.hidden = true; searchInput.setAttribute('aria-expanded', 'false'); }
function search() {
  const query = searchInput.value.trim().toLocaleLowerCase('ru-RU');
  if (!query) { hideResults(); return; }
  const aliases = { foundations: 'палитра цвета шрифт размеры отступы скругления', components: 'кнопки поля чекбокс переключатель поиск таблица уведомление', states: 'ошибка загрузка пусто фокус недоступно', windows: 'окна диалоги создание удаление импорт файлы' };
  const found = allItems.filter(item => `${item.label} ${aliases[item.route] || ''}`.toLocaleLowerCase('ru-RU').includes(query));
  results.innerHTML = found.length ? found.map(item => `<a href="#/${item.route}">${icon(item.name, 16)}<span>${escapeHtml(item.label)}</span></a>`).join('') : '<p class="muted">Ничего не найдено</p>';
  results.hidden = false;
  searchInput.setAttribute('aria-expanded', 'true');
}
searchInput.addEventListener('input', search);
searchInput.addEventListener('focus', search);
searchInput.addEventListener('keydown', event => {
  if (event.key === 'Enter' && !results.hidden && searchInput.value.trim()) { const link = results.querySelector('a'); if (link) { location.hash = link.hash; hideResults(); main.focus(); } }
  if (event.key === 'ArrowDown' && !results.hidden && searchInput.value.trim()) { results.querySelector('a')?.focus(); event.preventDefault(); }
  if (event.key === 'Escape') { hideResults(); searchInput.blur(); }
});
results.addEventListener('click', () => { searchInput.value = ''; hideResults(); });
document.addEventListener('click', event => {
  if (!event.target.closest('.catalog-search')) hideResults();
  const target = event.target.closest('[data-dialog], [data-action], [data-copy]');
  if (!target || target.disabled) return;
  if (target.dataset.dialog) { openDemoDialog(target.dataset.dialog); return; }
  if (target.dataset.copy !== undefined) {
    const value = target.dataset.copy;
    if (navigator.clipboard?.writeText) navigator.clipboard.writeText(value).then(() => toast(`Скопировано: ${value}`)).catch(() => toast(`Значение: ${value}`, 'info'));
    else toast(`Значение: ${value}`, 'info');
    return;
  }
  if (target.dataset.action === 'toast') toast(target.dataset.message || 'Готово. Изменения показаны в макете.', target.dataset.tone || 'success');
  if (target.dataset.action === 'toggle-nav') {
    const open = document.body.classList.toggle('nav-open');
    target.setAttribute('aria-expanded', String(open));
  }
  if (target.dataset.action === 'close-nav') document.body.classList.remove('nav-open');
});
document.addEventListener('keydown', event => {
  if (event.defaultPrevented) return;
  if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === 'k') { event.preventDefault(); if (!document.querySelector('#modal-root [role="dialog"]')) { searchInput.focus(); searchInput.select(); } }
  if (event.key === 'Escape') { hideResults(); document.body.classList.remove('nav-open'); }
});
window.addEventListener('hashchange', render);
render();
