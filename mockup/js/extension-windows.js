import { icon } from './icons.js';
import { esc } from './ui.js';
import { tokens } from './tokens.js';

// Формы перенесены из AXAML, переключения и доступность — из соседних .axaml.cs.
// Примеры путей и баз существуют только в памяти макета. Расчеты не запускаются.
const metric = (name, fallback) => Number(tokens.values[name]) || fallback;
const caller = 'Views/Extensions/ExtensionsView.axaml.cs:62';
const entry = (id, title, directory, className, width, referenceHeight = null) => ({
  id, title, source: `Extensions/${directory}/${className}.axaml`, caller,
  width, referenceHeight,
  context: `Немодальное окно встроенного расширения; ${referenceHeight ? 'Height=760, MinWidth=560, MinHeight=650' : 'SizeToContent=Height, CanResize=False'}. Данные демонстрационные, операции с файлами и базой не выполняются.`,
});

export const extensionDialogCatalog = [
  entry('product-compare', 'Сравнение составов изделий', 'ProductCompare', 'ProductCompareWindow', 520),
  entry('assembly-calc', 'Расчет сборочных единиц в изделии', 'AssemblyCalc', 'AssemblyCalcWindow', 560),
  entry('pdf-analyzer', 'Анализ PDF файлов', 'PdfAnalyzer', 'PdfAnalyzerWindow', 620),
  entry('docs-collection', 'Документы в коллекцию', 'DocsCollection', 'DocsCollectionWindow', 620),
  entry('time-collector', 'Сводная трудоемкость', 'TimeCollector', 'TimeCollectorWindow', 720, 760),
];

const cid = (id, name) => `extension-${id}-${name}`;
const panelAttributes = name => name ? ` data-panel="${name}"${['FolderPanel', 'LogPanel', 'DbPanel', 'NamePanel', 'OpsCheck', 'OpsPanel'].includes(name) ? ' hidden' : ''}` : '';
const input = (id, name, placeholder = '', attributes = '') => `<input class="ew-input" id="${cid(id, name)}" name="${name}" data-control="${name}" placeholder="${esc(placeholder)}" ${attributes}>`;
const field = (id, name, title, placeholder = '', attributes = '', panel = '') => `<div class="ew-field"${panelAttributes(panel)}><label for="${cid(id, name)}">${esc(title)}</label>${input(id, name, placeholder, attributes)}</div>`;
const picker = (id, name, title, { folder = false, readonly = false, ellipsis = true, panel = '', buttonName = name.replace('Box', 'Btn') } = {}) => `<div class="ew-field"${panelAttributes(panel)}><label for="${cid(id, name)}" data-label="${name}">${esc(title)}</label><div class="ew-picker">${input(id, name, folder ? 'Папка не выбрана' : 'Файл не выбран', readonly ? 'readonly' : '')}<button type="button" class="ew-button" data-action="ew-browse" data-control="${buttonName}" data-target="${name}" data-folder="${folder}">Обзор${ellipsis ? '…' : ''}</button></div></div>`;
const select = (id, name, title, items, attributes = '', panel = '') => `<div class="ew-field"${panelAttributes(panel)}><label for="${cid(id, name)}">${esc(title)}</label><span class="ew-select"><select id="${cid(id, name)}" name="${name}" data-control="${name}" ${attributes}>${items.map((label, index) => `<option value="${index}">${esc(label)}</option>`).join('')}</select>${icon('IconChevronDown', 12)}</span></div>`;
const check = (name, title, checked = false, attributes = '', panel = '') => `<label class="ew-check"${panelAttributes(panel)}><input type="checkbox" name="${name}" data-control="${name}"${checked ? ' checked' : ''} ${attributes}><span>${esc(title)}</span></label>`;
const recursive = checked => check('RecursiveCheck', 'Рекурсивный поиск (включая все подпапки)', checked);
const status = initial => `<div class="ew-status" data-control="StatusText" role="status" aria-live="polite">${esc(initial)}</div>`;
const progress = () => '<div class="ew-progress" data-control="Progress" data-source="Controls/Components/ProgressIndicator.axaml"><strong class="ew-progress-phase" data-ew-phase hidden></strong><div class="ew-progress-row"><progress max="1" value="0" aria-label="Ход выполнения"></progress><span data-ew-percent>0%</span></div></div>';
const actions = stop => `<div class="ew-actions${stop ? ' ew-actions--pair' : ''}"><button type="button" class="ew-button" data-control="ExecuteBtn" data-action="ew-run" disabled>Запустить</button>${stop ? '<button type="button" class="ew-button" data-control="StopBtn" data-action="ew-stop" disabled>Остановить</button>' : ''}</div>`;
const currentFile = () => '<div class="ew-current-file" data-control="CurrentFileText" hidden></div>';
const log = (id, panel = '', fixed = false) => `<div class="ew-log${fixed ? ' ew-log--fixed' : ''}"${panelAttributes(panel)}><label for="${cid(id, 'LogBox')}">Журнал:</label><textarea class="ew-input" id="${cid(id, 'LogBox')}" name="LogBox" data-control="LogBox" readonly></textarea></div>`;
const database = (id, title, panel = '') => select(id, 'DbCombo', title, ['Демонстрационная база'], 'disabled', panel);

function contents(id) {
  if (id === 'product-compare') return `<div class="ew-stack">${select(id, 'ModeCombo', 'Режим', ['Сравнение составов изделий заключение', 'Сравнение составов изделий расшифровка'])}${picker(id, 'TemplateBox', '1. Файл-шаблон заключения (.xlsm)', { readonly: true, ellipsis: false })}${picker(id, 'OldBox', '2. Старый файл (.xlsx / .xlsm)', { readonly: true, ellipsis: false, panel: 'OldPanel' })}${picker(id, 'NewBox', '3. Новый файл (.xlsx / .xlsm)', { readonly: true, ellipsis: false, panel: 'NewPanel' })}${picker(id, 'FolderBox', '2. Папка с расшифровками (файлы «Проект_ГГГГ.ММ.ДД_ФИО»)', { folder: true, readonly: true, ellipsis: false, panel: 'FolderPanel' })}${picker(id, 'OutputBox', '4. Папка для сохранения результата', { folder: true, readonly: true, ellipsis: false })}${status('Ожидание: шаблон, старый файл, новый файл, папка для сохранения')}${progress()}${actions(false)}${log(id, 'LogPanel', true)}</div>`;
  if (id === 'assembly-calc') return `<div class="ew-stack">${picker(id, 'SourceBox', '1. Исходный файл «Список КД и ТД» (.xlsx / .xlsm)', { readonly: true, ellipsis: false })}${picker(id, 'TemplateBox', '2. Файл-шаблон «Расчет сборочных единиц» (.xlsm)', { readonly: true, ellipsis: false })}${picker(id, 'OutputBox', '3. Папка для сохранения результата', { folder: true, readonly: true, ellipsis: false })}${status('Ожидание: исходный файл, шаблон, папка для сохранения')}${progress()}${actions(false)}</div>`;
  if (id === 'pdf-analyzer') return `<div class="ew-stack">${picker(id, 'PdfBox', 'Папка с PDF-файлами', { folder: true }).replace('Папка не выбрана', 'Выберите папку с PDF-файлами…')}${picker(id, 'SaveBox', 'Папка для сохранения результата', { folder: true })}${select(id, 'ExportCombo', 'Тип выгрузки', ['Ведомость технологической документации', 'Ведомость конструкторской документации', 'Ведомость программной документации', 'Опись конструкторской документации', 'Опись программной документации', 'Все данные'])}${recursive(true)}${check('PreserveCheck', 'Сохранить порядок файлов из папки (только текущая папка, по дате изменения)', false, 'disabled')}${check('SplitNameCheck', 'Наименование документа в несколько строк (изделие / тип / лист)', true)}${status('Укажите папку с PDF-файлами')}${progress()}${currentFile()}${actions(false)}</div>`;
  if (id === 'docs-collection') return `<div class="ew-stack">${picker(id, 'FolderBox', 'Папка с документами', { folder: true, buttonName: 'BrowseBtn' }).replace('Папка не выбрана', 'Выберите папку с документами…')}${recursive(false)}${field(id, 'ExtBox', 'Расширения файлов', 'Например: pdf, docx, xlsx — пусто: все файлы')}${database(id, 'База данных')}${status('Укажите папку с документами')}${progress()}${currentFile()}${actions(true)}</div>`;
  if (id === 'time-collector') return `<div class="ew-time-top ew-stack">${select(id, 'ModeCombo', 'Куда выгрузить', ['Файл Excel по шаблону', 'Коллекция в программе'])}${picker(id, 'FolderBox', '1. Папка с расчетами (файлы «Проект_ГГГГ.ММ.ДД_ФИО.xlsm»)', { folder: true }).replace('Папка не выбрана', 'Выберите папку с расчетами…')}${recursive(false)}${check('FixTextCheck', 'Приводить текст к одному алфавиту (исправлять буквы из чужой раскладки)', true, `title="${esc('Русское слово приводится к кириллице, английское — к латинице.\nДвуязычные наименования не страдают: решение принимается по каждому слову отдельно.\nЧто исправлено — в журнале.')}"`)}${picker(id, 'TemplateBox', '2. Файл-шаблон с листом «Таблица» (.xlsm)', { panel: 'TemplatePanel' })}${picker(id, 'OutputBox', '3. Папка для сохранения результата', { folder: true, panel: 'OutputPanel' })}${database(id, '2. База данных', 'DbPanel')}${field(id, 'NameBox', '3. Название коллекции', 'Пусто — «Трудоемкость (дата и время)»', '', 'NamePanel')}${check('OpsCheck', 'Добавить колонки по операциям', false, `title="${esc('После «Файл расчета» — колонка «Операции» и по колонке на каждую операцию, встретившуюся в расчетах.\nВремя — из колонки G, на одну штуку изделия; только собственные операции изделия, без составных частей.\nКоллекция получается заметно тяжелее, а чтение — дольше.')}"`, 'OpsCheck')}${picker(id, 'OpsBox', '4. Файл списка операций (Операции.xlsx)', { panel: 'OpsPanel' })}${status('Ожидание: папка с расчетами, файл-шаблон, папка для сохранения')}${progress()}${actions(true)}</div>${log(id)}`;
  return '';
}

export function renderExtensionDialog(id) {
  const descriptor = extensionDialogCatalog.find(item => item.id === id);
  if (!descriptor) return '';
  return `<form class="sb-dialog sb-extension-window ew-${id}" style="--dialog-width:${descriptor.width}px;--ew-control-height:${metric('ControlHeightStandard', 30)}px;--ew-font-size:${metric('FontSizeBase', 12)}px;--ew-font-small:${metric('FontSizeSmall', 10)}px" data-dialog-id="${id}" data-source="${esc(descriptor.source)}" data-caller="${esc(descriptor.caller)}" data-context="${esc(descriptor.context)}" aria-label="${esc(descriptor.title)}" novalidate>${contents(id)}</form>`;
}

export function bindExtensionDialog(container, id) {
  const root = container.matches?.('.sb-extension-window') ? container : container.querySelector('.sb-extension-window');
  if (!root || !extensionDialogCatalog.some(item => item.id === id)) return;
  const find = name => root.querySelector(`[data-control="${name}"]`);
  const value = name => find(name)?.value?.trim() || '';
  const checked = name => Boolean(find(name)?.checked);
  const panel = (name, visible) => { const element = root.querySelector(`[data-panel="${name}"]`); if (element) element.hidden = !visible; };
  const announce = message => root.dispatchEvent(new CustomEvent('prototype:status', { bubbles: true, detail: { message } }));
  const setStatus = (message, ready = false) => { find('StatusText').textContent = message; find('StatusText').classList.toggle('ew-status--ready', ready); };
  const mode = () => find('ModeCombo')?.value === '1';
  const templates = ['', ''];
  let previousMode = false;
  let running = false;
  let timer;

  function update() {
    const missing = [];
    let readyText = '';
    let waitingText = '';
    if (id === 'product-compare') {
      const breakdown = mode();
      panel('OldPanel', !breakdown); panel('NewPanel', !breakdown);
      panel('FolderPanel', breakdown); panel('LogPanel', breakdown);
      root.querySelector('[data-label="TemplateBox"]').textContent = `1. Файл-шаблон ${breakdown ? 'расшифровки' : 'заключения'} (.xlsm)`;
      root.querySelector('[data-label="OutputBox"]').textContent = `${breakdown ? '3' : '4'}. Папка для сохранения результата`;
      if (!value('TemplateBox')) missing.push('шаблон');
      if (breakdown) { if (!value('FolderBox')) missing.push('папка с расшифровками'); }
      else { if (!value('OldBox')) missing.push('старый файл'); if (!value('NewBox')) missing.push('новый файл'); }
      if (!value('OutputBox')) missing.push('папка для сохранения');
      readyText = 'Все готово к сравнению';
    } else if (id === 'assembly-calc') {
      if (!value('SourceBox')) missing.push('исходный файл');
      if (!value('TemplateBox')) missing.push('шаблон');
      if (!value('OutputBox')) missing.push('папка для сохранения');
      readyText = 'Все готово к формированию';
    } else if (id === 'pdf-analyzer') {
      find('RecursiveCheck').disabled = running || checked('PreserveCheck');
      find('PreserveCheck').disabled = running || checked('RecursiveCheck');
      if (!value('PdfBox')) missing.push('папка с PDF-файлами');
      readyText = 'Готов к анализу'; waitingText = 'Укажите папку с PDF-файлами';
    } else if (id === 'docs-collection') {
      if (!value('FolderBox')) missing.push('папка с документами');
      readyText = 'Готов к работе'; waitingText = 'Укажите папку с документами';
    } else if (id === 'time-collector') {
      const collection = mode();
      panel('TemplatePanel', !collection); panel('OutputPanel', !collection);
      panel('DbPanel', collection); panel('NamePanel', collection); panel('OpsCheck', collection);
      panel('OpsPanel', collection && checked('OpsCheck'));
      if (!value('FolderBox')) missing.push('папка с расчетами');
      if (collection) { if (checked('OpsCheck') && !value('OpsBox')) missing.push('файл списка операций'); }
      else { if (!value('TemplateBox')) missing.push('файл-шаблон'); if (!value('OutputBox')) missing.push('папка для сохранения'); }
      readyText = collection ? 'Все готово к сборке коллекции' : 'Все готово к сборке свода';
    }
    find('ExecuteBtn').disabled = running || missing.length > 0;
    if (!running) setStatus(missing.length ? waitingText || `Ожидание: ${missing.join(', ')}` : readyText, missing.length === 0);
  }

  function setRunning(next) {
    running = next;
    const readonlyPaths = id === 'product-compare' || id === 'assembly-calc';
    const keepPathEditing = id === 'pdf-analyzer';
    root.querySelectorAll('[data-control]').forEach(control => {
      if (!control.matches('input, select, button')) return;
      const name = control.dataset.control;
      if (['ExecuteBtn', 'StopBtn'].includes(name)) return;
      if (name === 'DbCombo') { control.disabled = true; return; }
      if (control.matches('input:not([type="checkbox"])') && (readonlyPaths || keepPathEditing)) return;
      control.disabled = next;
    });
    if (find('StopBtn')) find('StopBtn').disabled = !next;
    root.querySelector('progress').value = 0;
    const phase = root.querySelector('[data-ew-phase]');
    phase.hidden = id !== 'time-collector' || !next;
    phase.textContent = !phase.hidden ? 'Подготовка…' : '';
    update();
  }

  // Выбор подставляет только синтетический пример: настоящий файл не открывается и не читается.
  const examples = {
    TemplateBox: 'C:/Демонстрация/Шаблон.xlsm', SourceBox: 'C:/Демонстрация/Список КД и ТД.xlsx',
    OldBox: 'C:/Демонстрация/Старый состав.xlsx', NewBox: 'C:/Демонстрация/Новый состав.xlsx',
    FolderBox: 'C:/Демонстрация/Документы', PdfBox: 'C:/Демонстрация/PDF',
    SaveBox: 'C:/Демонстрация/Результат', OutputBox: 'C:/Демонстрация/Результат', OpsBox: 'C:/Демонстрация/Операции.xlsx',
  };

  root.addEventListener('input', update);
  root.addEventListener('change', event => {
    const name = event.target.dataset.control;
    if (id === 'product-compare' && name === 'ModeCombo') {
      templates[Number(previousMode)] = find('TemplateBox').value;
      previousMode = mode(); find('TemplateBox').value = templates[Number(previousMode)];
    }
    if (id === 'pdf-analyzer' && name === 'RecursiveCheck' && checked('RecursiveCheck')) find('PreserveCheck').checked = false;
    if (id === 'pdf-analyzer' && name === 'PreserveCheck' && checked('PreserveCheck')) find('RecursiveCheck').checked = false;
    update();
  });
  root.addEventListener('submit', event => event.preventDefault());
  root.addEventListener('click', event => {
    const button = event.target.closest('[data-action]');
    if (!button || button.disabled) return;
    if (button.dataset.action === 'ew-browse') {
      const target = button.dataset.target;
      find(target).value = examples[target] || 'C:/Демонстрация';
      if (id === 'product-compare' && target === 'TemplateBox') templates[Number(mode())] = find(target).value;
      update();
      announce('Макет: подставлен демонстрационный путь. Файлы не открывались.');
    } else if (button.dataset.action === 'ew-run') {
      if (find('ExecuteBtn').disabled) return;
      setRunning(true);
      const text = id === 'product-compare' ? mode() ? 'Сравнение расшифровок…' : 'Сравнение…' : id === 'assembly-calc' ? 'Формирование…' : id === 'pdf-analyzer' ? 'Анализ…' : id === 'docs-collection' ? 'Поиск документов…' : 'Сборка свода…';
      setStatus(text, true);
      if (find('LogBox') && !find('LogBox').closest('[hidden]')) find('LogBox').value += `${find('LogBox').value ? '\n' : ''}Макет: показано состояние запуска. Расчет не выполняется.`;
      announce('Макет: показано состояние запуска. Документы и база данных не изменяются.');
      clearTimeout(timer);
      timer = setTimeout(() => { if (root.isConnected) setRunning(false); }, 1400);
    } else if (button.dataset.action === 'ew-stop') {
      clearTimeout(timer); setRunning(false);
      announce('Макет: демонстрация выполнения остановлена.');
    }
  });
  update();
  return () => clearTimeout(timer);
}
