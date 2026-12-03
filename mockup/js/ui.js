import { icon } from './icons.js';
export { icon };
export const esc = value => String(value ?? '').replace(/[&<>"']/g, character => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[character]));
export function sourceLink(source) {
  const path = String(source || '');
  return `<a href="https://github.com/rvburov/smartbase/blob/main/${path.split('/').map(encodeURIComponent).join('/')}" target="_blank" rel="noopener noreferrer"><code>${esc(path)}</code></a>`;
}
export function field(label, value = '', type = 'text', extra = '') {
  return `<label class="sb-field"><span>${esc(label)}</span><input class="sb-input" type="${esc(type)}" value="${esc(value)}" ${extra}></label>`;
}
export function toggle(label, checked = false, disabled = false) {
  return `<label class="sb-toggle-label"><span>${esc(label)}</span><input type="checkbox" class="sb-toggle" ${checked ? 'checked' : ''} ${disabled ? 'disabled' : ''}></label>`;
}
