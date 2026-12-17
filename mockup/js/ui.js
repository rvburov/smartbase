import { icon, icons } from './icons.js';
export { icon };
export const esc = value => String(value ?? '').replace(/[&<>"']/g, character => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[character]));
// Шеврон ComboBox: своя геометрия шаблона Assets/Styles/ComboBoxTheme.axaml (PathIcon 12×12,
// заливка, Stretch=Uniform), а не иконка IconChevronDown. Геометрию выгружает sync-tokens.py,
// viewBox — ее границы. Цвет — токен --combo-glyph.
export const comboGlyph = () => `<svg class="icon sb-combo-glyph" width="12" height="12" viewBox="19 486 2010 1095" fill="currentColor" aria-hidden="true" focusable="false" data-icon-resource="ComboBoxDropDownGlyph"><path d="${icons.ComboBoxDropDownGlyph}"/></svg>`;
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
