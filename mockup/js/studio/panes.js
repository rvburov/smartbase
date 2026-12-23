/* Разделители в пределах окна SmartBase. Все размеры хранятся в пикселях
   макета, независимо от масштаба страницы. */
export function startPanes() {
  const root = document.getElementById('prototype-root');
  const storage = 'smartbase-pane-sizes-v1';
  const labels = {
    side:'Ширина боковой панели',
    record:'Ширина карточки записи', properties:'Высота списка свойств',
    guide:'Ширина оглавления', allday:'Высота событий на весь день'
  };
  const verticalMove = key => key === 'properties' || key === 'allday';
  const direction = key => key === 'record' || key === 'guide' ? -1 : 1;
  const sizes = {};
  // В выгруженном HTML приоритет имеет сохраненная раскладка.
  try {
    const saved = JSON.parse(root.dataset.panelSizes || localStorage.getItem(storage) || '{}');
    for (const key of Object.keys(labels)) if (Number.isFinite(saved[key])) sizes[key] = saved[key];
  } catch {}
  function persist() {
    root.dataset.panelSizes = JSON.stringify(sizes);
    try { localStorage.setItem(storage,root.dataset.panelSizes); } catch {}
  }
  root.dataset.panelSizes = JSON.stringify(sizes);
  let stage, screen, expanded, drag, ranges;
  const observer = new ResizeObserver(layout);
  function separator(key, target) {
    const grip = document.createElement('div');
    grip.className = 'pane-handle';
    grip.dataset.split = key;
    grip.tabIndex = 0;
    grip.setAttribute('role','separator');
    grip.setAttribute('aria-label',labels[key]);
    grip.setAttribute('aria-orientation',verticalMove(key) ? 'horizontal' : 'vertical');
    grip.setAttribute('aria-controls',target.id ||= 'pane-'+key);
    grip.title = labels[key] + ' · Перетащите или используйте стрелки. Двойной щелчок для сброса';
    return grip;
  }
  function group(parent,name,nodes) {
    const part = document.createElement('div');
    part.className = name;
    parent.insertBefore(part,nodes[0]);
    part.append(...nodes);
    return part;
  }
  function mount() {
    const next = root.querySelector(':scope > .sb-window > .sb-stage[data-view]');
    const body = next?.querySelector('.sb-main > .sb-screen');
    const full = body?.classList.contains('sb-record-expanded');
    if (stage === next && screen === body && expanded === full) return;
    if (drag) finish(true);
    if (stage !== next) {
      observer.disconnect();
      stage = next;
      if (stage) {
        stage.classList.add('sb-panes');
        const rail = stage.querySelector('.sb-activity');
        const side = stage.querySelector('.sb-sidebar');
        const navigation = group(stage,'pane-navigation',[rail,side]);
        navigation.after(separator('side',side));
        observer.observe(stage);
      }
    }
    expanded = full;
    if (screen !== body) {
      screen = body;
      if (!screen) return;
      const record = screen.querySelector('.sb-record-pane');
      if (record) {
        record.before(separator('record',record));
        const props = group(record,'pane-details',[record.querySelector('.sb-screen-navbar'),record.querySelector('.sb-record-properties')]);
        group(record,'pane-description',[record.querySelector('.sb-record-description'),record.querySelector('.sb-record-footer')]);
        record.querySelector('.sb-record-divider').replaceWith(separator('properties',props));
      }
      const toc = screen.querySelector('.sb-settings-guide-toc');
      if (toc) screen.querySelector('.sb-guide-grip').replaceWith(separator('guide',toc));
      const day = screen.querySelector('.sb-week-all-day,.sb-extra-all-day');
      if (day) {
        day.querySelector('.sb-extra-all-day-grip')?.remove();
        day.after(separator('allday',day));
      }
    }
    layout();
  }
  function layout() {
    if (!stage || !screen) return;
    const css = getComputedStyle(stage);
    const width = stage.clientWidth - parseFloat(css.paddingInlineStart) - parseFloat(css.paddingInlineEnd);
    const height = stage.clientHeight - parseFloat(css.paddingBlockStart) - parseFloat(css.paddingBlockEnd);
    const gap = parseFloat(css.getPropertyValue('--gap'));
    const sidebar = !stage.classList.contains('sidebar-hidden');
    const hasRecord = !expanded && screen.classList.contains('sb-record-open');
    const hasGuide = screen.classList.contains('sb-guide-screen');
    const minMain = hasRecord ? 400 + gap + 332 : hasGuide ? 440 + gap + 205 :
      screen.matches('.sb-tasks-screen,.sb-calendar-screen') ? 824 : 706;
    ranges = {};
    function size(key, initial, min, max) {
      max = Math.max(min,Math.floor(max));
      const value = Math.min(max,Math.max(min,Math.round(sizes[key] ?? initial)));
      ranges[key] = {min,max,value};
      stage.style.setProperty('--pane-'+key,value+'px');
      const grip = stage.querySelector('[data-split="'+key+'"]');
      if (grip) {
        grip.setAttribute('aria-valuemin',min);
        grip.setAttribute('aria-valuemax',max);
        grip.setAttribute('aria-valuenow',value);
        grip.setAttribute('aria-valuetext',value+' пикс.');
      }
      return value;
    }
    const available = width - parseFloat(css.getPropertyValue('--pane-rail')) - gap;
    const originalSide = parseFloat(css.getPropertyValue('--prototype-sidebar-width')) || 252;
    const side = size('side',originalSide,200,Math.min(480,available-minMain));
    const main = available - (sidebar ? side : 0);
    if (hasRecord) size('record',384,332,Math.min(840,main-gap-400));
    if (screen.classList.contains('sb-record-open')) size('properties',(height-gap)/2,177,height-gap-190);
    if (hasGuide) size('guide',280,205,Math.min(520,main-gap-440));
    if (screen.querySelector('[data-split="allday"]')) size('allday',40,36,Math.min(350,height-300));
  }
  function change(key,value) {
    const {min,max} = ranges[key];
    if (value == null) delete sizes[key];
    else sizes[key] = Math.round(Math.max(min,Math.min(max,value)));
    layout();
  }
  function finish(cancel) {
    if (!drag) return;
    const {grip,id,key,previous} = drag;
    drag = null;
    delete grip.dataset.dragging;
    if (grip.hasPointerCapture(id)) grip.releasePointerCapture(id);
    if (cancel) change(key,previous);
    else persist();
  }
  const coordinate = (event,key) => verticalMove(key) ? event.clientY : event.clientX;
  root.addEventListener('pointerdown',event => {
    const grip = event.target.closest('[data-split]');
    if (!grip || drag || event.button !== 0 || !event.isPrimary) return;
    const key = grip.dataset.split;
    const scale = stage.getBoundingClientRect().width / stage.offsetWidth;
    drag = {grip,key,scale,id:event.pointerId,start:coordinate(event,key),value:ranges[key].value,previous:sizes[key]};
    grip.setPointerCapture(drag.id);
    grip.dataset.dragging = '';
    // Ручка, взятая мышью, получает фокус для стрелок, но рамку фокуса не показывает (panes.css).
    grip.dataset.pointer = '';
    grip.focus({preventScroll:true});
    event.preventDefault();
  });
  root.addEventListener('pointermove',event => {
    if (drag?.id !== event.pointerId) return;
    const {key,start,value,scale} = drag;
    const delta = (coordinate(event,key)-start) / scale;
    if (delta || sizes[key] !== drag.previous) change(key,value+direction(key)*delta);
  });
  for (const name of ['pointerup','pointercancel','lostpointercapture']) {
    root.addEventListener(name,e => { if (drag?.id === e.pointerId) finish(name!=='pointerup'); });
  }
  root.addEventListener('dblclick',event => {
    const key = event.target.closest('[data-split]')?.dataset.split;
    if (!key) return;
    event.preventDefault();
    change(key,null);
    persist();
  });
  // Клавиатура возвращает рамку фокуса; ушедший фокус ее сбрасывает.
  root.addEventListener('focusout',event => { if (event.target.dataset?.split) delete event.target.dataset.pointer; });
  root.addEventListener('keydown',event => {
    if (drag && event.key === 'Escape') { event.preventDefault(); finish(true); return; }
    const key = event.target.dataset.split;
    if (!key || drag) return;
    delete event.target.dataset.pointer;
    const {min,max,value} = ranges[key];
    const [less,more] = verticalMove(key) ? ['ArrowUp','ArrowDown'] : ['ArrowLeft','ArrowRight'];
    const step = direction(key) * (event.shiftKey ? 32 : 8);
    const commands = {[less]:value-step,[more]:value+step,Home:min,End:max,Enter:null};
    if (!Object.hasOwn(commands,event.key)) return;
    event.preventDefault();
    change(key,commands[event.key]);
    persist();
  });
  window.addEventListener('blur',() => finish(true));
  new MutationObserver(mount).observe(root,{childList:true,subtree:true,attributes:true,attributeFilter:['class']});
  mount();
}
