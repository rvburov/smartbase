// Поведение окон поверх разметки диалогов: заголовок окна, показ пароля, первое поле в фокусе,
// подстановка выбранной записи в окна задачи и события.
import { icon } from './icons.js';
import { recordById } from './screens.js';

const $ = id => document.getElementById(id);
const field = (form, name) => form.querySelector('[data-control="'+name+'"]');
const targets = {
  'database-settings':'NameBox', 'database-create':'NameBox', 'property-system-name':'NameBox',
  'password-set':'PasswordBox', 'password-unlock':'PasswordBox',
  'postgres-connect':'HostBox', 'postgres-create':'HostBox'
};
function focusField(form) {
  const id = form?.dataset.dialogId;
  if (!targets[id] || !form.isConnected || form.closest('[inert]')) return;
  const input = field(form, targets[id]);
  input.focus({preventScroll:true});
  if (id === 'property-system-name' || id === 'database-create') input.select();
  else input.setSelectionRange(0,0);
}

export function dialogExtras(bind) {
  // Стиль TextBox.password из Controls.axaml. Значение исключено из экспорта
  // даже когда пользователь на время включил показ текста.
  function reveal(input) {
    input.dataset.secret = 'true';
    const holder = document.createElement('div');
    holder.className = 'sb-password-control';
    const eye = document.createElement('button');
    eye.type = 'button';
    function mode(visible) {
      const { selectionStart, selectionEnd } = input;
      input.type = visible ? 'text' : 'password';
      input.setSelectionRange(selectionStart, selectionEnd);
      eye.innerHTML = icon(visible ? 'IconEye' : 'IconEyeClosed',16);
      eye.setAttribute('aria-pressed',String(visible));
      eye.setAttribute('aria-label',visible ? 'Скрыть пароль' : 'Показать пароль');
      eye.title = eye.getAttribute('aria-label');
    }
    input.before(holder);
    holder.append(input,eye);
    eye.onmousedown = e => e.preventDefault();
    eye.onclick = () => mode(input.type === 'password');
    mode(false);
  }

  function relation(form) {
    const target = field(form, 'RelationTargetCombo');
    if (!target || target.hasAttribute('data-ready')) return;
    target.dataset.ready = 'true';
    const display = field(form,'RelationDisplayCombo'), search = field(form,'RelationSearchCombo');
    for (const box of [target,display,search]) {
      box.add(new Option('','',true,true),0);
      box.value = '';
    }
    const label = field(form,'RelationSeparatorCombo')?.closest('.sb-field')?.querySelector('label');
    if (label) label.textContent = 'Разделитель названий';
    target.addEventListener('change', () => {
      for (const box of [display,search]) box.selectedIndex = target.value ? 1 : 0;
    });
  }

  // Вызовы календаря и задач относятся к выбранной строке, а не всегда к записи № 1.
  let selected, origin, selectedDate;
  function captureRow(event) {
    const day = event.target.closest?.('[data-calendar-day],[data-calendar-create-day]');
    selectedDate = day?.dataset.calendarDay || day?.dataset.calendarCreateDay;
    setTimeout(() => { selected = selectedDate = null; }, 0);
    const el = event.target.closest?.('[data-sb-task-edit],[data-calendar-open]');
    if (!el || event.target.closest('[data-sb-action="task-stage"]')) return;
    const id = Number(el.dataset.recordId || el.dataset.calendarOpen);
    const seed = recordById(id);
    selected = {...seed, title:el.querySelector('.sb-task-title')?.textContent || seed?.title || el.title,
      status:el.querySelector('.sb-task-stage')?.textContent || seed?.status};
  }
  for (const kind of ['dblclick','keydown']) document.addEventListener(kind,captureRow,true);
  document.addEventListener('click', e => {
    const trigger = e.target.closest('[data-dialog]');
    if (!trigger) return;
    origin = trigger;
    setTimeout(() => { origin = null; }, 0);
  },true);
  function populateEvent(form, id) {
    const row = selected || recordById(Number(origin?.dataset.recordId));

    const set = (name,value) => {
      const input = field(form, name);
      if (!input || value == null) return;
      if (input instanceof HTMLSelectElement && !Array.from(input.options).some(o => o.value === value))
        input.add(new Option(value,value));
      input.value = value;
    };
    if (id === 'calendar-record') {
      const iso = origin?.dataset.date || selectedDate;
      if (/^\d{4}-\d{2}-\d{2}$/.test(iso)) {
        const date = iso.split('-').reverse().join('.');
        set('StartDateField',date);
        set('EndDateField',date);
      }
      return;
    }
    if (!row || !['task-edit','calendar-record-edit'].includes(id)) return;
    set('TitleBox',row.title); set('DescBox',row.description || '');
    set('StatusCombo',row.status); set('ExecutorCombo',row.executor); set('AssignerCombo',row.assigner);
    set('StartDateField',row.date); set('EndDateField',row.date);
    if (row.time) {
      set('StartTimeField',row.time);
      set('EndTimeField',String((Number(row.time.slice(0,2))+1)%24).padStart(2,'0')+row.time.slice(2));
    }
    if (field(form,'NoDateCheck')) field(form,'NoDateCheck').checked = !row.date;
    field(form,'AllDayCheck').checked = !!row.allDay;
  }

  // Сохранение макета воспроизводит input и change и для вычисляемых ячеек.
  // Однострочная копия Markdown теряет переводы строк, дата уже содержит время.
  // При восстановлении неизмененные проекции не должны записываться обратно в модель.
  document.addEventListener('input', e => {
    const input = e.target;
    if (!input.matches?.('input[data-cell],input[data-record-field]')) return;
    if (!e.isTrusted && input.value === input.defaultValue.replace(/[\r\n]/g,'')) e.stopPropagation();
  },true);
  // bind — привязка самой формы; здесь добавляется то, что общее для всех окон.
  return (container,id) => {
    const form = container.querySelector('.sb-dialog');
    if (!form) return bind(container,id);
    const modal = container.id === 'modal-layer';
    if (modal) {
      const caption = container.querySelector('.modal-caption');
      const logo = $('window-caption').querySelector('img').cloneNode(true);
      caption.prepend(logo);
      const close = caption.querySelector('[data-dialog-close]');
      close.innerHTML = $('window-close').innerHTML;
      close.title = 'Закрыть';
      if (id === 'import-standard' || id === 'export-standard') caption.querySelector('strong').textContent = 'Импорт/Экспорт';
    }
    if (id === 'notification-record') {
      form.querySelector('.sb-reminder > p').textContent = 'Проверить состав комплекта и передать на согласование.';
    }
    if (id === 'property-system-name') {
      const select = field(form,'TypeCombo').closest('.sb-select');
      select.insertAdjacentHTML('afterbegin','<span class="sb-type-icon">'+icon('IconFieldText',16)+'</span>');
    }
    if (id === 'postgres-create') {
      const role = field(form,'RolePasswordBox');
      role.defaultValue = role.value = '';
    }
    if (modal) populateEvent(form,id);
    const dispose = bind(container,id);
    form.querySelectorAll('input[type=password]').forEach(reveal);
    if (id === 'property-new') form.addEventListener('change',() => relation(form));
    queueMicrotask(() => focusField(form));
    return dispose;
  };
}

// Окно, открытое отдельным экраном, получает фокус после окна запуска.
export function startDialogFocus() {
  const surface = document.getElementById('surface');
  new MutationObserver(() => {
    if (surface.dataset.state === 'open') focusField(document.getElementById('prototype-root').querySelector('.sb-dialog'));
  }).observe(surface, {attributes:true,attributeFilter:['data-state']});
}
