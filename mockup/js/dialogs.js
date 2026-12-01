import { icon, button, field, select, checkbox, toggle, badge, escapeHtml, toast, openModal } from './ui.js';
import { tokens } from './tokens.js';

const WIDTH = Object.fromEntries(['Compact', 'Base', 'Wide', 'Data'].map(size => [size, Number(tokens.values[`DialogWidth${size}`])]));

const WINDOWS = [
  { kind: 'collection', title: 'Коллекция', description: 'Название, группа и цвет новой коллекции.', width: WIDTH.Base, type: 'Короткая форма', icon: 'folder' },
  { kind: 'record', title: 'Запись', description: 'Свойства, описание и состояние записи.', width: WIDTH.Wide, type: 'Работа с данными', icon: 'fileText' },
  { kind: 'property', title: 'Свойство', description: 'Тип значения и настройки его отображения.', width: WIDTH.Wide, type: 'Динамическая форма', icon: 'sliders' },
  { kind: 'delete', title: 'Подтверждение удаления', description: 'Понятное последствие и явное решение.', width: WIDTH.Compact, type: 'Подтверждение', icon: 'trash' },
  { kind: 'filter', title: 'Фильтр значений', description: 'Поиск по значениям и выбор нескольких пунктов.', width: WIDTH.Base, type: 'Выбор значений', icon: 'filter' },
  { kind: 'files', title: 'Выбор файлов', description: 'Список вложений с размером и форматом.', width: WIDTH.Wide, type: 'Список файлов', icon: 'paperclip' },
  { kind: 'import', title: 'Импорт данных', description: 'Источник, сопоставление и проверка результата.', width: WIDTH.Data, type: 'Три шага', icon: 'upload' },
  { kind: 'progress', title: 'Ход операции', description: 'Этап, объем работы и доступная отмена.', width: WIDTH.Compact, type: 'Фоновая работа', icon: 'refresh' },
  { kind: 'database', title: 'Подключение базы', description: 'Файл SQLite или подключение PostgreSQL.', width: WIDTH.Base, type: 'Настройка', icon: 'database' },
  { kind: 'task', title: 'Задача', description: 'Название, исполнитель, статус и срок.', width: WIDTH.Wide, type: 'Работа с данными', icon: 'calendar' },
  { kind: 'password', title: 'Пароль базы', description: 'Ввод, подтверждение и показ пароля.', width: WIDTH.Compact, type: 'Защищенное поле', icon: 'lock' },
  { kind: 'display', title: 'Отображение свойств', description: 'Видимость и порядок без изменения данных.', width: WIDTH.Base, type: 'Настройка вида', icon: 'eye' },
  { kind: 'watermark', title: 'Водяной знак на PDF', description: 'Текст, прозрачность, наклон и живой просмотр.', width: WIDTH.Data, type: 'Расширение', icon: 'stamp' },
];

const PROPERTY_TYPES = [
  ['text', 'Текст', 'type'], ['number', 'Число', 'hash'], ['date', 'Дата', 'calendar'],
  ['user', 'Пользователь', 'user'], ['select', 'Список', 'list'], ['file', 'Файл', 'paperclip'],
  ['relation', 'Связь', 'link'], ['checkbox', 'Флажок', 'check'],
];
let dialogSequence = 0;

const html = value => escapeHtml(String(value ?? ''));
const entityName = (options, fallback = '') => options.name ?? options.value?.name ?? options.value?.title ?? options.title ?? fallback;
const caption = (title, detail = '') => `<div class="demo-section-caption"><h3>${html(title)}</h3>${detail ? `<span>${html(detail)}</span>` : ''}</div>`;
const pair = (...content) => `<div class="demo-field-grid demo-field-grid--${content.length}">${content.join('')}</div>`;
const note = (content, tone = 'neutral') => `<div class="demo-dialog-note demo-dialog-note--${tone}">${icon(tone === 'danger' ? 'warning' : 'info', 17)}<span>${content}</span></div>`;
const textarea = (label, { id, value = '', placeholder = '', rows = 3 } = {}) => `<label class="demo-textarea-field" for="${html(id)}"><span>${html(label)}</span><textarea id="${html(id)}" rows="${rows}" placeholder="${html(placeholder)}">${html(value)}</textarea></label>`;
const body = content => `<div class="demo-dialog"><div class="demo-form-error" data-demo-error role="alert" hidden></div>${content}</div>`;

function footer(label = 'Сохранить', { danger = false, left = '' } = {}) {
  return `<div class="demo-dialog-footer"><div class="demo-dialog-footer__extra">${left}</div><div class="demo-dialog-footer__actions">${button('Отмена', { attrs: 'data-demo-cancel' })}${button(label, { variant: danger ? 'danger' : 'primary', attrs: 'data-demo-save' })}</div></div>`;
}

function input(root, id) { return root.querySelector(`#${id}`); }
function value(root, id) { return input(root, id)?.value?.trim() ?? ''; }
function clearError(root) {
  const error = root.querySelector('[data-demo-error]');
  if (error) error.hidden = true;
  root.querySelectorAll('[aria-invalid="true"]').forEach(element => element.removeAttribute('aria-invalid'));
}
function fail(root, message, id) {
  const error = root.querySelector('[data-demo-error]');
  if (error) { error.innerHTML = `${icon('warning', 17)}<span>${html(message)}</span>`; error.hidden = false; }
  const control = id ? input(root, id) : null;
  if (control) { control.setAttribute('aria-invalid', 'true'); control.focus(); }
  return false;
}
function required(root, id, message = 'Введите название.') { return value(root, id) ? true : fail(root, message, id); }
function setLabel(control, text) {
  if (!control) return;
  const label = control.querySelector('.btn-label') ?? control.querySelector(':scope > span');
  if (label) label.textContent = text;
  else control.textContent = text;
}
function connect(root, close, kind, options, submit, message = 'Изменения сохранены.') {
  root.querySelectorAll('[data-demo-cancel]').forEach(control => control.addEventListener('click', close));
  const save = root.querySelector('[data-demo-save]');
  save?.addEventListener('click', () => {
    clearError(root);
    const result = submit();
    if (result === false) return;
    options.onSave?.(result);
    document.dispatchEvent(new CustomEvent('mockup:save', { detail: { kind, values: result } }));
    close();
    toast(typeof message === 'function' ? message(result) : message);
  });
  root.addEventListener('input', () => clearError(root));
  root.addEventListener('keydown', event => {
    if (event.key === 'Enter' && event.target instanceof HTMLInputElement && !['checkbox', 'radio'].includes(event.target.type)) {
      event.preventDefault();
      if (!save?.disabled) save?.click();
    }
  });
}

function miniWindow(preset) {
  const fields = `<span class="mini-label"></span><span class="mini-input"></span><span class="mini-label mini-label--short"></span><span class="mini-input"></span>`;
  const rows = `<span class="mini-list-row"></span><span class="mini-list-row"></span><span class="mini-list-row"></span>`;
  let content = fields;
  if (preset.kind === 'delete') content = `<span class="mini-warning">${icon('warning', 18)}</span><span class="mini-list-row"></span><span class="mini-list-row mini-list-row--short"></span>`;
  if (['files', 'filter', 'display'].includes(preset.kind)) content = `<span class="mini-input"></span>${rows}`;
  if (['record', 'property', 'task', 'database'].includes(preset.kind)) content = `<span class="mini-columns"><span>${fields}</span><span>${fields}</span></span>`;
  if (preset.kind === 'import') content = `<span class="mini-steps"><i></i><i></i><i></i></span><span class="mini-table">${rows}${rows}</span>`;
  if (preset.kind === 'progress') content = `<span class="mini-progress-caption"></span><span class="mini-progress"><i></i></span><span class="mini-list-row mini-list-row--short"></span>`;
  if (preset.kind === 'password') content = `<span class="mini-label"></span><span class="mini-input mini-input--password">••••••••</span><span class="mini-label"></span><span class="mini-input mini-input--password">••••••••</span>`;
  if (preset.kind === 'watermark') content = `<span class="mini-columns"><span>${fields}</span><span class="mini-paper"><i>КОПИЯ</i></span></span>`;
  return `<button type="button" class="window-card__preview window-card__preview--${preset.kind}" data-dialog="${preset.kind}" aria-label="Открыть окно «${html(preset.title)}»"><span class="mini-window mini-window--${preset.width}"><span class="mini-window__bar"><span>${icon(preset.icon, 12)}<b>${html(preset.title)}</b></span>${icon('close', 10)}</span><span class="mini-window__content">${content}</span><span class="mini-window__footer"><i></i><i class="${preset.kind === 'delete' ? 'is-danger' : ''}"></i></span></span></button>`;
}

export function renderWindows() {
  return `<section class="windows-page"><div class="windows-intro"><div><span class="windows-eyebrow">SMARTBASE · ОКНА И ФОРМЫ</span><h1>Одно приложение.<br>Единый язык окон.</h1><p>Короткое решение, подробная форма или работа с данными — знакомые элементы и понятное действие в каждом окне.</p></div><div class="windows-intro__metrics"><div><strong>${WINDOWS.length}</strong><span>типов окон</span></div><div><strong>${new Set(WINDOWS.map(item => item.width)).size}</strong><span>базовые ширины</span></div><div><strong>${html(tokens.values.ControlHeightStandard)} <small>px</small></strong><span>высота поля</span></div></div></div><div class="windows-section-heading"><h2>Каталог окон</h2><span>Откройте окно, чтобы проверить поведение</span></div><div class="window-gallery">${WINDOWS.map(preset => `<article class="window-card" id="window-${preset.kind}" data-window-kind="${preset.kind}">${miniWindow(preset)}<div class="window-card__body"><div class="window-card__title"><h3>${html(preset.title)}</h3><span>${preset.width} px</span></div><p>${html(preset.description)}</p><div class="window-card__footer">${badge(preset.type)}${button('Открыть окно', { variant: 'ghost', icon: 'arrowUpRight', attrs: `data-dialog="${preset.kind}" aria-label="Открыть окно «${html(preset.title)}»"` })}</div></div></article>`).join('')}</div></section>`;
}

function collectionSpec(id, options) {
  let color = '#007AFF';
  const colors = ['#007AFF', '#34C759', '#FF9500', '#FF3B30', '#AF52DE', '#8E8E93'];
  return {
    content: body(`${field('Название коллекции', { id: `${id}-name`, value: entityName(options), placeholder: 'Например, Проектная документация', attrs: 'required autocomplete="off"' })}${select('Группа', { id: `${id}-group`, options: ['Без группы', 'Проекты', 'Справочники', 'Рабочие материалы'] })}<div class="demo-color-field"><span>Цвет коллекции</span><div class="demo-color-list">${colors.map((item, index) => `<button type="button" class="demo-color-choice" style="--choice-color:${item}" data-demo-color="${item}" aria-label="${['Синий', 'Зеленый', 'Оранжевый', 'Красный', 'Фиолетовый', 'Серый'][index]}" aria-pressed="${index === 0}">${index === 0 ? icon('check', 14) : ''}</button>`).join('')}</div></div>${note('Коллекция хранит записи с одинаковым набором свойств.')}`),
    footer: footer(options.mode === 'edit' ? 'Сохранить' : 'Создать коллекцию'),
    mount(root, close) {
      root.querySelectorAll('[data-demo-color]').forEach(control => control.addEventListener('click', () => {
        color = control.dataset.demoColor;
        root.querySelectorAll('[data-demo-color]').forEach(item => { item.setAttribute('aria-pressed', String(item === control)); item.innerHTML = item === control ? icon('check', 14) : ''; });
      }));
      connect(root, close, 'collection', options, () => required(root, `${id}-name`) && { name: value(root, `${id}-name`), group: value(root, `${id}-group`), color }, result => `Коллекция «${result.name}» ${options.mode === 'edit' ? 'сохранена' : 'создана'}.`);
    },
  };
}

function recordSpec(id, options, task = false) {
  const name = entityName(options, task ? 'Подготовить комплект чертежей' : 'Кронштейн опорный');
  return {
    content: body(`<div class="demo-record-heading">${badge(task ? 'Задача' : 'Запись')}<span>${task ? 'Рабочий проект' : 'Изделия'} · ${options.mode === 'edit' ? 'Изменение записи' : 'Новая запись'}</span></div>${field('Название', { id: `${id}-name`, value: name, placeholder: task ? 'Что нужно сделать?' : 'Название записи', attrs: 'required' })}${pair(select('Коллекция', { id: `${id}-collection`, options: task ? ['Задачи проекта', 'Согласование', 'Рабочие задачи'] : ['Изделия', 'Проекты', 'Рабочие материалы'] }), select('Статус', { id: `${id}-status`, options: ['Новая', 'В работе', 'На согласовании', 'Готово'], value: options.value?.status ?? 'В работе' }))}${pair(select('Исполнитель', { id: `${id}-owner`, options: ['Не назначен', 'Иванов И. И.', 'Петрова А. С.', 'Смирнов Д. В.'], value: options.value?.owner ?? 'Иванов И. И.' }), field(task ? 'Срок' : 'Дата', { id: `${id}-date`, type: 'date', value: '2026-12-04' }))}${task ? select('Назначил', { id: `${id}-assigner`, options: ['Петрова А. С.', 'Иванов И. И.'] }) : field('Обозначение', { id: `${id}-code`, value: 'СБ.01.02.001', placeholder: 'Обозначение изделия' })}${textarea('Описание', { id: `${id}-description`, value: options.value?.description ?? (task ? 'Проверить состав комплекта и передать на согласование.' : 'Опорный элемент сборки. Проверить размеры перед выдачей в производство.'), rows: 3 })}`),
    footer: footer(task && options.mode !== 'edit' ? 'Создать задачу' : 'Сохранить'),
    mount(root, close) {
      connect(root, close, task ? 'task' : 'record', options, () => required(root, `${id}-name`) && { name: value(root, `${id}-name`), title: value(root, `${id}-name`), collection: value(root, `${id}-collection`), status: value(root, `${id}-status`), owner: value(root, `${id}-owner`), date: value(root, `${id}-date`), description: value(root, `${id}-description`) }, task ? 'Задача сохранена.' : 'Запись сохранена.');
    },
  };
}

function propertySpec(id, options) {
  let type = 'text';
  const settings = () => {
    if (type === 'number') return pair(select('Формат числа', { id: `${id}-format`, options: ['Обычное число', 'Денежный', 'Проценты'] }), select('Знаков после запятой', { id: `${id}-decimals`, options: ['Автоматически', '0', '1', '2', '3'], value: '2' }));
    if (type === 'date') return `${toggle('Отображать в календаре', { checked: true })}${checkbox('Показывать время', { checked: false })}`;
    if (type === 'user') return `${select('Значение по умолчанию', { id: `${id}-default-user`, options: ['Без значения', 'Текущий пользователь'] })}${toggle('Использовать как исполнителя задачи', {})}`;
    if (type === 'select') return `<div class="demo-option-list" data-demo-option-list>${['Новая', 'В работе', 'Готово'].map((name, index) => `<div class="demo-option-row">${icon('gripVertical', 15)}<input aria-label="Пункт ${index + 1}" value="${html(name)}"><button type="button" data-demo-remove-option aria-label="Убрать пункт">${icon('close', 16)}</button></div>`).join('')}</div>${button('Добавить пункт', { variant: 'ghost', icon: 'plus', attrs: 'data-demo-add-option' })}`;
    if (type === 'file') return `${field('Папка файлов', { id: `${id}-folder`, value: '/Рабочие файлы/Проект', attrs: 'readonly' })}${button('Выбрать папку', { icon: 'folder', attrs: 'data-demo-choose-folder' })}${toggle('Подставлять путь автоматически', {})}`;
    if (type === 'relation') return `${select('Связанная коллекция', { id: `${id}-relation`, options: ['Проекты', 'Изделия', 'Справочник сотрудников'] })}${select('Связь', { id: `${id}-cardinality`, options: ['Одна запись', 'Несколько записей'] })}`;
    if (type === 'checkbox') return checkbox('Включено по умолчанию', { checked: false });
    return `${field('Подсказка', { id: `${id}-hint`, placeholder: 'Поможет заполнить свойство' })}${checkbox('Многострочное поле', { checked: false })}`;
  };
  return {
    content: body(`${field('Название свойства', { id: `${id}-name`, value: entityName(options, 'Примечание'), attrs: 'required' })}${caption('Тип значения')}<div class="demo-type-grid">${PROPERTY_TYPES.map(([key, label, glyph]) => `<button type="button" class="demo-type-choice" data-demo-property-type="${key}" aria-pressed="${key === type}">${icon(glyph, 18)}<span>${label}</span>${key === type ? `<i>${icon('check', 13)}</i>` : '<i></i>'}</button>`).join('')}</div><div class="demo-property-settings" data-demo-property-settings>${caption('Настройки свойства')}${settings()}</div><div class="demo-form-divider"></div>${checkbox('Обязательное свойство', { checked: false, attrs: 'data-demo-required-property' })}`),
    footer: footer(options.mode === 'edit' ? 'Сохранить' : 'Создать свойство'),
    mount(root, close) {
      root.querySelectorAll('[data-demo-property-type]').forEach(control => control.addEventListener('click', () => {
        type = control.dataset.demoPropertyType;
        root.querySelectorAll('[data-demo-property-type]').forEach(item => { item.setAttribute('aria-pressed', String(item === control)); item.querySelector('i').innerHTML = item === control ? icon('check', 13) : ''; });
        root.querySelector('[data-demo-property-settings]').innerHTML = caption('Настройки свойства') + settings();
      }));
      root.addEventListener('click', event => {
        if (event.target.closest('[data-demo-add-option]')) {
          const list = root.querySelector('[data-demo-option-list]');
          const row = document.createElement('div'); row.className = 'demo-option-row';
          row.innerHTML = `${icon('gripVertical', 15)}<input aria-label="Новый пункт" placeholder="Новый пункт"><button type="button" data-demo-remove-option aria-label="Убрать пункт">${icon('close', 16)}</button>`;
          list.append(row); row.querySelector('input').focus();
        }
        event.target.closest('[data-demo-remove-option]')?.closest('.demo-option-row')?.remove();
        if (event.target.closest('[data-demo-choose-folder]')) { input(root, `${id}-folder`).value = '/Рабочие файлы/Комплект КД'; toast('Папка выбрана.'); }
      });
      connect(root, close, 'property', options, () => {
        if (!required(root, `${id}-name`)) return false;
        return { name: value(root, `${id}-name`), type, options: [...root.querySelectorAll('[data-demo-option-list] input')].map(item => item.value).filter(Boolean) };
      }, 'Свойство сохранено.');
    },
  };
}

function deleteSpec(id, options) {
  const name = entityName(options, 'Рабочие материалы');
  return {
    content: body(`<div class="demo-delete-symbol">${icon('trash', 28)}</div><h3 class="demo-delete-title">Удалить «${html(name)}»?</h3><p class="demo-delete-description">Коллекция и все ее записи будут удалены из списка.</p><div class="demo-delete-counts">${badge('12 записей')}${badge('6 свойств')}</div>${note('Файлы по ссылкам останутся на диске. Это действие не удаляет сами документы.', 'danger')}`),
    footer: footer('Удалить', { danger: true }),
    mount(root, close) { connect(root, close, 'delete', options, () => ({ name, deleted: true }), 'Коллекция удалена.'); },
  };
}

function filterSpec(id, options) {
  const entries = [['В работе', 18], ['Готово', 24], ['Новая', 7], ['На согласовании', 5], ['Без значения', 2]];
  const chosen = new Set(entries.map(([name]) => name));
  return {
    content: body(`${field('Поиск значений', { id: `${id}-search`, placeholder: 'Найти значение', type: 'search' })}<div class="demo-filter-toolbar">${checkbox('Выбрать все', { checked: true, attrs: 'data-demo-filter-all' })}<span data-demo-filter-count>Выбрано 5</span></div><div class="demo-filter-values" data-demo-filter-values></div>`),
    footer: footer('Применить', { left: button('Сбросить', { variant: 'ghost', attrs: 'data-demo-filter-reset' }) }),
    mount(root, close) {
      const render = () => {
        const query = value(root, `${id}-search`).toLocaleLowerCase('ru');
        const visible = entries.filter(([name]) => name.toLocaleLowerCase('ru').includes(query));
        root.querySelector('[data-demo-filter-values]').innerHTML = visible.length ? visible.map(([name, count]) => `<div class="demo-filter-row">${checkbox(name, { checked: chosen.has(name), attrs: `data-demo-filter-value="${html(name)}"` })}<span>${count}</span></div>`).join('') : '<div class="demo-compact-empty">Совпадений нет</div>';
        root.querySelector('[data-demo-filter-count]').textContent = `Выбрано ${chosen.size}`;
        const all = root.querySelector('[data-demo-filter-all]');
        const control = all?.matches('input') ? all : all?.querySelector('input');
        if (control) { control.checked = chosen.size === entries.length; control.indeterminate = chosen.size > 0 && chosen.size < entries.length; }
      };
      input(root, `${id}-search`).addEventListener('input', render);
      root.addEventListener('change', event => {
        const item = event.target.closest('[data-demo-filter-value]');
        if (item) { const name = item.dataset.demoFilterValue; event.target.checked ? chosen.add(name) : chosen.delete(name); render(); }
        if (event.target.closest('[data-demo-filter-all]')) { chosen.clear(); if (event.target.checked) entries.forEach(([name]) => chosen.add(name)); render(); }
      });
      root.querySelector('[data-demo-filter-reset]').addEventListener('click', () => { entries.forEach(([name]) => chosen.add(name)); input(root, `${id}-search`).value = ''; render(); });
      render();
      connect(root, close, 'filter', options, () => ({ values: [...chosen] }), 'Фильтр применен.');
    },
  };
}

function filesSpec(id, options) {
  const files = [
    { name: 'Сборочный чертеж.pdf', size: '1,8 МБ', type: 'PDF', date: '01.12.2026' },
    { name: 'Спецификация.xlsx', size: '248 КБ', type: 'XLSX', date: '01.12.2026' },
    { name: 'Корпус — вид спереди.png', size: '860 КБ', type: 'PNG', date: '30.11.2026' },
    { name: 'Пояснительная записка.pdf', size: '420 КБ', type: 'PDF', date: '29.11.2026' },
  ];
  const chosen = new Set();
  return {
    content: body(`<div class="demo-files-toolbar"><div class="demo-file-path">${icon('folder', 17)}<span>Рабочие файлы</span>${icon('chevronRight', 14)}<strong>Проект</strong></div>${button('Добавить файл', { icon: 'plus', attrs: 'data-demo-add-file' })}</div>${field('Поиск файлов', { id: `${id}-search`, placeholder: 'Название или формат', type: 'search' })}<div class="demo-file-table-head"><span>Название</span><span>Размер</span><span>Изменен</span></div><div class="demo-file-list" data-demo-file-list></div>`),
    footer: footer('Выбрать файлы', { left: '<span class="demo-selection-count" data-demo-file-count>Ничего не выбрано</span>' }),
    mount(root, close) {
      const render = () => {
        const query = value(root, `${id}-search`).toLocaleLowerCase('ru');
        const visible = files.filter(file => `${file.name} ${file.type}`.toLocaleLowerCase('ru').includes(query));
        root.querySelector('[data-demo-file-list]').innerHTML = visible.length ? visible.map(file => `<div class="demo-file-row${chosen.has(file.name) ? ' is-selected' : ''}"><div>${checkbox('', { checked: chosen.has(file.name), attrs: `data-demo-file="${html(file.name)}" aria-label="Выбрать ${html(file.name)}"` })}<span class="demo-file-format demo-file-format--${file.type.toLowerCase()}">${file.type}</span><span class="demo-file-name">${html(file.name)}</span></div><span>${file.size}</span><span>${file.date}</span></div>`).join('') : '<div class="demo-compact-empty">Файлы не найдены</div>';
        root.querySelector('[data-demo-file-count]').textContent = chosen.size ? `Выбрано файлов: ${chosen.size}` : 'Ничего не выбрано';
        root.querySelector('[data-demo-save]').disabled = chosen.size === 0;
      };
      input(root, `${id}-search`).addEventListener('input', render);
      root.addEventListener('change', event => { const item = event.target.closest('[data-demo-file]'); if (!item) return; event.target.checked ? chosen.add(item.dataset.demoFile) : chosen.delete(item.dataset.demoFile); render(); });
      root.querySelector('[data-demo-add-file]').addEventListener('click', () => {
        const file = { name: `Чертеж_${String(files.length + 1).padStart(2, '0')}.pdf`, size: '512 КБ', type: 'PDF', date: '01.12.2026' };
        files.push(file); chosen.add(file.name); input(root, `${id}-search`).value = ''; render(); toast('Файл добавлен в список.');
      });
      render();
      connect(root, close, 'files', options, () => ({ files: files.filter(file => chosen.has(file.name)) }), result => `Выбрано файлов: ${result.files.length}.`);
    },
  };
}

function importSpec(id, options) {
  let step = 0;
  let collection = 'План работ';
  let format = 'xlsx';
  let sourceName = 'План_работ.xlsx';
  let target = 'new';
  const headers = ['Название', 'Статус', 'Исполнитель', 'Срок'];
  const mapping = [...headers];
  const panel = () => {
    if (step === 0) return `<div class="demo-import-source"><div>${caption('Источник данных')}${select('Формат', { id: `${id}-format`, options: [{ value: 'xlsx', label: 'Книга Excel (.xlsx)' }, { value: 'csv', label: 'CSV (.csv)' }, { value: 'json', label: 'JSON (.json)' }], value: format })}${field('Файл', { id: `${id}-source`, value: sourceName, attrs: 'readonly' })}${button('Выбрать другой файл', { icon: 'folder', attrs: 'data-demo-import-file' })}</div><div>${caption('Куда импортировать')}${select('Размещение', { id: `${id}-target`, options: [{ value: 'new', label: 'Создать новую коллекцию' }, { value: 'existing', label: 'Добавить в существующую коллекцию' }], value: target })}${field('Название коллекции', { id: `${id}-name`, value: collection, attrs: 'required' })}${note('Первая строка файла содержит названия свойств.')}</div></div>`;
    if (step === 1) return `${caption('Сопоставление свойств', '4 столбца файла')}<div class="demo-import-mapping">${headers.map((name, index) => `<div><span class="demo-import-source-name">${icon('columns', 16)}${name}</span>${icon('arrowRight', 16)}${select('', { id: `${id}-map-${index}`, options: [...headers, 'Не импортировать'], value: mapping[index], attrs: `data-demo-import-map="${index}" aria-label="Свойство для столбца ${name}"` })}</div>`).join('')}</div>${caption('Первые строки файла')}<div class="demo-preview-table-wrap"><table class="demo-preview-table"><thead><tr>${headers.map(name => `<th>${name}</th>`).join('')}</tr></thead><tbody><tr><td>Проверить комплект</td><td>${badge('В работе')}</td><td>Иванов И. И.</td><td>04.12.2026</td></tr><tr><td>Согласовать чертежи</td><td>${badge('Новая')}</td><td>Петрова А. С.</td><td>07.12.2026</td></tr></tbody></table></div>`;
    return `<div class="demo-import-ready">${icon('checkCircle', 36)}<h3>Данные готовы к импорту</h3><p>${target === 'new' ? 'Будет создана коллекция' : 'Записи будут добавлены в коллекцию'} «${html(collection)}».</p></div><div class="demo-import-stats"><div><strong>24</strong><span>записи</span></div><div><strong>${mapping.filter(name => name !== 'Не импортировать').length}</strong><span>свойства</span></div><div><strong>0</strong><span>ошибок</span></div></div>${note(`Источник: ${html(sourceName)}. Исходный файл останется без изменений.`)}`;
  };
  return {
    content: body(`<div class="demo-stepper">${['Источник', 'Сопоставление', 'Проверка'].map((name, index) => `<button type="button" data-demo-import-step="${index}" aria-current="${index === 0 ? 'step' : 'false'}"><i>${index + 1}</i><span>${name}</span></button>`).join('')}</div><div class="demo-import-panel" data-demo-import-panel>${panel()}</div>`),
    footer: `<div class="demo-dialog-footer">${button('Отмена', { attrs: 'data-demo-cancel' })}<div class="demo-dialog-footer__actions">${button('Назад', { attrs: 'data-demo-import-back', disabled: true })}${button('Далее', { variant: 'primary', icon: 'arrowRight', attrs: 'data-demo-import-next' })}</div></div>`,
    mount(root, close) {
      const render = () => {
        root.querySelector('[data-demo-import-panel]').innerHTML = panel();
        root.querySelectorAll('[data-demo-import-step]').forEach(control => { control.setAttribute('aria-current', Number(control.dataset.demoImportStep) === step ? 'step' : 'false'); control.classList.toggle('is-complete', Number(control.dataset.demoImportStep) < step); });
        root.querySelector('[data-demo-import-back]').disabled = step === 0;
        setLabel(root.querySelector('[data-demo-import-next]'), step === 2 ? 'Импортировать' : 'Далее');
      };
      const remember = () => { if (step === 0) { if (!required(root, `${id}-name`)) return false; collection = value(root, `${id}-name`); format = value(root, `${id}-format`); target = value(root, `${id}-target`); } return true; };
      root.querySelector('[data-demo-cancel]').addEventListener('click', close);
      root.querySelector('[data-demo-import-back]').addEventListener('click', () => { if (step > 0) { step--; clearError(root); render(); } });
      root.querySelector('[data-demo-import-next]').addEventListener('click', () => {
        if (!remember()) return;
        if (step < 2) { step++; render(); return; }
        const result = { name: collection, rows: 24, mapping, format, sourceName, target };
        options.onSave?.(result); document.dispatchEvent(new CustomEvent('mockup:save', { detail: { kind: 'import', values: result } })); close(); toast('Импортировано 24 записи.');
      });
      root.addEventListener('click', event => {
        const tab = event.target.closest('[data-demo-import-step]');
        if (tab && remember()) { step = Number(tab.dataset.demoImportStep); clearError(root); render(); }
        if (event.target.closest('[data-demo-import-file]')) { sourceName = `План_работ_новый.${format}`; input(root, `${id}-source`).value = sourceName; toast('Файл выбран.'); }
      });
      root.addEventListener('change', event => {
        if (event.target.matches('[data-demo-import-map]')) mapping[Number(event.target.dataset.demoImportMap)] = event.target.value;
        if (event.target.id === `${id}-format`) { format = event.target.value; sourceName = sourceName.replace(/\.[^.]+$/, `.${format}`); input(root, `${id}-source`).value = sourceName; }
        if (event.target.id === `${id}-target`) target = event.target.value;
      });
      root.addEventListener('input', () => clearError(root));
      render();
    },
  };
}

function progressSpec(id, options) {
  return {
    content: body(`<div class="demo-progress-heading"><span class="demo-progress-icon">${icon('folder', 24)}</span><div><h3>Подготовка комплекта документов</h3><p data-demo-progress-phase>Чтение исходных данных</p></div></div><div class="demo-progress-line"><strong data-demo-progress-percent>0 %</strong><span data-demo-progress-count>0 из 128 файлов</span></div><div class="demo-progress-track" role="progressbar" aria-label="Подготовка комплекта" aria-valuemin="0" aria-valuemax="100" aria-valuenow="0" data-demo-progress-track><i data-demo-progress-bar></i></div><div class="demo-progress-detail"><span class="demo-status-dot"></span><span data-demo-progress-detail>Обработка выполняется</span></div>`),
    footer: `<div class="demo-dialog-footer"><span class="demo-selection-count">Можно продолжить работу после завершения</span><div class="demo-dialog-footer__actions">${button('Отмена', { attrs: 'data-demo-progress-cancel' })}${button('Готово', { variant: 'primary', attrs: 'data-demo-progress-done', disabled: true })}</div></div>`,
    mount(root, close) {
      let percent = 0; let finished = false;
      const tick = () => {
        percent = Math.min(100, percent + 3);
        root.querySelector('[data-demo-progress-percent]').textContent = `${percent} %`;
        root.querySelector('[data-demo-progress-count]').textContent = `${Math.floor(percent * 1.28)} из 128 файлов`;
        root.querySelector('[data-demo-progress-bar]').style.width = `${percent}%`;
        root.querySelector('[data-demo-progress-track]').setAttribute('aria-valuenow', String(percent));
        root.querySelector('[data-demo-progress-phase]').textContent = percent < 30 ? 'Чтение исходных данных' : percent < 70 ? 'Проверка состава комплекта' : percent < 100 ? 'Подготовка файлов' : 'Комплект готов';
        if (percent === 100) { finished = true; clearInterval(timer); root.querySelector('[data-demo-progress-done]').disabled = false; root.querySelector('[data-demo-progress-detail]').textContent = 'Все файлы подготовлены'; root.querySelector('.demo-status-dot').classList.add('is-complete'); setLabel(root.querySelector('[data-demo-progress-cancel]'), 'Закрыть'); }
      };
      const timer = setInterval(tick, 140);
      root.addEventListener('modal:closed', () => clearInterval(timer), { once: true });
      root.querySelector('[data-demo-progress-cancel]').addEventListener('click', () => { clearInterval(timer); close(); if (!finished) toast('Операция остановлена.', 'warning'); });
      root.querySelector('[data-demo-progress-done]').addEventListener('click', () => { options.onSave?.({ files: 128 }); close(); toast('Комплект документов готов.'); });
    },
  };
}

function databaseSpec(id, options) {
  let provider = 'sqlite';
  const panel = () => provider === 'sqlite'
    ? `${field('Файл базы данных', { id: `${id}-path`, value: '/Рабочие базы/Основная.db', attrs: 'readonly' })}${button('Выбрать файл', { icon: 'folder', attrs: 'data-demo-database-file' })}${note('База SQLite хранится в одном файле. Можно подключить существующую базу.')}`
    : `${pair(field('Сервер', { id: `${id}-host`, value: 'localhost', attrs: 'required' }), field('Порт', { id: `${id}-port`, value: '5432', type: 'number', attrs: 'min="1" max="65535"' }))}${field('Имя базы', { id: `${id}-database`, value: 'smartbase' })}${pair(field('Пользователь', { id: `${id}-user`, value: 'user' }), field('Пароль', { id: `${id}-password`, type: 'password', placeholder: 'Пароль подключения', attrs: 'autocomplete="off"' }))}${button('Проверить подключение', { icon: 'checkCircle', attrs: 'data-demo-database-check' })}<div class="demo-connection-status" data-demo-connection-status hidden>${icon('checkCircle', 16)}<span>Подключение доступно</span></div>`;
  return {
    content: body(`${field('Название базы', { id: `${id}-name`, value: entityName(options, 'Основная'), attrs: 'required' })}<div class="demo-segmented" role="group" aria-label="Способ хранения"><button type="button" data-demo-provider="sqlite" aria-pressed="true">${icon('fileText', 16)}SQLite</button><button type="button" data-demo-provider="postgres" aria-pressed="false">${icon('database', 16)}PostgreSQL</button></div><div class="demo-database-panel" data-demo-database-panel>${panel()}</div>`),
    footer: footer('Подключить'),
    mount(root, close) {
      root.querySelectorAll('[data-demo-provider]').forEach(control => control.addEventListener('click', () => { provider = control.dataset.demoProvider; clearError(root); root.querySelectorAll('[data-demo-provider]').forEach(item => item.setAttribute('aria-pressed', String(item === control))); root.querySelector('[data-demo-database-panel]').innerHTML = panel(); }));
      root.addEventListener('click', event => {
        if (event.target.closest('[data-demo-database-file]')) { input(root, `${id}-path`).value = '/Рабочие базы/Проект.db'; toast('Файл базы выбран.'); }
        if (event.target.closest('[data-demo-database-check]')) { if (!required(root, `${id}-host`, 'Введите адрес сервера.')) return; root.querySelector('[data-demo-connection-status]').hidden = false; }
      });
      connect(root, close, 'database', options, () => {
        if (!required(root, `${id}-name`)) return false;
        if (provider === 'postgres' && !required(root, `${id}-host`, 'Введите адрес сервера.')) return false;
        return { name: value(root, `${id}-name`), provider };
      }, 'База подключена.');
    },
  };
}

function passwordSpec(id, options) {
  let visible = false;
  return {
    content: body(`${note('Пароль понадобится для доступа к этой базе данных.')}${field('Новый пароль', { id: `${id}-password`, type: 'password', placeholder: 'Не менее 6 символов', attrs: 'autocomplete="new-password" data-demo-secret' })}${field('Повторите пароль', { id: `${id}-repeat`, type: 'password', placeholder: 'Введите пароль еще раз', attrs: 'autocomplete="new-password" data-demo-secret' })}${button('Показать пароль', { variant: 'ghost', icon: 'eye', attrs: 'data-demo-password-visibility aria-pressed="false"' })}`),
    footer: footer('Сохранить пароль'),
    mount(root, close) {
      root.querySelector('[data-demo-password-visibility]').addEventListener('click', event => { visible = !visible; root.querySelectorAll('[data-demo-secret]').forEach(control => { control.type = visible ? 'text' : 'password'; }); const control = event.currentTarget; control.setAttribute('aria-pressed', String(visible)); setLabel(control, visible ? 'Скрыть пароль' : 'Показать пароль'); });
      connect(root, close, 'password', options, () => {
        if (input(root, `${id}-password`).value.length < 6) return fail(root, 'Введите пароль длиной не менее 6 символов.', `${id}-password`);
        if (input(root, `${id}-password`).value !== input(root, `${id}-repeat`).value) return fail(root, 'Пароли не совпадают.', `${id}-repeat`);
        return { updated: true };
      }, 'Пароль сохранен.');
    },
  };
}

function displaySpec(id, options) {
  const columns = ['Название', 'Статус', 'Исполнитель', 'Срок', 'Описание', 'Файлы'];
  const visible = new Set(['Название', 'Статус', 'Исполнитель', 'Срок']);
  return {
    content: body(`${note('Скрытые свойства останутся в коллекции. Меняется только их отображение.')}<div class="demo-display-list" data-demo-display-list></div>`),
    footer: footer('Применить', { left: '<span class="demo-selection-count" data-demo-display-count></span>' }),
    mount(root, close) {
      const render = () => {
        root.querySelector('[data-demo-display-list]').innerHTML = columns.map((name, index) => `<div class="demo-display-row">${icon('gripVertical', 16)}${checkbox(name, { checked: visible.has(name), attrs: `data-demo-visible="${html(name)}"` })}<div><button type="button" data-demo-move="${index}" data-direction="-1" aria-label="Поднять «${name}»" ${index === 0 ? 'disabled' : ''}>${icon('chevronUp', 16)}</button><button type="button" data-demo-move="${index}" data-direction="1" aria-label="Опустить «${name}»" ${index === columns.length - 1 ? 'disabled' : ''}>${icon('chevronDown', 16)}</button></div></div>`).join('');
        root.querySelector('[data-demo-display-count]').textContent = `Показано ${visible.size} из ${columns.length}`;
      };
      root.addEventListener('change', event => { const control = event.target.closest('[data-demo-visible]'); if (control) { event.target.checked ? visible.add(control.dataset.demoVisible) : visible.delete(control.dataset.demoVisible); render(); } });
      root.addEventListener('click', event => { const control = event.target.closest('[data-demo-move]'); if (!control || control.disabled) return; const from = Number(control.dataset.demoMove); const to = from + Number(control.dataset.direction); [columns[from], columns[to]] = [columns[to], columns[from]]; render(); });
      render();
      connect(root, close, 'display', options, () => visible.size ? { columns: columns.filter(name => visible.has(name)) } : fail(root, 'Оставьте хотя бы одно свойство.'), 'Отображение обновлено.');
    },
  };
}

function watermarkSpec(id, options) {
  const numeric = (root, name, fallback) => { const raw = value(root, `${id}-${name}`).replace(',', '.'); const parsed = raw === '' ? NaN : Number(raw); return Number.isFinite(parsed) ? parsed : fallback; };
  return {
    content: body(`<div class="demo-watermark-layout"><div class="demo-watermark-settings"><div class="demo-watermark-file">${icon('fileText', 20)}<div><strong data-demo-pdf-name>Сборочный чертеж.pdf</strong><span>24 страницы · 1,8 МБ</span></div>${button('Выбрать', { variant: 'ghost', attrs: 'data-demo-pdf-file' })}</div>${select('Режим', { id: `${id}-mode`, options: [{ value: 'free', label: 'Свободный текст' }, { value: 'registered', label: 'С записью в таблицу' }], value: 'free' })}<div data-demo-free-text>${textarea('Текст водяного знака', { id: `${id}-text`, value: 'КОПИЯ', rows: 2 })}</div><div class="demo-watermark-issued" data-demo-issued hidden>${pair(field('Номер экземпляра', { id: `${id}-copy`, value: '3', type: 'number', attrs: 'min="1"' }), field('Дата', { id: `${id}-date`, type: 'date', value: '2026-12-01' }))}${field('Получатель', { id: `${id}-recipient`, value: 'Иванов И. И.' })}${field('Предупреждение', { id: `${id}-warning`, value: 'Только для ознакомления' })}</div>${select('Размещение', { id: `${id}-placement`, options: [{ value: 'repeat', label: 'Блоками по всей странице' }, { value: 'center', label: 'По центру' }], value: 'repeat' })}${pair(field('Прозрачность, %', { id: `${id}-opacity`, value: '76.5', type: 'number', attrs: 'min="0" max="100" step="0.5" inputmode="decimal"' }), field('Наклон, °', { id: `${id}-angle`, value: '35', type: 'number', attrs: 'step="1" inputmode="decimal"' }))}<details class="demo-watermark-more"><summary>Размеры и интервалы</summary>${pair(field('Ширина блока, мм', { id: `${id}-width`, value: '90', type: 'number', attrs: 'min="20" max="180"' }), field('Интервал, мм', { id: `${id}-gap`, value: '24', type: 'number', attrs: 'min="0" max="100"' }))}</details></div><div class="demo-watermark-preview"><div class="demo-watermark-preview__caption"><span>Предварительный просмотр</span>${badge('Страница 1 из 24')}</div><div class="demo-watermark-paper" role="img" aria-label="Страница PDF с водяным знаком"><div class="demo-paper-drawing"><span class="demo-drawing-line demo-drawing-line--one"></span><span class="demo-drawing-line demo-drawing-line--two"></span><span class="demo-drawing-circle"></span><span class="demo-drawing-dimension">160</span><span class="demo-drawing-title"><b>КРОНШТЕЙН ОПОРНЫЙ</b><i>СБ.01.02.001</i></span></div><div class="demo-watermark-layer" data-demo-watermark-layer></div></div><div class="demo-watermark-summary" data-demo-watermark-summary aria-live="polite"></div></div></div>`),
    footer: footer('Создать копию', { left: '<span class="demo-selection-count">Исходный PDF останется без изменений</span>' }),
    mount(root, close) {
      const render = () => {
        const registered = value(root, `${id}-mode`) === 'registered';
        root.querySelector('[data-demo-issued]').hidden = !registered;
        root.querySelector('[data-demo-free-text]').hidden = registered;
        const transparency = Math.max(0, Math.min(100, numeric(root, 'opacity', 76.5)));
        const angle = numeric(root, 'angle', 35);
        const size = Math.max(60, Math.min(160, numeric(root, 'width', 90) * 1.1));
        const gap = Math.max(0, Math.min(100, numeric(root, 'gap', 24)));
        const heading = registered ? 'КОПИЯ' : value(root, `${id}-text`) || 'КОПИЯ';
        const detail = registered ? `<span>Экземпляр № ${html(value(root, `${id}-copy`))}</span><span>${html(value(root, `${id}-recipient`))}</span><span>${html(value(root, `${id}-date`).split('-').reverse().join('.'))}</span><small>${html(value(root, `${id}-warning`))}</small>` : '';
        const positions = value(root, `${id}-placement`) === 'center' ? [[50, 50]] : [[-1, 7], [52, 7], [105, 7], [-1, 39], [52, 39], [105, 39], [-1, 71], [52, 71], [105, 71], [-1, 103], [52, 103], [105, 103]];
        root.querySelector('[data-demo-watermark-layer]').innerHTML = positions.map(([left, top], index) => `<div class="demo-watermark-block" style="left:${left}%;top:${top + (index > 2 ? (gap - 24) * Math.floor(index / 3) / 8 : 0)}%;width:${size}px;opacity:${1 - transparency / 100};transform:translate(-50%,-50%) rotate(${-angle}deg)"><b>${html(heading)}</b>${detail}</div>`).join('');
        root.querySelector('[data-demo-watermark-summary]').textContent = `${transparency.toLocaleString('ru-RU')} % прозрачности · наклон ${angle.toLocaleString('ru-RU')}°`;
      };
      root.querySelectorAll('input,textarea,select').forEach(control => { control.addEventListener('input', render); control.addEventListener('change', render); });
      root.querySelector('[data-demo-pdf-file]').addEventListener('click', () => { root.querySelector('[data-demo-pdf-name]').textContent = 'Комплект чертежей.pdf'; toast('PDF выбран.'); });
      render();
      connect(root, close, 'watermark', options, () => {
        const opacity = numeric(root, 'opacity', NaN);
        const angle = numeric(root, 'angle', NaN);
        if (!Number.isFinite(opacity) || opacity < 0 || opacity > 100) return fail(root, 'Прозрачность должна быть от 0 до 100%.', `${id}-opacity`);
        if (!Number.isFinite(angle)) return fail(root, 'Введите угол наклона.', `${id}-angle`);
        const registered = value(root, `${id}-mode`) === 'registered';
        if (registered && !required(root, `${id}-recipient`, 'Укажите получателя.')) return false;
        if (!registered && !required(root, `${id}-text`, 'Введите текст водяного знака.')) return false;
        return { mode: registered ? 'registered' : 'free', transparency: opacity, angle, placement: value(root, `${id}-placement`) };
      }, 'Копия PDF подготовлена.');
    },
  };
}

export function openDemoDialog(kind, options = {}) {
  const preset = WINDOWS.find(item => item.kind === kind);
  if (!preset) { toast('Выберите окно из каталога.', 'warning'); return null; }
  const id = `demo-window-${++dialogSequence}`;
  const builders = { collection: collectionSpec, record: (prefix, opts) => recordSpec(prefix, opts), property: propertySpec, delete: deleteSpec, filter: filterSpec, files: filesSpec, import: importSpec, progress: progressSpec, database: databaseSpec, task: (prefix, opts) => recordSpec(prefix, opts, true), password: passwordSpec, display: displaySpec, watermark: watermarkSpec };
  const spec = builders[kind](id, options);
  const titles = { collection: 'Новая коллекция', record: 'Новая запись', property: 'Новое свойство', delete: 'Удаление коллекции', filter: 'Фильтр значений', files: 'Выбор файлов', import: 'Импорт данных', progress: 'Подготовка документов', database: 'Подключение базы данных', task: 'Новая задача', password: 'Пароль базы данных', display: 'Отображение свойств', watermark: 'Водяной знак на PDF' };
  const editTitles = { collection: 'Изменение коллекции', record: 'Изменение записи', property: 'Изменение свойства', task: 'Изменение задачи' };
  return openModal({ title: options.mode === 'edit' ? editTitles[kind] ?? titles[kind] : titles[kind], subtitle: '', width: preset.width, content: spec.content, footer: spec.footer, onMount: (root, close) => spec.mount(root, close) });
}
