// Масштаб интерфейса программы: «Настройки → Оформление → Уровень масштабирования», кнопки на полосе
// заголовка и Ctrl + Plus, Ctrl + Minus, Ctrl + Shift + 0. В программе это LayoutTransformControl
// ScaleHost в Views/MainWindow.axaml: 70…130 %, шаг 10. Полоса заголовка в масштаб не входит.
export const zoomLimits = Object.freeze({ min: 70, max: 130, step: 10, standard: 100 });
let current = zoomLimits.standard;
const listeners = new Set();

export const appZoom = () => current;
export function setAppZoom(value) {
  const { min, max, step } = zoomLimits;
  const next = Math.min(max, Math.max(min, Math.round(Number(value) / step) * step));
  if (!Number.isFinite(next) || next === current) return current;
  current = next;
  for (const listener of [...listeners]) listener(current);
  return current;
}
export const stepAppZoom = direction => setAppZoom(current + Math.sign(direction) * zoomLimits.step);
export function onAppZoom(listener) {
  listeners.add(listener);
  return () => listeners.delete(listener);
}
