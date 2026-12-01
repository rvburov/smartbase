import { icons } from './icons.js';

export const escapeHtml = (value = '') => String(value).replace(/[&<>"']/g, character => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[character]);
const iconNames = {
  calendar: 'IconCalendarDate', check: 'IconCheck', table: 'IconCollection', blocks: 'IconBlocks',
  user: 'IconUser', settings: 'IconSettings', search: 'IconSearch', plus: 'IconPlus',
  chevronDown: 'IconChevronDown', chevronRight: 'IconChevronRight', chevronLeft: 'IconChevronLeft',
  more: 'IconMinus', filter: 'IconFilter', columns: 'IconMoveHorizontal', import: 'IconDownload',
  export: 'IconOpenExternal', folder: 'IconFolder', database: 'IconDatabase', document: 'IconFileText',
  close: 'IconClose', arrowRight: 'IconArrowRight', arrowLeft: 'IconArrowLeft', clock: 'IconClock',
  info: 'IconInfo', warning: 'IconTriangleAlert', checkCircle: 'IconCheckCheck', trash: 'IconTrash',
  edit: 'IconPencil', copy: 'IconCopy', link: 'IconFieldUrl', lock: 'IconLock', eye: 'IconEye',
  download: 'IconDownload', refresh: 'IconRotateCcw', sun: 'IconSun', keyboard: 'IconKeyboard',
  archive: 'IconArchive', code: 'IconCode', help: 'IconBook', zoomIn: 'IconPlus', zoomOut: 'IconMinus',
  paperclip: 'IconFieldFile', stamp: 'IconType', gripVertical: 'IconMoveVertical',
  arrowUpRight: 'IconOpenExternal', hash: 'IconFieldNumber', listChecks: 'IconFieldMultiSelect',
  palette: 'IconPalette', layers: 'IconBlocks', 'grid-2x2': 'IconCollection', file: 'IconFileText',
  'arrow-right': 'IconArrowRight', 'chevron-down': 'IconChevronDown', 'more-horizontal': 'IconMinus',
  'settings-2': 'IconSliders', 'trash-2': 'IconTrash', x: 'IconClose', upload: 'IconOpenExternal',
  'triangle-alert': 'IconTriangleAlert', 'circle-check': 'IconCheckCheck', 'loader-circle': 'IconCircleDashed',
};
export function icon(name = 'document', size = 18) {
  const path = ['more', 'more-horizontal'].includes(name) ? 'M5 12h.01 M12 12h.01 M19 12h.01' : icons[name] || icons[iconNames[name]] || icons['Icon' + name.charAt(0).toUpperCase() + name.slice(1)] || icons.IconFileText;
  return `<svg class="icon" width="${Number(size) || 18}" height="${Number(size) || 18}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.65" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="${escapeHtml(path)}"/></svg>`;
}
export function button(label, { variant = 'default', icon: name, attrs = '', disabled = false } = {}) {
  return `<button type="button" class="btn btn-${escapeHtml(variant)}" ${disabled ? 'disabled' : ''} ${attrs}>${name ? icon(name) : ''}${label ? `<span class="btn-label">${escapeHtml(label)}</span>` : ''}</button>`;
}
let nextId = 0;
export function field(label, { id, value = '', placeholder = '', type = 'text', hint = '', error = '', disabled = false, attrs = '' } = {}) {
  id ||= `field-${++nextId}`;
  return `<div class="field${error ? ' has-error' : ''}"><label for="${escapeHtml(id)}">${escapeHtml(label)}</label><input id="${escapeHtml(id)}" name="${escapeHtml(id)}" type="${escapeHtml(type)}" value="${escapeHtml(value)}" placeholder="${escapeHtml(placeholder)}" ${disabled ? 'disabled' : ''} ${error ? `aria-invalid="true" aria-describedby="${escapeHtml(id)}-hint"` : hint ? `aria-describedby="${escapeHtml(id)}-hint"` : ''} ${attrs}>${hint || error ? `<small id="${escapeHtml(id)}-hint" class="${error ? 'field-error' : 'field-hint'}">${escapeHtml(error || hint)}</small>` : ''}</div>`;
}
export function select(label, { id, options = [], value, disabled = false, attrs = '' } = {}) {
  id ||= `select-${++nextId}`;
  return `<div class="field"><label for="${escapeHtml(id)}">${escapeHtml(label)}</label><div class="select-wrap"><select id="${escapeHtml(id)}" name="${escapeHtml(id)}" ${disabled ? 'disabled' : ''} ${attrs}>${options.map(option => {
    const item = typeof option === 'string' ? { label: option, value: option } : option;
    return `<option value="${escapeHtml(item.value)}" ${String(item.value) === String(value) ? 'selected' : ''}>${escapeHtml(item.label)}</option>`;
  }).join('')}</select>${icon('chevronDown', 14)}</div></div>`;
}
export function checkbox(label, { checked = false, disabled = false, attrs = '' } = {}) {
  return `<label class="check"><input type="checkbox" ${checked ? 'checked' : ''} ${disabled ? 'disabled' : ''} ${attrs}><span>${escapeHtml(label)}</span></label>`;
}
export function toggle(label, { checked = false, disabled = false, attrs = '' } = {}) {
  return `<label class="switch"><input type="checkbox" role="switch" ${checked ? 'checked' : ''} ${disabled ? 'disabled' : ''} ${attrs}><span class="switch-track" aria-hidden="true"></span><span>${escapeHtml(label)}</span></label>`;
}
export function badge(text, tone = 'neutral') {
  return `<span class="badge badge-${escapeHtml(tone)}">${escapeHtml(text)}</span>`;
}
export function toast(message, tone = 'success') {
  const root = document.querySelector('#toast-root');
  const item = document.createElement('div');
  item.className = `toast toast-${tone}`;
  item.setAttribute('role', tone === 'danger' ? 'alert' : 'status');
  item.innerHTML = `${icon(tone === 'danger' ? 'warning' : 'checkCircle')}<span>${escapeHtml(message)}</span><button type="button" aria-label="Закрыть уведомление">${icon('close', 15)}</button>`;
  root.append(item);
  const timeout = setTimeout(() => item.remove(), 4500);
  item.querySelector('button').onclick = () => { clearTimeout(timeout); item.remove(); };
}
let activeModal;
export function closeModal() { activeModal?.close(); }
export function openModal({ title, subtitle = '', content, footer = '', width = 520, onMount }) {
  activeModal?.close();
  const previousFocus = document.activeElement;
  const root = document.querySelector('#modal-root');
  const overlay = document.createElement('div');
  overlay.className = 'modal-overlay';
  overlay.innerHTML = `<section class="modal" role="dialog" aria-modal="true" aria-labelledby="modal-title" tabindex="-1" style="--dialog-width:${Number(width) || 520}px"><header class="modal-header"><div><h2 id="modal-title">${escapeHtml(title)}</h2>${subtitle ? `<p>${escapeHtml(subtitle)}</p>` : ''}</div><button class="btn btn-icon btn-ghost" type="button" aria-label="Закрыть окно" data-close-modal>${icon('close')}</button></header><div class="modal-body">${content}</div>${footer ? `<footer class="modal-footer">${footer}</footer>` : ''}</section>`;
  const element = overlay.querySelector('.modal');
  const close = () => {
    if (!overlay.isConnected) return;
    element.dispatchEvent(new CustomEvent('modal:closed'));
    overlay.remove();
    document.removeEventListener('keydown', keydown, true);
    document.body.classList.remove('modal-open');
    if (activeModal?.element === element) activeModal = undefined;
    if (previousFocus?.isConnected) previousFocus.focus();
  };
  function keydown(event) {
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); close(); }
    if (event.key !== 'Tab') return;
    const focusable = [...element.querySelectorAll('button:not([disabled]),input:not([disabled]),select:not([disabled]),textarea:not([disabled]),a[href],[tabindex="0"]')].filter(node => node.getClientRects().length);
    if (!focusable.length) { event.preventDefault(); element.focus(); return; }
    const first = focusable[0], last = focusable.at(-1);
    if (event.shiftKey && (document.activeElement === first || document.activeElement === element)) { event.preventDefault(); last.focus(); }
    else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
  }
  overlay.addEventListener('click', event => {
    if (event.target === overlay || event.target.closest('[data-close-modal]')) close();
  });
  root.append(overlay);
  document.body.classList.add('modal-open');
  document.addEventListener('keydown', keydown, true);
  activeModal = { element, close };
  onMount?.(element, close);
  requestAnimationFrame(() => {
    if (!element.isConnected) return;
    (element.querySelector('[autofocus],input:not([disabled]),select:not([disabled]),button:not([data-close-modal]):not([disabled])') || element).focus();
  });
  return activeModal;
}
