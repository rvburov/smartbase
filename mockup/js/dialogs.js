import { tokens } from './tokens.js';
import { icon } from './icons.js';
import { comboGlyph } from './ui.js';

// Только окна с подтвержденным вызовом из рабочего интерфейса. Schema-overload
// RecordDialog(repository, collection, record) здесь намеренно отсутствует.
const metric = (key, fallback) => Number(tokens.values[key] ?? fallback);
const BASE = metric('DialogWidthBase', 520);
const COMPACT = metric('DialogWidthCompact', 420);
const source = name => `Controls/Dialogs/${name}.axaml`;
const item = (id, title, className, caller, context, width = BASE, referenceHeight) => ({ id, title, source: source(className), caller, context, width, referenceHeight, className });
export const dialogCatalog = [
  item('create-item', 'Создать', 'CreateItemDialog', 'Controls/Components/Sidebar/SidebarTree.axaml.cs:1685', 'Создание коллекции или группы в дереве конструктора', BASE, 342),
  item('collection-edit', 'Изменение коллекции', 'CollectionDialog', 'Controls/Components/Sidebar/SidebarTree.axaml.cs:2147', 'Изменение существующей коллекции', BASE, 273),
  item('group-edit', 'Изменение группы', 'GroupDialog', 'Controls/Components/Sidebar/SidebarTree.axaml.cs:2099', 'Изменение существующей группы', BASE, 273),
  item('collection-location', 'Расположение', 'LocationDialog', 'Controls/Components/Sidebar/SidebarTree.axaml.cs:2466', 'Перемещение группы или коллекции', BASE, 204),
  item('record-location', 'Расположение', 'RecordLocationDialog', 'Views/ConstructorDb/ConstructorControllerView.axaml.cs:570', 'Перемещение записи', BASE, 229),
  item('calendar-record', 'Новая запись', 'RecordDialog', 'Views/ConstructorDb/Calendar/CalendarControllerView.axaml.cs:927', 'Создание события в календаре; календарный overload', BASE, 583),
  item('calendar-record-edit', 'Изменить запись', 'RecordDialog', 'Views/ConstructorDb/Calendar/CalendarControllerView.axaml.cs:987', 'Изменение события календаря; только календарный overload', BASE, 583),
  item('task-edit', 'Изменить задачу', 'TaskDialog', 'Views/Tasks/TasksControllerView.axaml.cs:829', 'Изменение существующей задачи', BASE, 715),
  item('property-system-name', 'Изменение свойства', 'PropertyEditorDialog', 'Views/ConstructorDb/ConstructorControllerView.axaml.cs:890', 'Переименование базового свойства; тип Текст менять нельзя', BASE, 282),
  item('property-new', 'Создание свойства', 'PropertyEditorDialog', 'Views/ConstructorDb/ConstructorControllerView.axaml.cs:763', 'Создание свойства в текущей коллекции', BASE, 204),
  item('confirm', 'Подтверждение', 'ConfirmDialog', 'Views/ConstructorDb/ConstructorControllerView.axaml.cs:475', 'Подтверждение удаления выбранных записей', COMPACT, 95),
  item('password-set', 'Установить пароль базы «Демонстрационная база»', 'PasswordDialog', 'Views/Profile/ProfileView.axaml.cs:326', 'PasswordDialog.ForSet: установка пароля базы', COMPACT, 331),
  item('password-unlock', 'База данных защищена', 'PasswordDialog', 'Views/MainWindow.axaml.cs:1313', 'PasswordDialog.ForUnlock: открытие запертой базы', COMPACT, 197),
  item('shortcut', 'Сочетание клавиш', 'ShortcutCaptureDialog', 'Views/Settings/SettingsShortcutsPanel.cs:232', 'Изменение сочетания клавиш', COMPACT, 157),
  item('progress', 'Импорт данных', 'ProgressDialog', 'Controls/Components/Sidebar/SidebarTree.axaml.cs:1815', 'Ход импорта; отмена включена через EnableCancel', COMPACT, 149),
  item('database-create', 'Создать базу данных', 'CreateDatabaseDialog', 'Views/Settings/SettingsView.axaml.cs:1224', 'Создание файловой базы SQLite', BASE, 204),
  item('postgres-connect', 'Подключение к PostgreSQL', 'PgConnectDialog', 'Views/Settings/SettingsView.axaml.cs:1277', 'Подключение существующей базы PostgreSQL', BASE, 509),
  item('postgres-details', 'Данные подключения', 'PgDetailsDialog', 'Controls/Dialogs/DbSettingsDialog.axaml.cs:74', 'Сведения о серверной базе; пароль не показывается', BASE, 243),
  item('postgres-create', 'Создание базы на сервере PostgreSQL', 'PgCreateDatabaseDialog', 'Views/Settings/SettingsView.axaml.cs:1305', 'Создание базы и роли-владельца на сервере', BASE, 655),
  item('postgres-help', 'Сервер PostgreSQL', 'PgServerHelpDialog', 'Controls/Dialogs/PgConnectDialog.axaml.cs:33', 'Помощник установки для Windows; пример сервера без локальной установки', BASE),
  item('notification-record', 'Напоминание', 'NotificationRecordDialog', 'Views/MainWindow.axaml.cs:1006', 'Открытие события по нажатию на уведомление', COMPACT, 185),
  item('relation-integrity', 'Целостность связей', 'RelationIntegrityDialog', 'Controls/Dialogs/RelationIntegrityDialog.Run.cs:26', 'Проверка временной демонстрационной базы без замечаний', metric('DialogWidthData', 900), 700),
  item('import-standard', 'Импорт/Экспорт', 'ImportExportDialog', 'Controls/Components/Sidebar/SidebarTree.axaml.cs:1770', 'Импорт в новые коллекции; стандартный или ручной режим', BASE, 558),
  item('export-standard', 'Импорт/Экспорт', 'ImportExportDialog', 'Controls/Components/Sidebar/SidebarTree.axaml.cs:1770', 'Экспорт выбранных коллекций; стандартный или ручной режим', BASE, 560),
  item('database-settings', 'Настройки базы данных (SQLite)', 'DbSettingsDialog', 'Views/Settings/SettingsView.axaml.cs:1348', 'Настройки подключенной основной файловой базы', BASE, 346),
  item('display-properties', 'Отображение свойств', 'DisplayDialog', 'Views/ConstructorDb/ConstructorControllerView.axaml.cs:804', 'Порядок, видимость и уровни столбцов', metric('DialogWidthWide', 800), 800),
  item('display-records', 'Отображение записей', 'RecordDisplayDialog', 'Views/ConstructorDb/ConstructorControllerView.axaml.cs:841', 'Порядок, видимость и уровни записей', metric('DialogWidthWide', 800), 800),
  { id: 'pdf-watermark', title: 'Водяной знак на PDF', source: 'Extensions/PdfWatermark/PdfWatermarkWindow.axaml', caller: 'Extensions/PdfWatermark/PdfWatermarkExtension.cs:216', context: 'Запуск расширения через ExtensionsView.OnRunClick; немодальное окно', width: 760, referenceHeight: 900, className: 'PdfWatermarkWindow' },
];

const esc = value => String(value ?? '').replace(/[&<>"']/g, ch => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[ch]));
const demo = {
  database: 'Демонстрационная база',
  databases: ['Демонстрационная база'],
  locations: ['Корневой уровень', 'Рабочий проект'],
  collections: ['Рабочие материалы', 'Справочник материалов'],
  user: 'Иванов Алексей Сергеевич',
  statuses: ['Запланировано', 'В работе', 'Выполнено'],
};
const controlId = (id, name) => `dialog-${id}-${name}`;
const label = (id, name, text) => `<label class="sb-label" for="${controlId(id, name)}">${esc(text)}</label>`;
const text = (id, name, value = '', placeholder = '', attrs = '') => `<input class="sb-input" id="${controlId(id, name)}" name="${name}" data-control="${name}" value="${esc(value)}" placeholder="${esc(placeholder)}" ${attrs}>`;
const field = (id, name, title, value = '', placeholder = '', attrs = '') => `<div class="sb-field">${label(id, name, title)}${text(id, name, value, placeholder, attrs)}</div>`;
const options = (items, value) => items.map(entry => { const option = typeof entry === 'string' ? { value: entry, label: entry } : entry; return `<option value="${esc(option.value)}"${String(option.value) === String(value) ? ' selected' : ''}>${esc(option.label)}</option>`; }).join('');
const pick = (id, name, items, value, attrs = '') => `<span class="sb-select"> <select id="${controlId(id, name)}" name="${name}" data-control="${name}" ${attrs}>${options(items, value)}</select>${comboGlyph()}</span>`;
const select = (id, name, title, items, value, attrs = '') => `<div class="sb-field">${label(id, name, title)}${pick(id, name, items, value, attrs)}</div>`;
const check = (name, title, checked = false, attrs = '') => `<label class="sb-check"><input type="checkbox" name="${name}" data-control="${name}"${checked ? ' checked' : ''} ${attrs}><span>${esc(title)}</span></label>`;
const button = (name, title, attrs = '') => `<button type="button" class="sb-button" data-action="${name}" ${attrs}>${esc(title)}</button>`;
const error = () => '<div class="sb-notice" data-error role="alert" hidden></div>';
const alertIcon = () => `<span class="sb-notice-symbol">${icon('IconAlertMark', 16)}</span>`;
const notice = text => `<div class="sb-notice">${alertIcon()}<span>${esc(text)}</span></div>`;
const actions = (confirm = 'Сохранить', { left = '', cancel = 'Отмена', record = false, disabled = false } = {}) => `<div class="sb-actions${record ? ' sb-actions--record' : ''}">${left ? `<div class="sb-actions__left">${left}</div>` : ''}${cancel ? button('cancel', cancel) : ''}<button type="submit" class="sb-button" data-action="submit"${disabled ? ' disabled' : ''}>${esc(confirm)}</button></div>`;
const multiline = (id, name, title, value = '', placeholder = '', description = false) => `<div class="sb-field${description ? ' sb-field--description' : ''}">${label(id, name, title)}<textarea class="sb-input${description ? ' sb-input--description' : ' sb-input--growing'}" rows="1" id="${controlId(id, name)}" name="${name}" data-control="${name}" placeholder="${esc(placeholder)}">${esc(value)}</textarea></div>`;
const dateControl = (id, name, value, clock = false) => `<span class="sb-date-control">${text(id, name, value, clock ? '' : 'дд.мм.гггг', `inputmode="numeric" data-date-kind="${clock ? 'time' : 'date'}"`)}<button type="button" class="sb-date-arrow" data-action="date-popup" data-for="${name}" aria-label="${clock ? 'Выбрать время' : 'Выбрать дату'}">${icon(clock ? 'IconClock' : 'IconCalendarDate', 16)}</button></span>`;
const dateRow = (id, prefix, title, time) => `<div class="sb-field" data-date-section><span class="sb-label" data-date-label>${esc(title)}</span><div class="sb-date-row">${dateControl(id, `${prefix}DateField`, '03.12.2026')}${dateControl(id, `${prefix}TimeField`, time, true)}</div></div>`;

function namedLocation(id) {
  const create = id === 'create-item';
  const group = id === 'group-edit';
  return `${create ? select(id, 'TypeCombo', 'Тип', ['Коллекция', 'Группа'], 'Коллекция') : ''}${field(id, 'NameBox', 'Название', create ? '' : group ? 'Рабочий проект' : 'Рабочие материалы', 'Введите название')}${select(id, 'DbCombo', 'База данных', demo.databases, demo.database)}${select(id, 'LocationCombo', 'Расположение', demo.locations, group || create ? 'Корневой уровень' : 'Рабочий проект')}${error()}${actions(create ? 'Создать' : 'Сохранить')}`;
}

function calendarTask(id) {
  const task = id.startsWith('task-');
  const edit = id === 'task-edit' || id === 'calendar-record-edit';
  return `${multiline(id, 'TitleBox', 'Название', edit ? 'План первого этапа' : '', 'Без названия')}${task ? `${select(id, 'StatusCombo', 'Статус', demo.statuses, 'Запланировано')}${select(id, 'ExecutorCombo', 'Исполнитель', [demo.user], demo.user)}${select(id, 'AssignerCombo', 'Назначил', [demo.user], demo.user)}` : ''}<div class="sb-check-row">${task ? check('NoDateCheck', 'Без даты') : ''}${check('AllDayCheck', 'Весь день')}</div>${dateRow(id, 'Start', 'Начало', '09:00')}${dateRow(id, 'End', 'Конец', '10:00')}<div class="${task ? 'sb-task-collection' : ''}">${select(id, 'CollectionCombo', 'Коллекция', demo.collections, 'Рабочие материалы')}</div>${task ? `<p class="sb-small sb-collection-lock" data-collection-lock hidden>Задачу без срока перенести в другую коллекцию нельзя — она останется в текущей. Укажите срок, чтобы сменить коллекцию.</p>` : select(id, 'EventDateCombo', 'Дата записи', ['Дата'], 'Дата')}${multiline(id, 'DescBox', 'Описание', edit ? 'Подготовить исходные данные и согласовать состав работ.' : '', 'Добавить описание в Markdown (необязательно)', true)}${error()}${actions('Сохранить', { record: true, left: edit ? button('delete', 'Удалить') : '' })}`;
}

function password(id) {
  const set = id === 'password-set';
  const message = 'Пока выбран вход по паролю, он пускает в базу любого, кто его знает, — в том числе того, кому вы отозвали допуск.\nЧтобы так не было: выберите способ входа «Подтверждение администратора» или смените пароль сразу после отзыва.';
  return `${set ? notice(message) : `<p class="sb-paragraph sb-muted">База данных «${demo.database}» доступна после подтверждения администратором или по паролю. Введите пароль, чтобы открыть ее сейчас.</p>`}${field(id, 'PasswordBox', 'Пароль', '', 'Введите пароль', 'type="password" autocomplete="new-password"')}${set ? field(id, 'RepeatBox', 'Повторите пароль', '', 'Введите пароль еще раз', 'type="password" autocomplete="new-password"') : ''}${error()}${actions(set ? 'Сохранить' : 'Открыть')}`;
}

function postgresConnect(id) {
  return `${button('server-help', 'Нет сервера? Установка…', 'data-dialog="postgres-help"')}<div class="sb-field">${label(id, 'HostBox', 'Сервер и порт')}<div class="sb-server-row">${text(id, 'HostBox', '', 'localhost')}${text(id, 'PortBox', '5432', '', 'inputmode="numeric"')}</div></div>${field(id, 'DatabaseBox', 'База данных', '', 'Имя базы на сервере')}${field(id, 'UserBox', 'Пользователь', '', 'postgres')}${field(id, 'PasswordBox', 'Пароль', '', '', 'type="password" autocomplete="off"')}${select(id, 'SslCombo', 'Шифрование (SSL)', ['Отключено', 'Если доступно', 'Обязательно'], 'Если доступно')}${field(id, 'NameBox', 'Название в списке', '', 'По умолчанию — имя базы')}${error()}<p class="sb-small" data-status hidden></p>${actions('Подключить', { left: button('connection-test', 'Проверить соединение', 'style="width:170px"') })}`;
}

function postgresCreate(id) {
  return `${button('server-help', 'Нет сервера? Установка…', 'data-dialog="postgres-help"')}<div class="sb-field">${label(id, 'HostBox', 'Сервер и порт')}<div class="sb-server-row">${text(id, 'HostBox', '', 'localhost')}${text(id, 'PortBox', '5432', '', 'inputmode="numeric"')}</div></div>${field(id, 'AdminBox', 'Администратор сервера', '', 'postgres')}${field(id, 'AdminPasswordBox', 'Пароль администратора', '', '', 'type="password" autocomplete="off"')}${select(id, 'SslCombo', 'Шифрование (SSL)', ['Отключено', 'Если доступно', 'Обязательно'], 'Если доступно')}<div class="sb-server-new-db">${field(id, 'DbNameBox', 'Имя новой базы данных', '', 'например projects')}</div>${field(id, 'RoleBox', 'Роль-владелец (логин для подключения)', '', 'по умолчанию — имя базы')}<div class="sb-field">${label(id, 'RolePasswordBox', 'Пароль роли (по нему подключаются к базе)')}<div class="sb-browse-row">${text(id, 'RolePasswordBox', 'DemoF7kP3mR8vB2s', '', 'autocomplete="off" data-secret="true"')}${button('generate-password', 'Сгенерировать', 'style="width:auto;min-width:110px;padding:0 16px"')}</div></div>${field(id, 'NameBox', 'Название в списке', '', 'По умолчанию — имя базы')}${error()}<p class="sb-small" data-status hidden></p>${actions('Создать', { left: button('connection-test', 'Проверить соединение', 'style="width:170px"') })}`;
}
function postgresHelp(id) {
  const guide = '1. Нажмите «Скачать PostgreSQL» и запустите установщик (или в PowerShell: winget install PostgreSQL.PostgreSQL.16).\n2. Установщик запросит права администратора (окно UAC) — сервер ставится как служба Windows. Самой программе права администратора не нужны.\n3. Во время установки задайте пароль пользователя postgres — он понадобится при создании базы.\n4. Готово: служба postgresql-x64-16 работает и стартует вместе с Windows.';
  return `<div class="sb-field">${label(id, 'HostBox', 'Сервер и порт')}<div class="sb-server-row">${text(id, 'HostBox', 'localhost')}${text(id, 'PortBox', '5432', '', 'inputmode="numeric"')}</div></div><p class="sb-paragraph sb-muted" data-status>Сервер не найден — установите его по инструкции ниже.</p><p class="sb-paragraph sb-small sb-muted">Проверка — по сетевому порту: сервер на другом порту или в docker-контейнере может показаться не найденным.</p><p class="sb-label">Как установить (Windows)</p><div class="sb-server-guide">${esc(guide)}</div><p class="sb-paragraph sb-small sb-muted">Настройка доступа по сети и раздача подключений коллегам описаны в руководстве: Настройки → Руководство → «Сервер PostgreSQL».</p><div class="sb-actions"><div class="sb-actions__left">${button('download-postgres', 'Скачать PostgreSQL', 'style="width:auto;min-width:110px;padding:0 16px"')}</div>${button('server-check', 'Проверить')}${button('cancel', 'Закрыть')}</div>`;
}
function relationIntegrity(id) {
  return `<div class="sb-integrity-header"><p class="sb-integrity-title">${demo.database}</p><p class="sb-muted">Проверка не меняет данные. Исправить можно только подтвержденные ошибки после предварительного просмотра и создания резервной копии.</p><p>Проверено связей: 0; свойств: 0.<br>Подтвержденные ошибки: 0; не удалось проверить: 0; информационные замечания: 0.<br>Замечаний не найдено.</p><p class="sb-muted">Недоступные цели требуют повторной проверки. Информационные замечания не означают повреждение данных.</p></div><div class="sb-integrity-results"><div class="sb-integrity-search">${text(id, 'SearchBox', '', 'Поиск в отчете…')}${pick(id, 'CategoryCombo', ['Все замечания (0)'], 'Все замечания (0)')}</div><div class="sb-integrity-list" role="listbox" aria-label="Замечания"></div></div><div class="sb-actions"><div class="sb-actions__left">${button('relation-scan', 'Проверить')}</div>${button('relation-repair', 'Исправить выбранное', 'disabled style="width:auto;min-width:110px;padding:0 16px"')}${button('cancel', 'Закрыть')}</div>`;
}

const importHelp = {
  other: 'Поддерживаются файлы Excel (.xlsx, .xlsm, .xlsb, .xls), CSV и JSON. Укажите файл, чтобы увидеть правила импорта для его формата.',
  excel: 'Excel: берется первый лист. Первая строка — заголовки (имена свойств). Столбец 1 → название записи, остальные столбцы → текстовые свойства. Данные — со второй строки. Скрытые строки, столбцы и листы тоже импортируются. Колонка «Описание» создается пустой в конце.',
  csv: 'CSV: разделитель (запятая, точка с запятой, табуляция) и кодировка (UTF-8 / Windows-1251) определяются автоматически. Первая строка — заголовки, столбец 1 → название записи, данные — со второй строки. Все значения сохраняются как текст.',
  json: 'JSON: поддерживаются массив объектов [{…}] и NDJSON (объект в строке). Ключи объектов → свойства. Название записи — ключ «Название», name или title, иначе первый ключ первого объекта. Вложенные объекты и массивы сохраняются текстом JSON.',
};
const exportHelp = [
  'Excel: каждая коллекция — свой файл, лист назван по коллекции. Выгружаются видимые столбцы в порядке таблицы; числа и даты — настоящими ячейками, чекбоксы — ИСТИНА/ЛОЖЬ. Коллекции длиннее 1 048 576 строк продолжаются на листах «Имя 2», «Имя 3»… Занятые имена файлов получают суффикс «(2)».',
  'CSV: разделитель «;», кодировка UTF-8 с BOM — Excel открывает кириллицу корректно. Каждая коллекция — свой файл; выгружаются видимые столбцы в порядке таблицы, даты — как дд.мм.гггг, отмеченные чекбоксы — 1. Занятые имена файлов получают суффикс «(2)».',
  'JSON: массив объектов, ключи — названия столбцов. Числа и чекбоксы — настоящими типами, даты — в формате хранения (ISO). Каждая коллекция — свой файл; выгружаются видимые столбцы. Занятые имена файлов получают суффикс «(2)».',
];
const browseField = (id, name, title, placeholder, action, value = '') => `<div class="sb-field">${label(id, name, title)}<div class="sb-browse-row">${text(id, name, value, placeholder)}${button(action, 'Обзор…', 'style="width:100px;height:34px"')}</div></div>`;
const twinFields = (...children) => `<div class="sb-twin-fields">${children.join('')}</div>`;
const switchRow = (name, title, checked = false, attrs = '') => `<label class="sb-switch-row"><input type="checkbox" role="switch" data-control="${name}" name="${name}"${checked ? ' checked' : ''} ${attrs}><span class="sb-switch-track"></span><span>${esc(title)}</span></label>`;
const fieldTypes = [
  ['text', 'Текст', 'IconFieldText'], ['number', 'Число', 'IconFieldNumber'], ['date', 'Дата', 'IconCalendarDate'], ['checkbox', 'Чекбокс', 'IconFieldCheckbox'],
  ['select', 'Список', 'IconFieldSelect'], ['status', 'Статус', 'IconFieldStatus'], ['multiselect', 'Мультисписок', 'IconFieldMultiSelect'],
  ['url', 'Ссылка', 'IconFieldUrl'], ['file', 'Файл', 'IconFieldFile'], ['relation', 'Связь', 'IconFieldRelation'], ['user', 'Пользователь', 'IconUser'],
  ['created_at', 'Дата создания', 'IconCalendarDate'], ['updated_at', 'Дата изменения', 'IconCalendarDate'], ['created_by', 'Создание пользователем', 'IconUser'], ['updated_by', 'Изменение пользователем', 'IconUser'], ['date_period', 'Дата период времени', 'IconClock'],
];
const separators = ['Через запятую', 'Через точку', 'Через пробел', 'Через точку с запятой', 'С новой строки', 'Через запятую без пробела', 'Через точку без пробела'];
function propertySection(id, type) {
  if (type === 'number') return `<div class="sb-property-section">${select(id, 'NumberFormatCombo', 'Формат числа', ['Обычное число', 'Число с разрядами', 'Деньги', 'Проценты'], 'Обычное число')}${select(id, 'DecimalSeparatorCombo', 'Десятичный разделитель', ['Запятая', 'Точка'], 'Запятая')}<div data-number-options hidden>${select(id, 'DecimalsCombo', 'Знаков после запятой', ['Авто', '0', '1', '2', '3', '4'], 'Авто')}${switchRow('ThousandsToggle', 'Разделять разряды')}<div data-currency hidden><div class="sb-label">Валюта</div><div class="sb-currency">${text(id, 'CurrencyBox', '₽', '₽', 'maxlength="3"')}${pick(id, 'SymbolPosCombo', ['Символ после числа', 'Символ перед числом'], 'Символ после числа')}</div></div></div></div>`;
  if (type === 'date') return `<div class="sb-property-section">${switchRow('CalDateToggle', 'Отображать в календаре')}</div>`;
  if (type === 'user') return `<div class="sb-property-section">${switchRow('TaskToggle', 'Добавить в раздел задач', false, 'disabled')}<p class="sb-small sb-muted">Исполнитель уже назначен — свойство «Исполнитель». Исполнитель может быть только один: снимите переключатель с него, чтобы назначить это свойство.</p></div>`;
  if (['select', 'status', 'multiselect'].includes(type)) return `<div class="sb-property-section"><span class="sb-label">Пункты списка</span><div class="sb-property-options">${text(id, 'OptionsSearch', '', 'Поиск пунктов...')}<div class="sb-property-options-list" data-options-list>${(type === 'status' ? demo.statuses : []).map((name, index) => optionRow(id, index, name)).join('')}</div>${button('option-add', '+ Добавить пункт')}</div>${type === 'multiselect' ? select(id, 'SeparatorCombo', 'Формат записи значений', separators, separators[0]) : ''}</div>`;
  if (type === 'file') return `<div class="sb-property-section">${switchRow('FileAutoToggle', 'Автоподстановка файлов')}<div class="sb-property-section" data-file-options hidden><p class="sb-muted">Файл подбирается автоматически из папки по имени «значение столбца.формат». Столбец становится только для чтения.</p>${select(id, 'FileSourceCombo', 'Столбец-источник', ['Выбрать…', 'Название', 'Обозначение', 'Описание'], 'Выбрать…')}<div class="sb-field">${label(id, 'FileFolderText', 'Папка с файлами')}<div class="sb-browse-row">${text(id, 'FileFolderText', '', 'Папка не выбрана', 'readonly')}${button('file-property-folder', 'Выбрать…')}</div></div>${check('FileRecursiveCheck', 'Искать во вложенных папках', true)}${check('FilePartialMatchCheck', 'Частичное совпадение имени')}${select(id, 'FileFormatCombo', 'Формат файла', ['pdf', 'doc', 'docx', 'xls', 'xlsx', 'xlsm', 'csv', 'txt', 'rtf', 'ppt', 'pptx', 'png', 'jpg', 'jpeg', 'gif', 'svg', 'heic', 'zip', 'rar', '7z', 'json', 'Свой формат…'], 'pdf')}<div data-file-custom hidden>${text(id, 'FileFormatCustom', '', 'например: dwg')}</div></div></div>`;
  if (type === 'relation') return `<div class="sb-property-section sb-relation-settings"><span class="sb-label">Связь</span><p class="sb-muted">Выбирайте записи по нужному свойству или связывайте их автоматически по совпадению столбцов. Нажатие на связанную запись открывает ее.</p>${select(id, 'RelationDbCombo', 'Целевая база', demo.databases, demo.database)}${select(id, 'RelationTargetCombo', 'Целевая коллекция', demo.collections, 'Рабочие материалы')}<div class="sb-field">${label(id, 'RelationDisplayCombo', 'Показывать свойства')}${pick(id, 'RelationDisplayCombo', ['Название', 'Обозначение', 'Категория'], 'Название')}<div data-display-extra></div>${button('relation-display-add', '+ Еще свойство')}</div><div class="sb-field">${label(id, 'RelationSearchCombo', 'Искать по свойствам')}${pick(id, 'RelationSearchCombo', ['Название', 'Обозначение', 'Категория'], 'Название')}<div data-search-extra></div>${button('relation-search-add', '+ Еще свойство')}</div><div class="sb-field"><span class="sb-label">Условие выбора записей</span><p class="sb-muted">Связать можно только записи, которые подходят под все условия: при выборе, вставке, импорте и автоподборе. Уже выбранные связи не снимаются — несоответствия покажет «Проверить связи».</p><p class="sb-muted" data-condition-empty>Условий нет — можно выбрать любую запись коллекции.</p><div data-condition-list></div>${button('relation-condition-add', '+ Добавить условие')}</div>${select(id, 'RelationModeCombo', 'Режим связи', ['Ручной выбор', 'Автоматически по совпадению свойств'], 'Ручной выбор')}<div class="sb-property-section" data-relation-auto hidden>${twinFields(select(id, 'RelationAutoSourceCombo', 'Свойство этой коллекции', ['Название', 'Обозначение'], 'Название'), select(id, 'RelationAutoTargetCombo', 'Свойство целевой коллекции', ['Название', 'Обозначение'], 'Название'))}<div data-auto-extra></div>${button('relation-auto-add', '+ Еще пара')}${check('RelationAutoFoldCheck', 'Не различать регистр и пробелы по краям', true)}<p class="sb-muted">Запись связывается, если совпали все пары. Пустое значение в первой паре не связывается, в остальных совпадает только с пустым. Перед сохранением будет показан результат подбора.</p></div>${select(id, 'RelationCardinalityCombo', 'Количество связей', ['Несколько', 'Одну'], 'Одну')}${select(id, 'RelationSeparatorCombo', 'Формат записи значений', separators, separators[0])}${select(id, 'RelationDeleteCombo', 'При удалении связанной записи', ['Снять связь', 'Запретить удаление'], 'Снять связь')}<p class="sb-muted">«Запретить удаление» не даст удалить запись, на которую ссылается это свойство, или перенести ее в другую коллекцию или базу: сначала уберите ссылку.</p><div class="sb-field"><span class="sb-label">Данные из связанных записей</span><p class="sb-muted">Каждая строка — отдельный столбец только для чтения: значение свойства связанной записи или итог по ним. Столбец обновляется сам и удаляется вместе со связью.</p><div data-relation-data></div>${button('relation-data-add', '+ Добавить столбец')}</div></div>`;
  if (type === 'date_period') return `<div class="sb-property-section">${select(id, 'DatePeriodStartCombo', 'Даты для расчета', ['Дата'], 'Дата')}<p class="sb-small sb-muted">Период считается между началом и концом диапазона выбранного свойства. Одна дата дает 0 мин.</p><span class="sb-label">Дни недели</span><div class="sb-weekday-checks">${['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'].map((day, index) => check(`weekday-${index}`, day, true)).join('')}</div><span class="sb-label">Учитывать время в течение дня</span><div class="sb-day-period">${text(id, 'DatePeriodDayStart', '00:00', 'чч:мм')}<span>—</span>${text(id, 'DatePeriodDayEnd', '24:00', 'чч:мм')}</div><p class="sb-small sb-muted">Например, 09:00–18:00. Для всего дня: 00:00–24:00.</p>${switchRow('DatePeriodAutomaticToggle', 'Автоматический расчет', true)}<p class="sb-small sb-muted" data-date-period-hint>Значение пересчитывается при изменении диапазона дат или настроек свойства.</p></div>`;
  return '';
}
function optionRow(id, index, name = '') {
  return `<div class="sb-option-row"><input class="sb-input" data-option-value aria-label="Пункт списка" value="${esc(name)}" placeholder="Название пункта"><button type="button" data-action="option-remove" aria-label="Удалить пункт">${icon('IconClose', 14)}</button></div>`;
}
function propertyNew(id) {
  return `<div class="sb-property-scroll">${field(id, 'NameBox', 'Название', '', 'Введите название')}<div class="sb-field sb-type-field">${label(id, 'TypeCombo', 'Тип')}<span class="sb-type-icon" data-type-icon>${icon('IconFieldText', 18)}</span>${pick(id, 'TypeCombo', fieldTypes.map(([value, label]) => ({ value, label })), 'text')}</div><div data-property-options></div>${error()}</div>${actions('Сохранить')}`;
}
function importExport(id) {
  const exporting = id === 'export-standard';
  return `<div class="sb-import-columns"><div class="sb-import-main"><p class="sb-import-header" data-import-header hidden>Основные параметры</p>${select(id, 'ModeCombo', 'Режим', ['Импорт', 'Экспорт'], exporting ? 'Экспорт' : 'Импорт')}<section data-import-fields${exporting ? ' hidden' : ''}>${browseField(id, 'PathBox', 'Файл', 'Путь к файлу (Excel, CSV, JSON)', 'import-browse')}<div class="sb-import-folder">${check('FolderCheck', 'Все файлы из папки (включая подпапки)')}</div>${field(id, 'NameBox', 'Название коллекции', '', 'Введите название')}${select(id, 'DbCombo', 'База данных', demo.databases, demo.database)}${select(id, 'LocationCombo', 'Расположение', demo.locations, 'Корневой уровень')}${select(id, 'TypeCombo', 'Тип импорта', ['Стандартный', 'Ручной (только Excel)'], 'Стандартный')}<p class="sb-small sb-muted sb-import-help" data-import-help>${esc(importHelp.other)}</p></section><section data-export-fields${exporting ? '' : ' hidden'}>${browseField(id, 'ExportFolderBox', 'Выгрузить в папку', 'Путь к папке', 'export-browse')}${field(id, 'ExportNameBox', 'Название файла', '', 'Названия — из имен коллекций', 'disabled')}${select(id, 'FormatCombo', 'Формат файла', ['.xlsx — книга Excel', '.xlsm — книга Excel с поддержкой макросов', '.csv — текст с разделителями', '.json — массив объектов'], '.xlsx — книга Excel')}<div class="sb-field">${label(id, 'CollectionPickerBtn', 'Коллекция')}<button type="button" class="sb-picker-button" id="${controlId(id, 'CollectionPickerBtn')}" data-action="collection-picker"><span data-collection-picker-text>Выберите коллекции</span>${comboGlyph()}</button></div>${select(id, 'ExportTypeCombo', 'Тип экспорта', ['Стандартный', 'Ручная выгрузка Excel'], 'Стандартный')}<p class="sb-small sb-muted sb-import-help" data-export-help>${esc(exportHelp[0])}</p></section></div><section class="sb-import-manual" data-import-manual hidden><p class="sb-import-header">Параметры ручного импорта</p>${field(id, 'SheetBox', 'Лист', '', 'Название листа (пусто — первый)')}${twinFields(field(id, 'HeaderRowBox', 'Строка заголовков', '', 'Например, 1'), field(id, 'DataRowBox', 'Строка данных', '', 'Например, 2'))}${field(id, 'TitleColBox', 'Столбец названия', '', 'Число или буква, например 1 или A')}<hr class="sb-separator">${twinFields(field(id, 'ExcludeColsBox', 'Исключить столбцы', '', 'C, F или 3, 6'), field(id, 'ExcludeRowsBox', 'Исключить строки', '', '3, 5-8'))}${field(id, 'ExcludeSheetsBox', 'Исключить листы', '', 'Итоги, Служебный')}<div class="sb-check-stack">${check('MergeSheetsCheck', 'Все листы в одну коллекцию')}${check('SplitSheetsCheck', 'Все листы в разные коллекции')}</div></section><section class="sb-import-manual" data-export-manual hidden><p class="sb-import-header">Параметры ручной выгрузки</p>${field(id, 'ExportSheetBox', 'Лист', '', 'Доступно при одной коллекции', 'disabled')}${field(id, 'ExportExcludeColsBox', 'Исключить столбцы', '', 'Цена, Комментарий')}<hr class="sb-separator"><div class="sb-check-stack">${check('NoHeaderCheck', 'Без строки заголовков')}${check('IncludeHiddenCheck', 'Включать скрытые записи и столбцы')}${check('SingleFileCheck', 'Все коллекции в один файл (лист на коллекцию)')}</div></section></div><div class="sb-import-footer">${error()}${actions(exporting ? 'Экспортировать' : 'Импортировать')}</div>`;
}

function display(id) {
  const records = id === 'display-records';
  const names = records ? ['План первого этапа', 'Согласование исходных данных', 'Комплект рабочих материалов', 'Проверка спецификации', 'Подготовка к совещанию', 'Выпуск комплекта', 'Отчет по этапу'] : ['Название', 'Обозначение', 'Статус', 'Количество', 'Дата', 'Файлы', 'Исполнитель', 'Назначил', 'Описание'];
  return `<div class="sb-display-main"><div class="sb-display-search">${text(id, 'SearchBox', '', records ? 'Поиск записей...' : 'Поиск свойств...')}${button('move-up', '', `aria-label="Вверх"`)}${button('move-down', '', `aria-label="Вниз"`)}</div><div class="sb-display-list" role="listbox" aria-label="${records ? 'Записи' : 'Свойства'}">${names.map((name, index) => `<div class="sb-display-row" tabindex="0" role="option" aria-selected="false" data-display-row data-row-name="${esc(name)}"><span class="sb-muted" data-row-number>${index + 1}</span>${check(`visible-${index}`, '', true)}<button type="button" class="sb-level-button" data-action="row-level" aria-label="Уровень ${esc(name)}">1</button><span>${esc(name)}</span></div>`).join('')}</div>${actions('Сохранить')}</div><aside class="sb-display-levels"><div data-levels><button type="button" class="sb-level-button" data-action="level-reset">0</button><button type="button" class="sb-level-button" data-action="level-set" data-level="1">1</button></div><div class="sb-level-actions"><button type="button" class="sb-level-button" data-action="level-add" aria-label="Добавить уровень">${icon('IconPlus', 16)}</button><button type="button" class="sb-level-button" data-action="level-remove" aria-label="Убрать уровень">${icon('IconMinus', 16)}</button></div></aside>`;
}

function watermark(id) {
  const wf = (name, title, value = '', placeholder = '') => field(id, name, title, value, placeholder);
  return `<div class="sb-watermark-scroll"><div class="sb-watermark-form"><div class="sb-watermark-columns">${select(id, 'ModeCombo', 'Режим надписи', ['Свободный текст', 'С записью в таблицу'], 'Свободный текст')}${select(id, 'PlacementCombo', 'Размещение', ['По центру', 'Блоками по всей странице'], 'Блоками по всей странице')}</div><section class="sb-watermark-section"><span class="sb-label">1. PDF-файл или папка с документами</span><div class="sb-watermark-source">${text(id, 'SourceBox', '', 'Выберите файл или папку с документами…')}${button('pdf-file', 'Файл…')}${button('pdf-folder', 'Папка…')}</div><p class="sb-muted">Для смены надписи выбирайте исходный PDF без водяного знака.</p></section>${check('RecursiveCheck', 'Рекурсивный поиск (включая все подпапки)', false, 'disabled')}<section class="sb-watermark-section"><span class="sb-label">2. Папка для сохранения результата</span><div class="sb-watermark-output">${text(id, 'OutputBox', '', 'Папка не выбрана')}${button('pdf-output', 'Обзор…')}</div></section><section class="sb-watermark-section" data-pdf-free>${label(id, 'FreeTextBox', '3. Свободный текст')}<textarea class="sb-input" id="${controlId(id, 'FreeTextBox')}" name="FreeTextBox" data-control="FreeTextBox" maxlength="4000" placeholder="Введите текст водяного знака"></textarea><p class="sb-muted">Текст используется только в PDF и не сохраняется в таблицу или настройки.</p></section><section class="sb-watermark-journal" data-pdf-journal hidden><div class="sb-watermark-issued">${wf('HolderBox', '3. Выдан', '', 'Иванов Иван Иванович')}<div class="sb-field">${label(id, 'DateBox', 'Дата выдачи')}${dateControl(id, 'DateBox', '03.12.2026')}</div></div>${wf('WarningBox', '4. Текст предупреждения на знаке', 'Передача третьим лицам запрещена', 'Передача третьим лицам запрещена')}<div class="sb-watermark-columns">${select(id, 'DbCombo', '5. База данных', demo.databases, demo.database, 'disabled')}${select(id, 'CollectionCombo', 'Коллекция журнала выдачи', ['Журнал выдачи'], 'Журнал выдачи')}</div></section><div class="sb-watermark-appearance">${label(id, 'TransparencyBox', 'Прозрачность, %')}${text(id, 'TransparencyBox', '76.5', '', 'inputmode="decimal"')}${label(id, 'AngleBox', 'Наклон, °')}${text(id, 'AngleBox', '35', '', 'inputmode="decimal"')}</div><section class="sb-watermark-section"><span class="sb-label">Границы блока и отступы, мм</span><div class="sb-watermark-size">${wf('BlockWidthBox', 'Ширина блока', '130')}${wf('BlockHeightBox', 'Высота блока', '115')}${wf('PageMarginBox', 'Отступ от краев', '0')}</div><div class="sb-watermark-columns" data-pdf-gaps>${wf('GapXBox', 'Промежуток между столбцами', '6')}${wf('GapYBox', 'Промежуток между рядами', '7')}</div><p class="sb-muted">Положительный наклон поднимает надпись слева направо. При повторении крайние блоки обрезаются границами листа. Размеры задаются до поворота.</p></section><p class="sb-muted">Знак впечатывается в изображение страницы. В результате нет выделения и поиска текста; электронная подпись теряет действительность.</p></div></div><div class="sb-watermark-run"><div class="sb-watermark-status" data-pdf-status>Выберите PDF-файл или папку с документами</div><div class="sb-progress"><div class="sb-progress-row"><progress max="1" value="0"></progress><span>0%</span></div></div><div class="sb-watermark-columns"><button type="submit" class="sb-button" data-action="submit" disabled>Запустить</button>${button('pdf-stop', 'Остановить', 'disabled')}</div></div><label class="sb-watermark-log-label" for="${controlId(id, 'LogBox')}">Журнал:</label><textarea class="sb-input sb-watermark-log" id="${controlId(id, 'LogBox')}" data-control="LogBox" readonly></textarea>`;
}

function contents(id) {
  if (['create-item', 'collection-edit', 'group-edit'].includes(id)) return namedLocation(id);
  if (id === 'collection-location' || id === 'record-location') return `${select(id, 'DbCombo', 'База данных', demo.databases, demo.database)}${select(id, id === 'record-location' ? 'CollectionCombo' : 'LocationCombo', id === 'record-location' ? 'Коллекция' : 'Расположение', id === 'record-location' ? demo.collections : demo.locations, id === 'record-location' ? 'Рабочие материалы' : 'Рабочий проект')}${id === 'record-location' ? `<div class="sb-copy-all">${check('CopyAllCheck', 'Перенести все свойства')}</div>` : ''}${actions('Переместить')}`;
  if (id.startsWith('calendar-record') || id.startsWith('task-')) return calendarTask(id);
  if (id === 'property-system-name') return `${field(id, 'NameBox', 'Название', 'Название', 'Введите название')}${select(id, 'TypeCombo', 'Тип', ['Текст'], 'Текст', 'disabled')}${notice('Это базовое свойство записи — на нем держится целостность коллекции. Его нельзя удалить, а тип изменить: доступно только переименование.')}${error()}${actions('Сохранить')}`;
  if (id === 'property-new') return propertyNew(id);
  if (id === 'confirm') return `<p class="sb-confirm-text">Вы удаляете 1 запись. Подтвердить?</p>${actions('Удалить')}`;
  if (id.startsWith('password-')) return password(id);
  if (id === 'shortcut') return `<p class="sb-label">Глобальные: Завершить программу</p><div class="sb-shortcut-capture" tabindex="0" data-shortcut>Нажмите сочетание клавиш</div>${error()}${actions('Сохранить', { disabled: true })}`;
  if (id === 'progress') return `<div class="sb-progress"><strong data-phase>Чтение</strong><p class="sb-muted" data-progress-info>Количество записей: 24</p><div class="sb-progress-row"><progress max="1" value="0.42" aria-label="Импорт данных"></progress><span data-percent>42%</span></div></div><div class="sb-progress-actions">${button('progress-cancel', 'Отмена')}</div>`;
  if (id === 'database-create') return `<div class="sb-field">${label(id, 'NameBox', 'Название')}<div class="sb-name-extension">${text(id, 'NameBox', 'database', 'Введите название')}<span>.db</span></div></div><div class="sb-field">${label(id, 'FolderText', 'Расположение')}<div class="sb-browse-row"><div class="sb-readonly" data-folder>C:\\Users\\User\\Documents</div>${button('folder-pick', 'Обзор…')}</div></div>${error()}${actions('Создать')}`;
  if (id === 'postgres-connect') return postgresConnect(id);
  if (id === 'postgres-create') return postgresCreate(id);
  if (id === 'postgres-help') return postgresHelp(id);
  if (id === 'notification-record') return `<div class="sb-reminder"><h3>Согласование комплекта</h3><div class="sb-reminder-when"><p class="sb-muted">03.12.2026 09:00 - 10:00</p><p class="sb-muted">Рабочие материалы</p></div><p>Проверить состав комплекта.</p><div class="sb-actions">${button('cancel', 'Принято')}</div></div>`;
  if (id === 'relation-integrity') return relationIntegrity(id);
  if (id === 'postgres-details') return `<dl class="sb-connection-details">${[['Сервер', 'localhost'], ['Порт', '5432'], ['База данных', 'smartbase'], ['Пользователь', 'user'], ['Шифрование (SSL)', 'Если доступно']].map(([key, value]) => `<dt>${esc(key)}</dt><dd>${esc(value)}</dd>`).join('')}</dl><p class="sb-paragraph sb-small sb-muted">Пароль не показывается — сообщите его коллеге отдельно. Эти данные вводятся в окне «Подключить сервер PostgreSQL».</p><p class="sb-small" data-status hidden></p><div class="sb-actions">${button('copy-connection', 'Скопировать')}${button('cancel', 'Закрыть')}</div>`;
  if (id === 'import-standard' || id === 'export-standard') return importExport(id);
  if (id === 'display-properties' || id === 'display-records') return display(id);
  if (id === 'database-settings') return `${field(id, 'NameBox', 'Название в списке', demo.database)}${field(id, 'PathText', 'Расположение', 'C:\\Users\\User\\Documents\\database.db', '', 'readonly')}<p class="sb-label sb-database-size-label">Размер файла</p><p class="sb-paragraph">файл 240 КБ · свободно 0 Б (0 %)</p><div class="sb-paragraph">${button('compact', 'Сжать файл')}</div><p class="sb-paragraph sb-small sb-muted">Основная база подключена все время работы программы, поэтому ее файл сжимается при следующем запуске — ход сжатия будет виден на заставке.</p>${error()}${actions('Сохранить')}`;
  if (id === 'pdf-watermark') return watermark(id);
  return '';
}

export function renderDialog(id) {
  const entry = dialogCatalog.find(dialog => dialog.id === id);
  if (!entry) return '';
  return `<form class="sb-dialog sb-dialog--${id}" style="--dialog-width:${entry.width}px" data-dialog-id="${id}" data-source="${esc(entry.source)}" data-caller="${esc(entry.caller)}" data-context="${esc(entry.context)}" aria-label="${esc(entry.title)}" novalidate>${contents(id)}</form>`;
}

const named = (root, name) => root.querySelector(`[data-control="${name}"]`);
function showError(root, text, name) {
  const notice = root.querySelector('[data-error]');
  if (notice) { notice.innerHTML = `${alertIcon()}<span>${esc(text)}</span>`; notice.hidden = false; }
  const control = named(root, name);
  if (control) { control.setAttribute('aria-invalid', 'true'); control.focus(); }
  return false;
}
function clearError(root) {
  const notice = root.querySelector('[data-error]');
  if (notice) notice.hidden = true;
  root.querySelectorAll('[aria-invalid]').forEach(control => control.removeAttribute('aria-invalid'));
}
function value(root, name) { return named(root, name)?.value?.trim() ?? ''; }
function emit(root, type, id, detail = {}) { root.dispatchEvent(new CustomEvent(`dialog:${type}`, { bubbles: true, detail: { id, ...detail } })); }

export function bindDialog(container, id) {
  const root = container.matches?.('.sb-dialog') ? container : container.querySelector('.sb-dialog');
  if (!root || root.dataset.bound === 'true') return () => {};
  root.dataset.bound = 'true';
  const signal = new AbortController();
  const listen = (element, type, callback) => element?.addEventListener(type, callback, { signal: signal.signal });
  const importDialog = id === 'import-standard' || id === 'export-standard';
  const selectedCollections = new Set();
  const propertyDrafts = new Map();
  let activePropertyType = '';
  let maximumLevel = 1;
  let roleEdited = false;
  const updateImport = () => {
    if (!importDialog) return;
    const exporting = value(root, 'ModeCombo') === 'Экспорт';
    const manual = named(root, exporting ? 'ExportTypeCombo' : 'TypeCombo').selectedIndex === 1;
    root.querySelector('[data-import-fields]').hidden = exporting;
    root.querySelector('[data-export-fields]').hidden = !exporting;
    root.querySelector('[data-import-manual]').hidden = !manual || exporting;
    root.querySelector('[data-export-manual]').hidden = !manual || !exporting;
    root.querySelector('[data-import-header]').hidden = !manual;
    root.querySelector('[data-import-help]').hidden = manual;
    root.querySelector('[data-export-help]').hidden = manual;
    root.style.setProperty('--dialog-width', `${manual ? BASE * 2 + 1 : BASE}px`);
    root.querySelector('[data-action="submit"]').textContent = exporting ? 'Экспортировать' : 'Импортировать';
    const folder = named(root, 'FolderCheck').checked;
    named(root, 'PathBox').placeholder = folder ? 'Путь к папке с файлами' : 'Путь к файлу (Excel, CSV, JSON)';
    named(root, 'NameBox').disabled = folder;
    named(root, 'NameBox').placeholder = folder ? 'Названия — из имен файлов' : 'Введите название';
    const extension = value(root, 'PathBox').split('.').at(-1).toLowerCase();
    root.querySelector('[data-import-help]').textContent = importHelp[extension] ?? (/^(xlsx|xlsm|xlsb|xls)$/.test(extension) ? importHelp.excel : importHelp.other);
    const format = named(root, 'FormatCombo').selectedIndex;
    root.querySelector('[data-export-help]').textContent = exportHelp[format <= 1 ? 0 : format === 2 ? 1 : 2];
    const single = selectedCollections.size === 1;
    const singleFile = named(root, 'SingleFileCheck').checked;
    named(root, 'ExportNameBox').disabled = !single && !singleFile;
    named(root, 'ExportNameBox').placeholder = single || singleFile ? singleFile && !single ? 'Введите название (пусто — «Экспорт»)' : 'Введите название (пусто — имя коллекции)' : 'Названия — из имен коллекций';
    named(root, 'ExportSheetBox').disabled = !single;
    named(root, 'ExportSheetBox').placeholder = single ? 'Название листа (пусто — имя коллекции)' : 'Доступно при одной коллекции';
    root.querySelector('[data-collection-picker-text]').textContent = selectedCollections.size === 0 ? 'Выберите коллекции' : single ? [...selectedCollections][0] : selectedCollections.size === demo.collections.length ? 'Все коллекции' : `${selectedCollections.size} коллекции`;
  };
  const updateProperty = () => {
    if (id !== 'property-new') return;
    const type = value(root, 'TypeCombo');
    if (activePropertyType !== type) {
      const host = root.querySelector('[data-property-options]');
      if (!propertyDrafts.has(type)) { const draft = document.createElement('div'); draft.innerHTML = propertySection(id, type); propertyDrafts.set(type, draft); }
      host.replaceChildren(propertyDrafts.get(type)); activePropertyType = type;
      root.querySelector('[data-type-icon]').innerHTML = icon(fieldTypes.find(item => item[0] === type)?.[2] ?? 'IconFieldText', 18);
    }
    const number = root.querySelector('[data-number-options]');
    if (number) { number.hidden = named(root, 'NumberFormatCombo').selectedIndex === 0; root.querySelector('[data-currency]').hidden = value(root, 'NumberFormatCombo') !== 'Деньги'; }
    const file = root.querySelector('[data-file-options]');
    if (file) { file.hidden = !named(root, 'FileAutoToggle').checked; root.querySelector('[data-file-custom]').hidden = value(root, 'FileFormatCombo') !== 'Свой формат…'; }
    const auto = root.querySelector('[data-relation-auto]');
    if (auto) auto.hidden = value(root, 'RelationModeCombo') !== 'Автоматически по совпадению свойств';
    const periodHint = root.querySelector('[data-date-period-hint]');
    if (periodHint) periodHint.textContent = named(root, 'DatePeriodAutomaticToggle').checked
      ? 'Значение пересчитывается при изменении диапазона дат или настроек свойства.'
      : 'Значение фиксируется при создании записи. Для существующих записей используйте «Пересчитать» в меню записи или свойства.';
  };
  const pdfPaths = new Set(['C:\\Демонстрация\\Исходный.pdf', 'C:\\Демонстрация\\PDF', 'C:\\Демонстрация\\Результат']);
  const updatePdf = () => {
    if (id !== 'pdf-watermark') return;
    const journal = value(root, 'ModeCombo') === 'С записью в таблицу';
    const tiled = value(root, 'PlacementCombo') === 'Блоками по всей странице';
    root.querySelector('[data-pdf-free]').hidden = journal;
    root.querySelector('[data-pdf-journal]').hidden = !journal;
    root.querySelector('[data-pdf-gaps]').hidden = !tiled;
    const recursive = named(root, 'RecursiveCheck');
    recursive.disabled = value(root, 'SourceBox') !== 'C:\\Демонстрация\\PDF';
    if (recursive.disabled) recursive.checked = false;
    let status = '';
    if (!value(root, 'SourceBox')) status = 'Выберите PDF-файл или папку с документами';
    else if (!pdfPaths.has(value(root, 'SourceBox'))) status = 'Указанный файл или папка не существует';
    else if (!value(root, 'OutputBox')) status = 'Выберите папку для сохранения результата';
    else if (!pdfPaths.has(value(root, 'OutputBox'))) status = 'Папка для сохранения результата не существует';
    else if (!journal && !value(root, 'FreeTextBox')) status = 'Введите текст водяного знака';
    else if (journal && !value(root, 'HolderBox')) status = 'Заполните, кому выдан документ';
    else if (journal && !value(root, 'DateBox')) status = 'Заполните дату выдачи';
    const readNumber = name => { const raw = value(root, name).replace(',', '.'); return raw ? Number(raw) : NaN; };
    if (!status) {
      for (const [name, label, min, max] of [['BlockWidthBox', 'Ширина блока', 20, 300], ['BlockHeightBox', 'Высота блока', 15, 200], ...(tiled ? [['GapXBox', 'Промежуток между столбцами', 0, 100], ['GapYBox', 'Промежуток между рядами', 0, 100]] : []), ['PageMarginBox', 'Отступ от краев страницы', 0, 50]]) {
        const number = readNumber(name);
        if (!Number.isFinite(number) || number < min || number > max) { status = `${label}: укажите значение от ${min} до ${max} мм.`; break; }
      }
      if (!status && !Number.isFinite(readNumber('AngleBox'))) status = 'Наклон: введите конечное число в градусах.';
      const transparency = readNumber('TransparencyBox');
      if (!status && (!Number.isFinite(transparency) || transparency < 0 || transparency > 100)) status = 'Прозрачность: укажите значение от 0 до 100%.';
    }
    root.querySelector('[data-pdf-status]').textContent = status || 'Готов к работе';
    root.querySelector('[data-action="submit"]').disabled = !!status;
  };
  const refreshMoveButtons = () => {
    const list = root.querySelector('.sb-display-list');
    if (!list) return;
    const rows = [...list.children];
    const index = rows.findIndex(row => row.getAttribute('aria-selected') === 'true');
    const searching = !!value(root, 'SearchBox');
    root.querySelector('[data-action="move-up"]').disabled = searching || index <= 0;
    root.querySelector('[data-action="move-down"]').disabled = searching || index < 0 || index >= rows.length - 1;
    rows.forEach((row, index) => { row.querySelector('[data-row-number]').textContent = index + 1; });
  };
  const updateDates = () => {
    const noDate = named(root, 'NoDateCheck')?.checked ?? false;
    const allDay = named(root, 'AllDayCheck')?.checked ?? false;
    const allDayControl = named(root, 'AllDayCheck');
    if (allDayControl) allDayControl.disabled = noDate;
    root.querySelectorAll('[data-date-section]').forEach(section => {
      section.hidden = noDate;
      section.querySelector('[data-date-label]').hidden = allDay;
      section.querySelector('.sb-date-row').classList.toggle('is-all-day', allDay);
      section.querySelectorAll('[data-date-kind="time"]').forEach(control => { control.closest('.sb-date-control').hidden = allDay; });
    });
    const collection = named(root, 'CollectionCombo');
    const locked = id === 'task-edit' && noDate;
      if (collection) { collection.disabled = locked; if (locked) collection.value = 'Рабочие материалы'; }
    const hint = root.querySelector('[data-collection-lock]');
    if (hint) hint.hidden = !locked;
  };
  listen(root, 'input', event => {
    clearError(root);
    if (id === 'postgres-create' && event.target.dataset.control === 'RoleBox') roleEdited = true;
    if (id === 'postgres-create' && event.target.dataset.control === 'DbNameBox' && !roleEdited) named(root, 'RoleBox').value = event.target.value;
    if (id.startsWith('postgres-') && ['HostBox', 'PortBox'].includes(event.target.dataset.control)) { const status = root.querySelector('[data-status]'); if (status) status.hidden = true; }
    if (event.target.classList.contains('sb-input--growing')) { event.target.style.height = '34px'; event.target.style.height = `${Math.min(72, Math.max(34, event.target.scrollHeight + 2))}px`; }
    if (event.target.dataset.control === 'OptionsSearch') root.querySelectorAll('.sb-option-row').forEach(row => { row.hidden = !row.querySelector('input').value.toLocaleLowerCase('ru').includes(event.target.value.toLocaleLowerCase('ru')); });
    if (event.target.dataset.control === 'SearchBox' && root.querySelector('.sb-display-list')) { root.querySelectorAll('[data-display-row]').forEach(row => { row.hidden = !row.dataset.rowName.toLocaleLowerCase('ru').includes(event.target.value.toLocaleLowerCase('ru')); }); refreshMoveButtons(); }
    updateImport(); updatePdf();
  });
  listen(root, 'change', event => {
    clearError(root); updateDates(); updateProperty(); updateImport(); updatePdf();
    if (event.target.dataset.control === 'MergeSheetsCheck' && event.target.checked) named(root, 'SplitSheetsCheck').checked = false;
    if (event.target.dataset.control === 'SplitSheetsCheck' && event.target.checked) named(root, 'MergeSheetsCheck').checked = false;
  });
  listen(root, 'click', event => {
    const action = event.target.closest('[data-action]');
    if (!action || action.disabled) return;
    if (action.dataset.action === 'cancel') emit(root, 'close', id);
    if (action.dataset.action === 'delete') emit(root, 'delete', id);
    if (action.dataset.action === 'download-postgres') emit(root, 'operation', id, { operation: 'download-postgres' });
    if (action.dataset.action === 'server-check' || action.dataset.action === 'relation-scan') emit(root, 'operation', id, { operation: action.dataset.action });
    if (action.dataset.action === 'generate-password') {
      const alphabet = 'abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789';
      const bytes = crypto.getRandomValues(new Uint8Array(16));
      named(root, 'RolePasswordBox').value = [...bytes].map(number => alphabet[number % alphabet.length]).join('');
    }
    if (action.dataset.action === 'compact') emit(root, 'operation', id, { operation: 'compact' });
    if (action.dataset.action === 'option-add') root.querySelector('[data-options-list]').insertAdjacentHTML('beforeend', optionRow(id, root.querySelectorAll('[data-option-value]').length));
    if (action.dataset.action === 'option-remove') action.closest('.sb-option-row').remove();
    if (action.dataset.action === 'file-property-folder') { named(root, 'FileFolderText').value = 'C:\\Демонстрация\\Файлы'; }
    if (action.dataset.action === 'import-browse') { named(root, 'PathBox').value = named(root, 'FolderCheck').checked ? 'C:\\Демонстрация\\Таблицы' : 'C:\\Демонстрация\\План.xlsx'; if (!value(root, 'NameBox')) named(root, 'NameBox').value = 'План'; updateImport(); }
    if (action.dataset.action === 'export-browse') named(root, 'ExportFolderBox').value = 'C:\\Демонстрация\\Результат';
    if (['pdf-file', 'pdf-folder', 'pdf-output'].includes(action.dataset.action)) {
      const name = action.dataset.action === 'pdf-output' ? 'OutputBox' : 'SourceBox';
      named(root, name).value = action.dataset.action === 'pdf-file' ? 'C:\\Демонстрация\\Исходный.pdf' : action.dataset.action === 'pdf-folder' ? 'C:\\Демонстрация\\PDF' : 'C:\\Демонстрация\\Результат'; updatePdf();
    }
    if (action.dataset.action === 'pdf-stop') { action.disabled = true; emit(root, 'cancel-operation', id); }
    if (action.dataset.action === 'collection-picker') {
      root.querySelector('.sb-collection-popup')?.remove();
      const working = new Set(selectedCollections);
      const popup = document.createElement('div'); popup.className = 'sb-collection-popup';
      popup.innerHTML = `<input class="sb-input" type="search" placeholder="Поиск коллекций..." aria-label="Поиск коллекций"><div class="sb-collection-popup-list"></div><div class="sb-actions">${button('collection-done', 'Готово')}</div>`;
      action.after(popup);
      const render = () => {
        const query = popup.querySelector('input[type="search"]').value.toLocaleLowerCase('ru');
        const visible = demo.collections.filter(name => name.toLocaleLowerCase('ru').includes(query));
        popup.querySelector('.sb-collection-popup-list').innerHTML = `${check('picker-all', '(Выделить все)', visible.length > 0 && visible.every(name => working.has(name)))}${visible.length ? visible.map((name, index) => check(`picker-${index}`, name, working.has(name), `data-picker-name="${esc(name)}"`)).join('') : '<p class="sb-muted">Ничего не найдено</p>'}`;
      };
      listen(popup, 'input', event => { if (event.target.type === 'search') render(); });
      listen(popup, 'change', event => {
        if (event.target.dataset.control === 'picker-all') { const query = popup.querySelector('input[type="search"]').value.toLocaleLowerCase('ru'); demo.collections.filter(name => name.toLocaleLowerCase('ru').includes(query)).forEach(name => { event.target.checked ? working.add(name) : working.delete(name); }); }
        else if (event.target.dataset.pickerName) event.target.checked ? working.add(event.target.dataset.pickerName) : working.delete(event.target.dataset.pickerName);
        render();
      });
      listen(popup, 'click', event => { if (event.target.closest('[data-action="collection-done"]')) { selectedCollections.clear(); working.forEach(name => selectedCollections.add(name)); popup.remove(); updateImport(); action.focus(); } });
      listen(document, 'pointerdown', event => { if (!popup.contains(event.target) && !action.contains(event.target)) popup.remove(); });
      render(); popup.querySelector('input').focus();
    }
    if (action.dataset.action === 'move-up' || action.dataset.action === 'move-down') {
      const selected = root.querySelector('[data-display-row][aria-selected="true"]');
      if (selected) { if (action.dataset.action === 'move-up' && selected.previousElementSibling) selected.previousElementSibling.before(selected); else if (selected.nextElementSibling) selected.nextElementSibling.after(selected); refreshMoveButtons(); }
    }
    if (action.dataset.action === 'row-level') { action.textContent = (Number(action.textContent) % maximumLevel) + 1; }
    if (action.dataset.action === 'level-add' && maximumLevel < 14) { maximumLevel++; root.querySelector('[data-levels]').insertAdjacentHTML('beforeend', `<button type="button" class="sb-level-button" data-action="level-set" data-level="${maximumLevel}">${maximumLevel}</button>`); }
    if (action.dataset.action === 'level-remove' && maximumLevel > 1) { root.querySelector(`[data-level="${maximumLevel}"]`).remove(); maximumLevel--; root.querySelectorAll('[data-action="row-level"]').forEach(level => { if (Number(level.textContent) > maximumLevel) level.textContent = maximumLevel; }); }
    if (action.dataset.action === 'level-set') { root.querySelectorAll('[data-display-row]').forEach(row => { row.querySelector('input').checked = Number(row.querySelector('[data-action="row-level"]').textContent) <= Number(action.dataset.level); }); }
    if (action.dataset.action === 'level-reset') emit(root, 'confirm', id, { message: 'Все уровни будут выставлены по умолчанию на первый уровень. Подтвердить?', confirmText: 'Сбросить' });
    if (action.dataset.action === 'relation-display-add' || action.dataset.action === 'relation-search-add') {
      const display = action.dataset.action === 'relation-display-add';
      root.querySelector(display ? '[data-display-extra]' : '[data-search-extra]').insertAdjacentHTML('beforeend', pick(id, `${display ? 'display' : 'search'}-${Date.now()}`, ['Название', 'Обозначение', 'Категория'], 'Обозначение'));
    }
    if (action.dataset.action === 'relation-auto-add') root.querySelector('[data-auto-extra]').insertAdjacentHTML('beforeend', twinFields(pick(id, `auto-source-${Date.now()}`, ['Название', 'Обозначение'], 'Название'), pick(id, `auto-target-${Date.now()}`, ['Название', 'Обозначение'], 'Название')));
    if (action.dataset.action === 'relation-condition-add') {
      root.querySelector('[data-condition-empty]').hidden = true;
      const key = `condition-${root.querySelectorAll('[data-condition-list] > div').length}`;
      root.querySelector('[data-condition-list]').insertAdjacentHTML('beforeend', `<div class="sb-condition-row">${pick(id, `${key}-field`, ['Название', 'Обозначение', 'Категория'], 'Название')}${pick(id, `${key}-op`, ['равно', 'не равно', 'содержит', 'пусто', 'заполнено'], 'равно')}${text(id, `${key}-value`, '', '')}<button type="button" data-action="condition-remove" aria-label="Убрать условие">${icon('IconClose', 14)}</button></div>`);
    }
    if (action.dataset.action === 'condition-remove') { action.closest('.sb-condition-row').remove(); root.querySelector('[data-condition-empty]').hidden = root.querySelector('[data-condition-list]').children.length > 0; }
    if (action.dataset.action === 'relation-data-add') emit(root, 'operation', id, { operation: 'relation-data-add' });
    if (action.dataset.action === 'server-help') emit(root, 'open', 'postgres-help');
    if (action.dataset.action === 'folder-pick') { root.querySelector('[data-folder]').textContent = 'C:\\Users\\User\\Documents\\SmartBase'; }
    if (action.dataset.action === 'copy-connection') {
      const text = [...root.querySelectorAll('dt')].map(caption => `${caption.textContent}: ${caption.nextElementSibling.textContent}`).join('\n');
      if (navigator.clipboard?.writeText) navigator.clipboard.writeText(text).then(() => { const status = root.querySelector('[data-status]'); status.textContent = 'Скопировано'; status.hidden = false; }).catch(() => emit(root, 'copy-unavailable', id));
      else emit(root, 'copy-unavailable', id);
    }
    if (action.dataset.action === 'progress-cancel') { root.querySelector('[data-phase]').textContent = 'Отмена…'; action.disabled = true; root.querySelector('progress').removeAttribute('value'); root.querySelector('[data-percent]').hidden = true; emit(root, 'cancel-operation', id); }
    if (action.dataset.action === 'connection-test') {
      if (!value(root, 'HostBox')) { showError(root, 'Укажите адрес сервера', 'HostBox'); return; }
      if (!(Number(value(root, 'PortBox')) >= 1 && Number(value(root, 'PortBox')) <= 65535)) { showError(root, 'Порт — число от 1 до 65535', 'PortBox'); return; }
      if (id === 'postgres-create') {
        if (!value(root, 'AdminBox')) { showError(root, 'Укажите администратора сервера', 'AdminBox'); return; }
        emit(root, 'connection-test', id); return;
      }
      if (!value(root, 'DatabaseBox')) { showError(root, 'Укажите имя базы данных', 'DatabaseBox'); return; }
      if (!value(root, 'UserBox')) { showError(root, 'Укажите имя пользователя', 'UserBox'); return; }
      emit(root, 'connection-test', id);
    }
    if (action.dataset.action === 'date-popup') {
      root.querySelector('.sb-date-popup')?.remove();
      const target = named(root, action.dataset.for);
      const popup = document.createElement('div'); popup.className = 'sb-date-popup';
      if (target.dataset.dateKind === 'time') {
        popup.classList.add('sb-time-popup'); popup.setAttribute('role', 'listbox');
        popup.innerHTML = Array.from({ length: 96 }, (_, index) => { const time = `${String(Math.floor(index / 4)).padStart(2, '0')}:${String(index % 4 * 15).padStart(2, '0')}`; return `<button type="button" role="option" aria-selected="${time === target.value}" data-time="${time}">${time}</button>`; }).join('');
        action.closest('.sb-date-control').append(popup);
        popup.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest' });
        listen(popup, 'click', event => { const selected = event.target.closest('[data-time]'); if (selected) { target.value = selected.dataset.time; popup.remove(); target.focus(); } });
        return;
      }
      const control = document.createElement('input'); control.type = target.dataset.dateKind === 'time' ? 'time' : 'date';
      control.value = target.dataset.dateKind === 'time' ? target.value : target.value.split('.').reverse().join('-');
      control.setAttribute('aria-label', target.dataset.dateKind === 'time' ? 'Время' : 'Дата');
      popup.append(control); action.closest('.sb-date-control').append(popup); control.focus();
      listen(control, 'change', () => { target.value = control.type === 'time' ? control.value : control.value.split('-').reverse().join('.'); popup.remove(); });
    }
  });
  listen(root, 'click', event => {
    const row = event.target.closest('[data-display-row]');
    if (row) { root.querySelectorAll('[data-display-row]').forEach(item => item.setAttribute('aria-selected', String(item === row))); refreshMoveButtons(); }
  });
  listen(root, 'submit', event => {
    event.preventDefault(); clearError(root);
    if (['create-item', 'collection-edit', 'group-edit', 'property-system-name', 'property-new', 'database-create', 'database-settings'].includes(id) && !value(root, 'NameBox')) {
      const isGroup = id === 'group-edit' || value(root, 'TypeCombo') === 'Группа';
      showError(root, id.startsWith('property-') ? 'Укажите название свойства' : id === 'database-settings' ? 'Укажите название базы данных' : id === 'database-create' ? 'Укажите название' : isGroup ? 'Укажите название группы' : 'Укажите название коллекции', 'NameBox'); return;
    }
    if (id.startsWith('password-')) {
      if (!named(root, 'PasswordBox').value) { showError(root, 'Введите пароль', 'PasswordBox'); return; }
      if (id === 'password-set' && named(root, 'PasswordBox').value !== named(root, 'RepeatBox').value) { showError(root, 'Пароли не совпадают', 'RepeatBox'); return; }
    }
    if (id === 'postgres-connect') { root.querySelector('[data-action="connection-test"]').click(); return; }
    if (id === 'postgres-create') {
      if (!value(root, 'HostBox')) { showError(root, 'Укажите адрес сервера', 'HostBox'); return; }
      if (!(Number(value(root, 'PortBox')) >= 1 && Number(value(root, 'PortBox')) <= 65535)) { showError(root, 'Порт — число от 1 до 65535', 'PortBox'); return; }
      if (!value(root, 'AdminBox')) { showError(root, 'Укажите администратора сервера', 'AdminBox'); return; }
      for (const [name, title] of [['DbNameBox', 'Имя базы'], ['RoleBox', 'Роль-владелец']]) {
        const entry = value(root, name);
        const reason = !entry ? 'Укажите имя' : entry.length > 63 ? 'Имя длиннее 63 символов — сервер такое не примет' : !/^[a-z][a-z0-9_]*$/.test(entry) ? 'Только строчные латинские буквы, цифры и подчеркивание; первая — буква' : '';
        if (reason) { showError(root, `${title}: ${reason}`, name); return; }
      }
      if (!value(root, 'RolePasswordBox')) { showError(root, 'Задайте пароль роли — по нему будут подключаться к базе', 'RolePasswordBox'); return; }
    }
    if ((id.startsWith('calendar-record') || id === 'task-edit') && !named(root, 'NoDateCheck')?.checked) {
      const stamp = (prefix, end) => {
        const day = value(root, `${prefix}DateField`).split('.').map(Number);
        const clock = value(root, `${prefix}TimeField`).split(':').map(Number);
        const allDay = named(root, 'AllDayCheck').checked;
        return new Date(day[2] || 2026, (day[1] || 12) - 1, day[0] || 3, allDay ? end ? 23 : 0 : clock[0] || 0, allDay ? end ? 59 : 0 : clock[1] || 0).getTime();
      };
      if (stamp('End', true) <= stamp('Start', false)) { showError(root, 'Время конца должно быть позже начала'); return; }
    }
    if (importDialog) {
      if (value(root, 'ModeCombo') === 'Импорт') {
        const folder = named(root, 'FolderCheck').checked;
        if (!folder && !value(root, 'NameBox')) { showError(root, 'Укажите название коллекции', 'NameBox'); return; }
        if (!value(root, 'PathBox')) { showError(root, folder ? 'Укажите папку для импорта' : 'Укажите файл для импорта', 'PathBox'); return; }
        if (named(root, 'TypeCombo').selectedIndex === 1 && !folder && !/\.(xlsx|xlsm|xlsb|xls)$/i.test(value(root, 'PathBox'))) { showError(root, 'Ручной тип доступен только для файлов Excel', 'PathBox'); return; }
      } else {
        if (!value(root, 'ExportFolderBox')) { showError(root, 'Укажите папку для экспорта', 'ExportFolderBox'); return; }
        if (!selectedCollections.size) { showError(root, 'Выберите хотя бы одну коллекцию'); return; }
        if (named(root, 'ExportTypeCombo').selectedIndex === 1 && named(root, 'FormatCombo').selectedIndex > 1) { showError(root, 'Ручная выгрузка доступна только для форматов Excel'); return; }
        if (/[\\/:*?"<>|\x00-\x1f]/.test(value(root, 'ExportNameBox'))) { showError(root, 'Недопустимые символы в названии файла: \\ / : * ? " < > |', 'ExportNameBox'); return; }
        const sheet = value(root, 'ExportSheetBox');
        if (sheet.length > 31 || /[\[\]:*?/\\]/.test(sheet)) { showError(root, 'Название листа: до 31 символа, без символов [ ] : * ? / \\', 'ExportSheetBox'); return; }
      }
    }
    const values = Object.fromEntries([...root.querySelectorAll('[data-control]')].filter(control => control.type !== 'password' && !control.hasAttribute('data-secret')).map(control => [control.dataset.control, control.type === 'checkbox' ? control.checked : control.value]));
    if (id === 'property-new') values.options = [...root.querySelectorAll('[data-option-value]')].map(control => control.value);
    if (id === 'pdf-watermark') { delete values.FreeTextBox; emit(root, 'operation', id, { operation: 'watermark', values }); return; }
    emit(root, 'submit', id, { values, ...(importDialog ? { collections: [...selectedCollections] } : {}) });
  });
  if (id === 'shortcut') {
    const box = root.querySelector('[data-shortcut]');
    listen(box, 'keydown', event => {
      event.preventDefault();
      if (event.key === 'Escape') { emit(root, 'close', id); return; }
      const modifier = [event.ctrlKey && 'Ctrl', event.altKey && 'Alt', event.shiftKey && 'Shift', event.metaKey && 'Win'].filter(Boolean);
      const onlyModifier = ['Control', 'Alt', 'Shift', 'Meta'].includes(event.key);
      box.textContent = [...modifier, onlyModifier ? '…' : event.key.toUpperCase()].join('+');
      const save = root.querySelector('[data-action="submit"]'); save.disabled = true;
      if (onlyModifier) return;
      if (['Tab', 'Enter', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(event.key)) { showError(root, 'Эта клавиша занята навигацией и не назначается.'); return; }
      if (!modifier.length && /^[a-z0-9]$/i.test(event.key)) { showError(root, 'Добавьте модификатор: Ctrl, Alt или Shift.'); return; }
      clearError(root); save.disabled = false;
    });
  }
  if (id.startsWith('display-')) { root.querySelector('[data-action="move-up"]').innerHTML = icon('IconArrowUp', 16); root.querySelector('[data-action="move-down"]').innerHTML = icon('IconArrowDown', 16); }
  updateDates(); updateProperty(); updateImport(); updatePdf(); refreshMoveButtons();
  return () => { signal.abort(); root.querySelectorAll('.sb-date-popup,.sb-collection-popup').forEach(popup => popup.remove()); delete root.dataset.bound; };
}
