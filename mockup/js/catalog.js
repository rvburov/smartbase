import { icon, button, field, select, checkbox, toggle, badge, escapeHtml } from './ui.js';
import { tokens } from './tokens.js';

const rows = [
  { name: 'Корпус прибора', code: 'АБВГ.301111.001', count: '12', status: 'Готово', tone: 'success' },
  { name: 'Плата управления', code: 'АБВГ.687281.002', count: '12', status: 'В работе', tone: 'info' },
  { name: 'Кронштейн', code: 'АБВГ.741124.003', count: '24', status: 'На проверке', tone: 'warning' },
  { name: 'Винт М4 × 12', code: 'ГОСТ 17473–80', count: '96', status: 'Готово', tone: 'success' },
];

const toast = (message) => `data-action="toast" data-message="${escapeHtml(message)}"`;
const number = (value, fallback = 0) => Number.isFinite(Number.parseFloat(value)) ? Number.parseFloat(value) : fallback;
const px = (value) => `${escapeHtml(value)} px`;
const metricValue = (key, fallback) => escapeHtml(tokens.values?.[key] ?? fallback);
const cssColor = (value) => /^#[\da-f]{8}$/i.test(String(value)) ? `#${value.slice(3)}${value.slice(1, 3)}` : String(value);

function heading(eyebrow, title, description, action = '') {
  return `<header class="page-heading catalog-heading">
    <div><p class="eyebrow">${eyebrow}</p><h1>${title}</h1><p class="muted">${description}</p></div>${action}
  </header>`;
}

function panel(title, description, content, { className = '', label = '' } = {}) {
  return `<section class="panel ${className}">
    <div class="panel-header catalog-panel-heading"><div><h2>${title}</h2>${description ? `<p class="muted">${description}</p>` : ''}</div>${label}</div>
    <div class="panel-body">${content}</div>
  </section>`;
}

function demo(label, content, { wide = false } = {}) {
  return `<div class="component-demo ${wide ? 'catalog-demo-wide' : ''}"><p class="catalog-demo-label">${label}</p>${content}</div>`;
}

function quickLink(href, index, title, detail) {
  return `<a href="${href}" class="catalog-quick-link"><span class="catalog-quick-index">${index}</span><span><strong>${title}</strong><small>${detail}</small></span>${icon('arrow-right', 18)}</a>`;
}

function specimen() {
  return `<div class="catalog-specimen catalog-ui-sample">
    <aside class="catalog-specimen-sidebar" aria-label="Пример боковой панели">
      <span class="catalog-specimen-overline">РАБОЧАЯ БАЗА</span>
      <div class="catalog-specimen-base">${icon('database', 15)} Производство ${icon('chevron-down', 13)}</div>
      <div class="catalog-specimen-tree"><span>Проект «Спектр»</span>
        <button class="catalog-tree-item selected" data-dialog="collection">${icon('grid-2x2', 14)} Комплектующие <span>12</span></button>
        <button class="catalog-tree-item" data-dialog="collection">${icon('grid-2x2', 14)} Поставщики <span>8</span></button>
        <button class="catalog-tree-item" data-dialog="collection">${icon('grid-2x2', 14)} Исполнители <span>6</span></button>
      </div>
      <button class="catalog-add-collection" data-dialog="collection">${icon('plus', 14)} Создать коллекцию</button>
    </aside>
    <div class="catalog-specimen-main" data-catalog-selection>
      <div class="catalog-specimen-toolbar"><div><strong>Комплектующие</strong><span class="muted">12 записей</span></div>
        <div class="sample-row">${button('Фильтр', { icon: 'settings-2', attrs: 'data-dialog="filter"' })}${button('Запись', { variant: 'primary', icon: 'plus', attrs: 'data-dialog="record"' })}</div>
      </div>
      <div class="catalog-table-scroll"><table class="catalog-data-table"><thead><tr><th class="catalog-check-cell"><input type="checkbox" data-catalog-check-all aria-label="Выбрать все строки примера"></th><th>Наименование</th><th>Обозначение</th><th class="catalog-numeric">Кол-во</th><th>Статус</th></tr></thead>
        <tbody>${rows.map((row, index) => `<tr class="${index === 1 ? 'catalog-selected-row' : ''}"><td><input type="checkbox" data-catalog-check-row aria-label="Выбрать ${escapeHtml(row.name)}" ${index === 1 ? 'checked' : ''}></td><td><button class="catalog-table-link" data-dialog="record">${row.name}</button></td><td class="catalog-mono">${row.code}</td><td class="catalog-numeric">${row.count}</td><td>${badge(row.status, row.tone)}</td></tr>`).join('')}</tbody>
      </table></div>
      <div class="catalog-specimen-footer"><span data-catalog-selection-count aria-live="polite">Выбрано записей: 1</span><span>${icon('circle-check', 13)} Все изменения сохранены</span></div>
    </div>
  </div>`;
}

function overview() {
  return `<div class="catalog-page catalog-overview">
    <section class="catalog-hero">
      <div><p class="eyebrow">СИСТЕМА ИНТЕРФЕЙСА / SMARTBASE</p>
        <h1>Порядок<br>в деталях.</h1>
        <p class="catalog-hero-copy">Единый язык для таблиц, форм и рабочих экранов. От цвета кнопки до поведения целого окна.</p>
        <div class="sample-row catalog-hero-actions"><a class="catalog-primary-link" href="#/screens/constructor">Открыть конструктор ${icon('arrow-right', 17)}</a><a class="catalog-text-link" href="#/components">Все компоненты</a></div>
      </div>
      <div class="catalog-hero-note"><span class="catalog-blue-rule"></span><span class="eyebrow">ПРИНЦИП</span><p>Содержание<br>на первом месте.</p><small>Спокойные поверхности.<br>Точные размеры.<br>Понятное действие.</small></div>
    </section>
    <div class="catalog-metrics" aria-label="Базовые параметры интерфейса">
      <div><strong>${metricValue('ControlHeightStandard', 30)}<span> px</span></strong><p>Высота элемента</p><small>Компактные формы</small></div>
      <div><strong>${metricValue('FontSizeBase', 12)}<span> px</span></strong><p>Основной текст</p><small>В рабочих экранах</small></div>
      <div><strong>${metricValue('RadiusBase', 6)}<span> px</span></strong><p>Базовый радиус</p><small>Сдержанная геометрия</small></div>
      <div><strong>6</strong><p>Состояний</p><small>Один понятный сценарий</small></div>
    </div>
    <div class="catalog-section-title"><div><p class="eyebrow">В РАБОТЕ</p><h2>Собрано из общих элементов</h2></div><a href="#/screens/constructor" class="catalog-text-link">Экран целиком ${icon('arrow-right', 15)}</a></div>
    ${specimen()}
    <div class="catalog-section-title"><div><p class="eyebrow">С ЧЕГО НАЧАТЬ</p><h2>От правила к рабочему экрану</h2></div></div>
    <div class="catalog-quick-grid">
      ${quickLink('#/foundations', '01', 'Основы', 'Цвет, текст и геометрия')}
      ${quickLink('#/components', '02', 'Компоненты', 'Поля, действия и списки')}
      ${quickLink('#/states', '03', 'Состояния', 'Обратная связь в каждом шаге')}
    </div>
    <div class="catalog-bottom-note">${icon('layers', 16)} <span>Один элемент — одинаковое поведение во всех разделах.</span><a href="#/screens/constructor">Попробовать ${icon('arrow-right', 14)}</a></div>
  </div>`;
}

function foundations() {
  const palette = tokens.palette ?? [];
  const fontSizes = tokens.fontSizes ?? [];
  const radii = tokens.radii ?? [];
  const metrics = tokens.metrics ?? [];
  const spacing = tokens.spacing ?? [4, 6, 8, 12, 16, 24].map((value) => ({ key: `${value} px`, value, label: `Отступ ${value}` }));
  return `<div class="catalog-page">
    ${heading('ОСНОВЫ', 'Тихий фон. Ясная иерархия.', 'Нейтральные поверхности отдают внимание данным. Синий отмечает действие, цвет состояния помогает прочитать результат.')}
    <div class="catalog-foundation-summary"><span>${icon('palette', 17)} Цвет</span><span>${icon('layers', 17)} Геометрия</span><span>Аа <span class="muted">Типографика</span></span><span class="muted">Единицы интерфейса — px</span></div>
    ${panel('Цветовая палитра', 'Фон, границы, текст, акцент и семантические состояния.', `<div class="token-grid catalog-color-grid">${palette.map((token) => `<article class="color-token"><button type="button" class="catalog-color-swatch" style="background:${escapeHtml(cssColor(token.value))}" data-copy="${escapeHtml(token.value)}" aria-label="Скопировать цвет ${escapeHtml(token.label || token.key)}: ${escapeHtml(token.value)}"></button><div class="catalog-color-label"><strong>${escapeHtml(token.label || token.key)}</strong><code>${escapeHtml(token.key)}</code><span class="token-value">${escapeHtml(token.value)}</span></div></article>`).join('')}</div>`, { label: badge(`${palette.length} токенов`) })}
    ${panel('Типографика', 'Helvetica Neue с системной заменой Arial. Четкая иерархия без лишних начертаний.', `<div class="catalog-type-list">${fontSizes.map((token) => `<div class="type-specimen catalog-type-row"><div><strong>${escapeHtml(token.label || token.key)}</strong><code>${escapeHtml(token.key)}</code></div><span class="catalog-type-example" style="font-size:${number(token.value, 12)}px">Плата управления · 123</span><span class="token-value">${px(token.value)}</span></div>`).join('')}</div>`)}
    <div class="section-grid two">
      ${panel('Радиусы', 'Небольшой радиус объединяет формы и карточки.', `<div class="catalog-radius-grid">${radii.map((token) => `<div class="catalog-radius-token"><div class="catalog-radius-shape" style="border-radius:${number(token.value, 6)}px"></div><strong>${px(token.value)}</strong><code>${escapeHtml(token.key)}</code></div>`).join('')}</div>`)}
      ${panel('Ритм отступов', 'Плотнее внутри элемента, свободнее между смысловыми группами.', `<div class="catalog-spacing-list">${spacing.map((token) => `<div><code>${px(token.value)}</code><span class="catalog-spacing-track"><i style="width:${number(token.value, 4) * 4}px"></i></span><span class="muted">${escapeHtml(token.label || '')}</span></div>`).join('')}</div>`)}
    </div>
    ${panel('Размеры и ограничения', 'Общие размеры сохраняют знакомое расположение элементов в разных окнах.', `<div class="catalog-table-scroll"><table class="spec-table"><thead><tr><th>Параметр</th><th>Токен</th><th class="catalog-numeric">Значение</th></tr></thead><tbody>${metrics.map((token) => `<tr><td>${escapeHtml(token.label || token.key)}</td><td><code>${escapeHtml(token.key)}</code></td><td class="catalog-numeric">${px(token.value)}</td></tr>`).join('')}</tbody></table></div>`)}
    <div class="notice info">${icon('info', 18)} <div><strong>Плотность — часть системы</strong><p>Рабочий интерфейс использует основной размер ${metricValue('FontSizeBase', 12)} px. Крупный текст остается у заголовков и отдельных смысловых акцентов.</p></div></div>
  </div>`;
}

function components() {
  return `<div class="catalog-page">
    ${heading('КОМПОНЕНТЫ', 'Детали, из которых складывается работа.', 'Попробуйте ввод, выбор и действия. Одинаковые элементы сохраняют свое поведение в таблицах, карточках и диалогах.', button('Открыть форму', { variant: 'primary', icon: 'plus', attrs: 'data-dialog="record"' }))}
    ${panel('Кнопки и действия', 'Один основной акцент на группу. Опасное действие выделяется отдельно.', `<div class="section-grid two catalog-component-grid">
      ${demo('Основные действия', `<div class="sample-row">${button('Создать запись', { variant: 'primary', icon: 'plus', attrs: 'data-dialog="record"' })}${button('Настроить вид', { icon: 'settings-2', attrs: 'data-dialog="display"' })}${button('Подробнее', { variant: 'ghost', attrs: toast('Основные действия доступны в формах и на рабочих экранах.') })}</div>`)}
      ${demo('Дополнительные и опасные', `<div class="sample-row">${button('Импорт', { icon: 'upload', attrs: 'data-dialog="import"' })}${button('Удалить', { variant: 'danger', icon: 'trash-2', attrs: 'data-dialog="delete"' })}${button('', { icon: 'more-horizontal', attrs: 'aria-label="Другие действия" data-dialog="display"' })}</div>`)}
      ${demo('Недоступное действие', `<div class="sample-row">${button('Сохранить', { variant: 'primary', disabled: true })}${button('Удалить', { disabled: true })}<span class="muted">Сначала заполните обязательные поля.</span></div>`)}
      ${demo('Действие выполняется', `<div class="sample-row catalog-loading-button">${button('Сохранение…', { variant: 'primary', icon: 'loader-circle', disabled: true })}<span class="muted">Короткий текст объясняет ожидание.</span></div>`)}
    </div>`)}
    ${panel('Поля ввода', 'Подпись остается видимой. Подсказка объясняет формат, ошибка помогает исправить значение.', `<div class="section-grid three catalog-component-grid">
      ${demo('Обычное поле', field('Наименование', { id: 'catalog-name', value: 'Плата управления', hint: 'Название в таблице и карточке записи.' }))}
      ${demo('Пустое поле', field('Обозначение', { id: 'catalog-code', placeholder: 'АБВГ.687281.001' }))}
      ${demo('Поле с ошибкой', field('Количество', { id: 'catalog-quantity', value: '-4', type: 'number', error: 'Введите значение от 0.' }))}
      ${demo('Дата', field('Срок', { id: 'catalog-date', value: '2026-12-18', type: 'date' }))}
      ${demo('Пароль', field('Пароль базы', { id: 'catalog-password', value: 'smartbase-demo', type: 'password', hint: 'Значение скрыто при вводе.' }))}
      ${demo('Недоступное поле', field('Ответственный', { id: 'catalog-owner', value: 'Анна Смирнова', disabled: true }))}
    </div>`)}
    ${panel('Выбор значений', 'Список выбирает значение, флажок добавляет условие, переключатель включает возможность.', `<div class="section-grid three catalog-component-grid">
      ${demo('Выпадающий список', select('Статус', { id: 'catalog-status', options: ['Черновик', 'В работе', 'Готово'], value: 'В работе' }))}
      ${demo('Флажки', `<div class="catalog-control-stack">${checkbox('Показывать пустые свойства', { checked: true })}${checkbox('Включить вложенные группы')}${checkbox('Выбор недоступен', { checked: true, disabled: true })}</div>`)}
      ${demo('Переключатели', `<div class="catalog-control-stack">${toggle('Автоматическое сохранение', { checked: true })}${toggle('Только мои записи')}${toggle('Параметр недоступен', { disabled: true })}</div>`)}
      ${demo('Один вариант', `<div class="catalog-control-stack"><label class="catalog-radio"><input type="radio" name="catalog-export-format" value="xlsx" checked><span>Книга Excel</span></label><label class="catalog-radio"><input type="radio" name="catalog-export-format" value="csv"><span>Таблица CSV</span></label><label class="catalog-radio"><input type="radio" name="catalog-export-format" value="json"><span>Данные JSON</span></label></div>`)}
      ${demo('Поиск', `<div class="catalog-field-search">${icon('search', 16)}<input type="search" aria-label="Поиск в коллекции" placeholder="Поиск в коллекции"></div><p class="catalog-demo-hint">Поиск остается на одном месте в шапке раздела.</p>`)}
      ${demo('Список без доступа', select('База данных', { id: 'catalog-locked-db', options: ['Производство'], disabled: true }))}
    </div>`)}
    <div class="section-grid two">
      ${panel('Вкладки', 'Смена контекста внутри одного блока.', `<div class="catalog-native-tabs" role="radiogroup" aria-label="Разделы карточки записи"><input type="radio" id="catalog-tab-1" name="catalog-tabs" checked><input type="radio" id="catalog-tab-2" name="catalog-tabs"><input type="radio" id="catalog-tab-3" name="catalog-tabs"><div class="catalog-tab-labels"><label for="catalog-tab-1">Свойства</label><label for="catalog-tab-2">Связи</label><label for="catalog-tab-3">История</label></div><div class="catalog-tab-panels"><div data-tab-panel="1"><strong>Свойства записи</strong><p class="muted">Наименование, статус и другие значения коллекции.</p></div><div data-tab-panel="2"><strong>Связанные записи</strong><p class="muted">Поставщик и ответственный за эту позицию.</p></div><div data-tab-panel="3"><strong>История изменений</strong><p class="muted">Последнее изменение — сегодня, 10:42.</p></div></div></div>`)}
      ${panel('Меню действий', 'Частые действия собраны рядом с объектом.', `<div class="component-demo"><details class="catalog-dropdown"><summary>Действия ${icon('chevron-down', 16)}</summary><div class="catalog-menu">${button('Изменить запись', { variant: 'ghost', icon: 'settings-2', attrs: 'data-dialog="record"' })}${button('Прикрепить файл', { variant: 'ghost', icon: 'file', attrs: 'data-dialog="files"' })}${button('Настроить отображение', { variant: 'ghost', icon: 'grid-2x2', attrs: 'data-dialog="display"' })}<span class="catalog-menu-divider"></span>${button('Удалить запись', { variant: 'danger', icon: 'trash-2', attrs: 'data-dialog="delete"' })}</div></details><p class="catalog-demo-hint">Откройте меню и выберите действие.</p></div>`)}
    </div>
    ${panel('Статусы и обратная связь', 'Цвет поддерживает текст. Результат понятен и без знания цветовых обозначений.', `<div class="sample-row catalog-status-row">${badge('Черновик')}${badge('В работе', 'info')}${badge('Готово', 'success')}${badge('На проверке', 'warning')}${badge('Ошибка', 'danger')}</div><div class="section-grid two catalog-notices"><div class="notice info">${icon('info', 18)}<div><strong>Есть активный фильтр</strong><p>В таблице показана часть записей.</p></div></div><div class="notice success">${icon('circle-check', 18)}<div><strong>Изменения сохранены</strong><p>Значения уже доступны в таблице.</p></div></div><div class="notice warning">${icon('triangle-alert', 18)}<div><strong>Проверьте значения</strong><p>Для трех позиций не указан поставщик.</p></div></div><div class="notice danger">${icon('triangle-alert', 18)}<div><strong>База временно недоступна</strong><p>Проверьте подключение и повторите попытку.</p></div></div></div><div class="sample-row catalog-toast-actions">${button('Показать уведомление', { icon: 'circle-check', attrs: toast('Изменения сохранены.') })}<span class="muted">Уведомление подтверждает завершенное действие.</span></div>`)}
    ${panel('Таблица', 'Плотная строка, понятное выделение и спокойные границы.', `<div class="catalog-table-scroll catalog-ui-sample"><table class="catalog-data-table"><thead><tr><th>Наименование</th><th>Обозначение</th><th class="catalog-numeric">Количество</th><th>Статус</th><th></th></tr></thead><tbody>${rows.map((row, index) => `<tr class="${index === 1 ? 'catalog-selected-row' : ''}"><td><button class="catalog-table-link" data-dialog="record">${row.name}</button></td><td class="catalog-mono">${row.code}</td><td class="catalog-numeric">${row.count}</td><td>${badge(row.status, row.tone)}</td><td>${button('', { variant: 'ghost', icon: 'more-horizontal', attrs: `aria-label="Действия: ${row.name}" data-dialog="record"` })}</td></tr>`).join('')}</tbody></table></div>`)}
    ${panel('Диалоги', 'Один объект, один понятный следующий шаг.', `<div class="sample-row catalog-dialog-links">${[['collection','Коллекция'],['record','Запись'],['property','Свойство'],['filter','Фильтр'],['files','Файлы'],['import','Импорт'],['database','База данных'],['task','Задача'],['password','Пароль'],['display','Отображение'],['watermark','Водяной знак'],['progress','Ход операции']].map(([id,label]) => button(label, { attrs: `data-dialog="${id}"` })).join('')}</div>`)}
  </div>`;
}

function states() {
  const stateCard = (index, title, description, body, footer = '') => panel(title, description, `<div class="catalog-state-stage">${body}</div>${footer ? `<p class="catalog-state-note">${footer}</p>` : ''}`, { className: 'catalog-state-card', label: `<span class="catalog-state-index">${index}</span>` });
  return `<div class="catalog-page">
    ${heading('СОСТОЯНИЯ', 'Интерфейс отвечает на каждое действие.', 'Одинаковая логика для формы, таблицы и фоновой операции. Состояние видно по тексту и форме элемента.')}
    <div class="catalog-state-intro"><span class="catalog-state-dot"></span><p>Наведите курсор на кнопку или перейдите к полю клавишей <kbd>Tab</kbd>, чтобы попробовать живые состояния.</p><a class="catalog-text-link" href="#/components">Компоненты ${icon('arrow-right', 15)}</a></div>
    <div class="section-grid two catalog-state-grid">
      ${stateCard('01', 'Обычное', 'Элемент готов к работе.', `<div class="catalog-state-form">${field('Наименование', { id: 'state-default-name', value: 'Кронштейн' })}<div class="sample-row">${button('Сохранить', { variant: 'primary', attrs: toast('Изменения сохранены.') })}${button('Параметры', { attrs: 'data-dialog="property"' })}</div></div>`, 'Основное действие выделено акцентом, остальные остаются спокойными.')}
      ${stateCard('02', 'Фокус', 'Понятно, куда попадет следующий ввод.', `<div class="catalog-state-form catalog-focus-preview">${field('Обозначение', { id: 'state-focus-code', value: 'АБВГ.741124.003' })}<span class="catalog-caret-note">${icon('info', 14)} Кликните по полю, чтобы продолжить ввод.</span></div>`, 'Фокус заметен без изменения размеров и положения элемента.')}
      ${stateCard('03', 'Недоступно', 'Есть условие, которое еще не выполнено.', `<div class="catalog-state-form">${field('Ответственный', { id: 'state-disabled-owner', placeholder: 'Выберите базу данных', disabled: true })}${button('Продолжить', { variant: 'primary', disabled: true })}<p class="muted">Сначала выберите базу данных.</p></div>`, 'Объяснение рядом с действием помогает понять следующий шаг.')}
      ${stateCard('04', 'Ошибка', 'Причина названа, путь исправления доступен.', `<div class="catalog-state-form">${field('Количество', { id: 'state-error-number', type: 'number', value: '-2', error: 'Введите число от 0.' })}<div class="sample-row">${button('Повторить', { attrs: 'data-dialog="database"' })}${badge('Нужна проверка', 'danger')}</div></div>`, 'Ошибку объясняют словами. Уже введенные значения сохраняются.')}
      ${stateCard('05', 'Загрузка', 'Работа выполняется, прогресс понятен.', `<div class="catalog-loading-state" aria-busy="true"><div class="catalog-loading-caption"><span class="spinner" aria-hidden="true"></span><div><strong>Подготовка таблицы</strong><p class="muted">Загружаем записи…</p></div></div><div class="catalog-skeleton-lines"><span class="skeleton"></span><span class="skeleton"></span><span class="skeleton"></span></div>${button('Показать ход операции', { attrs: 'data-dialog="progress"' })}</div>`, 'Короткое ожидание занимает место будущего содержимого, длинное показывает ход операции.')}
      ${stateCard('06', 'Пусто', 'Нет данных, но есть понятное действие.', `<div class="empty-state catalog-empty-state"><div class="catalog-empty-icon">${icon('grid-2x2', 26)}</div><h3>В коллекции пока пусто</h3><p class="muted">Добавьте первую запись или импортируйте готовую таблицу.</p><div class="sample-row">${button('Создать запись', { variant: 'primary', icon: 'plus', attrs: 'data-dialog="record"' })}${button('Импорт', { attrs: 'data-dialog="import"' })}</div></div>`, 'Пустой экран объясняет ситуацию и помогает начать работу.')}
    </div>
    <div class="catalog-bottom-note">${icon('circle-check', 17)}<span>Состояние читается без подсказки и не меняет расположение соседних элементов.</span><a href="#/screens/constructor">В рабочем экране ${icon('arrow-right', 14)}</a></div>
  </div>`;
}

export function renderCatalog(route = 'overview') {
  switch (route) {
    case 'foundations': return foundations();
    case 'components': return components();
    case 'states': return states();
    default: return overview();
  }
}


export function bindCatalog(container) {
  const updateSelection = (scope) => {
    const inputs = [...scope.querySelectorAll('[data-catalog-check-row]')];
    const selected = inputs.filter(input => input.checked).length;
    for (const input of inputs) input.closest('tr')?.classList.toggle('catalog-selected-row', input.checked);
    const all = scope.querySelector('[data-catalog-check-all]');
    if (all) {
      all.checked = inputs.length > 0 && selected === inputs.length;
      all.indeterminate = selected > 0 && selected < inputs.length;
    }
    const count = scope.querySelector('[data-catalog-selection-count]');
    if (count) count.textContent = `Выбрано записей: ${selected}`;
  };
  const change = (event) => {
    const input = event.target;
    const scope = input.closest?.('[data-catalog-selection]');
    if (!scope || !container.contains(scope)) return;
    if (input.matches('[data-catalog-check-all]')) {
      for (const row of scope.querySelectorAll('[data-catalog-check-row]')) row.checked = input.checked;
    } else if (!input.matches('[data-catalog-check-row]')) return;
    updateSelection(scope);
  };
  container.querySelectorAll('[data-catalog-selection]').forEach(updateSelection);
  container.addEventListener('change', change);
  return () => container.removeEventListener('change', change);
}
