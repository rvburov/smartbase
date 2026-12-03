import { tokens } from './tokens.js';
import { icon } from './icons.js';
import { esc, sourceLink } from './ui.js';
import * as screens from './screens.js';
import { dialogCatalog, renderDialog, bindDialog } from './windows.js';
import { foundationCatalog, renderFoundation } from './catalog.js';

const $ = id => document.getElementById(id);
const modules = [
  ['calendar','Календарь','IconCalendarDate'], ['tasks','Задачи','IconSquareCheck'],
  ['constructor','Конструктор базы данных','IconDatabaseCheck'], ['extensions','Расширения','IconBlocks'],
  ['profile','Профиль','IconUser'], ['settings','Настройки','IconSettings'],
];
const primaryScreens = [
  {id:'constructor',title:'Конструктор: таблица',source:'Views/ConstructorDb/ConstructorControllerView.axaml'},
  {id:'constructor-record',title:'Конструктор: панель записи',source:'Views/ConstructorDb/RecordPageView.axaml'},
  {id:'calendar',title:'Календарь: месяц',source:'Views/ConstructorDb/Calendar/CalendarControllerView.axaml'},
  {id:'calendar-week',title:'Календарь: неделя',source:'Views/ConstructorDb/Calendar/CalendarControllerView.axaml'},
  {id:'tasks',title:'Задачи',source:'Views/Tasks/TasksControllerView.axaml'},
  {id:'settings',title:'Настройки: общее',source:'Views/Settings/SettingsView.axaml'},
  {id:'settings-appearance',title:'Настройки: оформление',source:'Views/Settings/SettingsView.axaml'},
  {id:'profile',title:'Профиль: общие данные',source:'Views/Profile/ProfileView.axaml'},
  {id:'extensions',title:'Расширения',source:'Views/Extensions/ExtensionsView.axaml'},
];
const screenCatalog = screens.screenCatalog || primaryScreens;
const state = { key:'screen/constructor', scale:'fit', sidebar:true, modalReturn:null, edits:{}, restoring:false, rendering:false, viewDispose:null, modalDispose:null };

function fields(root) { return [...root.querySelectorAll('input,select,textarea,[contenteditable="true"]')].filter(element=>!['password','file'].includes(element.type)&&!element.matches('[data-secret],[data-control="FreeTextBox"],[data-sb-calendar-view],[data-navigation]')); }
function fieldKey(element,index) { return element.id?'id:'+element.id:element.dataset.control?'control:'+element.dataset.control:element.name?'name:'+element.name:'index:'+index; }
function remember() {
  if(state.restoring||state.rendering)return;
  state.edits[state.key]=fields($('prototype-root')).map((element,index)=>({
    key:fieldKey(element,index),tag:element.tagName,type:element.type,
    value:element.isContentEditable?element.textContent:element.value,
    checked:element.checked,
  }));
}
function restore() {
  const snapshot=state.edits[state.key];if(!snapshot)return;
  state.restoring=true;
  try {
    // Сначала списки: выбранный тип может создавать дополнительные поля формы.
    for(const selectPass of [true,false]) {
      const available=new Map(fields($('prototype-root')).map((element,index)=>[fieldKey(element,index),element]));
      for(const item of snapshot) {
        if((item.tag==='SELECT')!==selectPass)continue;
        const element=available.get(item.key);if(!element||element.tagName!==item.tag)continue;
        if(element.isContentEditable)element.textContent=item.value;
        else {element.value=item.value;if(item.checked!==undefined)element.checked=item.checked;}
        if(element.tagName==='SELECT'||['checkbox','radio','range'].includes(element.type))element.dispatchEvent(new Event('change',{bubbles:true}));
        else element.dispatchEvent(new Event('input',{bubbles:true}));
      }
    }
  } finally {state.restoring=false;}
}

function entries() {
  return [
    ...screenCatalog.map(item => ({...item,key:'screen/'+item.id,kind:'screen'})),
    ...dialogCatalog.map(item => ({...item,key:'dialog/'+item.id,kind:'dialog'})),
    ...foundationCatalog.map(item => ({...item,key:'foundation/'+item.id,kind:'foundation'})),
  ];
}
function entryFor(key) { return entries().find(entry => entry.key === key); }
function moduleFor(name) { return name.startsWith('settings')?'settings':name.startsWith('profile')?'profile':name.startsWith('calendar')?'calendar':name.startsWith('constructor')?'constructor':name.startsWith('extensions')?'extensions':name; }
function activity(name) {
  const active=moduleFor(name);
  const item=([key,label,path]) => `<button type="button" class="sb-activity-button ${key===active?'active':''}" data-module="${key}" aria-label="${esc(label)}" title="${esc(label)}" ${key===active?'aria-current="page"':''}>${icon(path,32,'bold')}</button>`;
  return `<nav class="sb-activity" aria-label="Разделы программы" data-source="Controls/Components/ActivityBar.axaml"><div class="sb-activity-top"><button type="button" class="sb-activity-button" data-action="toggle-sidebar" aria-label="Сайдбар" title="Сайдбар" aria-pressed="${state.sidebar}">${icon(state.sidebar?'IconPanelClose':'IconPanelOpen',32,'bold')}</button><div class="sb-activity-rule"></div>${modules.slice(0,4).map(item).join('')}</div><div class="sb-activity-bottom">${modules.slice(4).map(item).join('')}</div></nav>`;
}
function source(entry) {
  const files = [...new Set(['Views/MainWindow.axaml',entry.source].filter(Boolean))];
  $('source-info').innerHTML = `<p><strong>HTML/CSS-макет:</strong> отдельные DOM-элементы, поля и кнопки. Файлы макета: <code>mockup/js/screens.js</code>, <code>mockup/js/dialogs.js</code>, <code>mockup/styles/</code>.</p><p>Разметка программы: ${files.map(sourceLink).join(' · ')}</p>${entry.caller?`<p>Место вызова: <code>${esc(entry.caller)}</code></p>`:''}${entry.context?`<p>${esc(entry.context)}</p>`:''}<p>Шрифты: ${esc(tokens.values.FontFamilyBase)}. Системная рамка ОС в макет не входит.</p><details><summary>Ресурсы и SHA-256</summary>${Object.entries(tokens.sourceHashes||{}).map(([name,sha])=>`<p>${sourceLink(name)}<br><code>${esc(sha)}</code></p>`).join('')}</details>`;
}
function fillPicker() {
  const groups=[['screen','Разделы'],['dialog','Окна'],['foundation','Система дизайна']];
  $('view-picker').innerHTML=groups.map(([kind,title])=>`<optgroup label="${title}">${entries().filter(entry=>entry.kind===kind).map(entry=>`<option value="${esc(entry.key)}">${esc(entry.title)}</option>`).join('')}</optgroup>`).join('');
}
function fit() {
  const root=$('prototype-root');
  const element=root.firstElementChild;
  if(!element)return;
  const width=element.offsetWidth, height=element.offsetHeight;
  const available=$('stage-viewport').clientWidth;
  const scale=state.scale==='fit'?Math.min(1,Math.max(.1,available/width)):Number(state.scale);
  root.style.transform=`scale(${scale})`;
  $('stage-sizer').style.width=Math.ceil(width*scale)+'px';
  $('stage-sizer').style.height=Math.ceil(height*scale)+'px';
  $('view-size').textContent=`${width} × ${height} · ${Math.round(scale*100)}%`;
}
function render() {
  // Удаление сфокусированного поля может синхронно послать change от старого DOM.
  // В этот момент новый экран уже выбран, а его правки еще не восстановлены.
  state.rendering=true;
  try {
  if(typeof state.viewDispose==='function')state.viewDispose();
  state.viewDispose=null;
  let entry=entryFor(state.key);
  if(!entry){state.key='screen/constructor';entry=entryFor(state.key);}
  const root=$('prototype-root');
  if(entry.kind==='screen') {
    root.innerHTML=`<div class="sb-stage ${state.sidebar?'':'sidebar-hidden'}" data-view="${esc(entry.id)}" data-source="Views/MainWindow.axaml">${activity(entry.id)}<div class="sb-divider"></div><aside class="sb-sidebar">${screens.renderSidebar(entry.id)}</aside><section class="sb-main">${screens.renderScreen(entry.id)}</section><div class="sb-resize-grip" data-action="resize-sidebar" aria-label="Ширина боковой панели"><i></i><i></i><i></i></div></div>`;
    state.viewDispose=screens.bindScreen?.(root.querySelector('.sb-main'),entry.id);
  } else if(entry.kind==='dialog') {
    root.innerHTML=renderDialog(entry.id);
    state.viewDispose=bindDialog(root,entry.id);
  } else root.innerHTML=renderFoundation(entry.id);
  restore();
  $('view-title').textContent=entry.title;
  if(entryFor(state.key))$('view-picker').value=state.key;
  document.body.dataset.initialView=state.key;
  source(entry);
  requestAnimationFrame(fit);
  } finally {state.rendering=false;}
}
function navigate(key) { if(key===state.key)return;remember();state.key=key;location.hash='#/'+key;render(); }
function closeModal() {
  if(typeof state.modalDispose==='function')state.modalDispose();
  state.modalDispose=null;
  $('modal-layer').hidden=true;
  $('modal-layer').replaceChildren();
  state.modalReturn?.focus(); state.modalReturn=null;
}
function openDialog(id,trigger) {
  const entry=dialogCatalog.find(item=>item.id===id);
  if(!entry){status('Окно '+id+' не входит в подтвержденные сценарии макета.');return;}
  state.modalReturn=trigger||document.activeElement;
  if(typeof state.modalDispose==='function')state.modalDispose();
  const layer=$('modal-layer');
  layer.innerHTML=`<div class="modal-wrapper" role="dialog" aria-modal="true" aria-label="${esc(entry.title)}"><div class="modal-caption"><strong>${esc(entry.title)}</strong><button type="button" data-dialog-close aria-label="Закрыть окно">Закрыть ×</button></div>${renderDialog(id)}</div>`;
  const form=layer.querySelector('.sb-dialog');
  form.setAttribute('aria-label',entry.title);
  layer.hidden=false;
  state.modalDispose=bindDialog(layer,id);
  (form.querySelector('input,select,textarea,button')||layer.querySelector('button')).focus();
}
function status(message) { $('workbench-status').textContent=String(message||''); }
function applyCSS() { $('design-overrides').textContent=$('css-source').value;requestAnimationFrame(fit);status('CSS применен к макету.'); }
async function saveHTML() {
  applyCSS();
  remember();
  const clone=document.documentElement.cloneNode(true);
  const script=clone.querySelector('#prototype-script');
  const liveScript=$('prototype-script');
  if(liveScript.src){script.removeAttribute('src');script.textContent=await fetch(liveScript.src).then(response=>{if(!response.ok)throw new Error('Не загружен JS макета');return response.text();});}
  for(const link of [...clone.querySelectorAll('link[rel="stylesheet"]')]) {
    const style=document.createElement('style');
    style.textContent=await fetch(link.href).then(response=>{if(!response.ok)throw new Error('Не загружены стили макета');return response.text();});
    link.replaceWith(style);
  }
  clone.querySelector('#prototype-root').replaceChildren();
  clone.querySelector('#modal-layer').replaceChildren();clone.querySelector('#modal-layer').hidden=true;
  clone.querySelector('#css-source').textContent=$('css-source').value;
  clone.querySelector('#prototype-edits').textContent=JSON.stringify(state.edits).replace(/</g,'\\u003c');
  clone.querySelector('#workbench-status').textContent='';
  for(const element of clone.querySelectorAll('script'))element.textContent=element.textContent.replace(/<\/script/gi,'<\\/script');
  for(const element of clone.querySelectorAll('style'))element.textContent=element.textContent.replace(/<\/style/gi,'<\\/style');
  const html='<!doctype html>\n'+clone.outerHTML;
  const url=URL.createObjectURL(new Blob([html],{type:'text/html;charset=utf-8'}));
  const anchor=document.createElement('a');anchor.href=url;anchor.download='SmartBase-HTML-mockup.html';anchor.click();
  setTimeout(()=>URL.revokeObjectURL(url),1000);
  status('Самостоятельный HTML сохранен с CSS-правками.');
}
function init() {
  fillPicker();
  try {state.edits=JSON.parse($('prototype-edits').textContent)||{};}catch{state.edits={};}
  const initial=location.hash.replace(/^#\/?/,'');
  state.key=initial||document.body.dataset.initialView||'screen/constructor';
  $('css-source').value=$('design-overrides').textContent;
  $('view-picker').addEventListener('change',event=>navigate(event.target.value));
  $('scale-picker').addEventListener('change',event=>{state.scale=event.target.value;fit();});
  $('toggle-editor').addEventListener('click',()=>{const show=$('css-editor').hidden;$('css-editor').hidden=!show;$('toggle-editor').setAttribute('aria-expanded',String(show));fit();});
  $('apply-css').addEventListener('click',applyCSS);
  $('reset-css').addEventListener('click',()=>{$('css-source').value='';applyCSS();});
  $('export-prototype').addEventListener('click',()=>saveHTML().catch(error=>status(error.message)));
  $('show-source').addEventListener('click',()=>{const show=$('source-info').hidden;$('source-info').hidden=!show;$('show-source').setAttribute('aria-expanded',String(show));});
  document.addEventListener('click',event=>{
    const target=event.target instanceof Element?event.target:null;if(!target)return;
    const dialog=target.closest('button[data-dialog],a[data-dialog]');if(dialog){event.preventDefault();openDialog(dialog.dataset.dialog,dialog);return;}
    const module=target.closest('button[data-module]');if(module){navigate('screen/'+module.dataset.module);return;}
    const view=target.closest('button[data-view],a[data-view]');if(view){event.preventDefault();navigate(view.dataset.view.includes('/')?view.dataset.view:'screen/'+view.dataset.view);return;}
    const action=target.closest('[data-action]');
    if(action?.dataset.action==='toggle-sidebar'){state.sidebar=!state.sidebar;render();}
    if(target.closest('[data-dialog-close]'))closeModal();
    if(target===$('modal-layer'))closeModal();
  });
  document.addEventListener('dialog:close',()=>{if(!$('modal-layer').hidden)closeModal();else status('Действие выполнено только в макете.');});
  document.addEventListener('dialog:submit',()=>{if(!$('modal-layer').hidden)closeModal();status('Изменения показаны только в макете.');});
  document.addEventListener('dialog:operation',()=>status('Демонстрация действия в макете. Рабочие операции выполняются в приложении.'));
  document.addEventListener('prototype:status',event=>status(event.detail?.message??event.detail));
  let sidebarDrag=null;
  document.addEventListener('pointerdown',event=>{
    const grip=event.target instanceof Element&&event.target.closest('.sb-resize-grip');
    if(!grip||event.button!==0)return;
    const stage=grip.closest('.sb-stage');
    sidebarDrag={stage,grip,x:event.clientX,width:stage.querySelector('.sb-sidebar').offsetWidth,scale:stage.getBoundingClientRect().width/stage.offsetWidth};
    grip.setPointerCapture(event.pointerId);event.preventDefault();
  });
  document.addEventListener('pointermove',event=>{
    if(!sidebarDrag)return;
    const width=Math.round(Math.min(500,Math.max(180,sidebarDrag.width+(event.clientX-sidebarDrag.x)/sidebarDrag.scale)));
    sidebarDrag.current=width;sidebarDrag.stage.style.setProperty('--prototype-sidebar-width',width+'px');
  });
  const finishSidebar=()=>{
    if(!sidebarDrag)return;
    const drag=sidebarDrag;sidebarDrag=null;
    if(drag.current){$('css-source').value+='\n.sb-stage { --prototype-sidebar-width: '+drag.current+'px; }';applyCSS();}
    drag.stage.style.removeProperty('--prototype-sidebar-width');
  };
  document.addEventListener('pointerup',finishSidebar);
  document.addEventListener('pointercancel',finishSidebar);
  document.addEventListener('keydown',event=>{
    if($('modal-layer').hidden)return;
    if(event.key==='Escape'){event.preventDefault();closeModal();}
    if(event.key==='Tab'){
      const focusable=[...$('modal-layer').querySelectorAll('button,input,select,textarea,a[href],[tabindex="0"]')].filter(element=>!element.disabled&&element.getClientRects().length);
      const index=focusable.indexOf(document.activeElement);
      if(event.shiftKey&&index<=0){focusable.at(-1)?.focus();event.preventDefault();}
      else if(!event.shiftKey&&(index<0||index===focusable.length-1)){focusable[0]?.focus();event.preventDefault();}
    }
  });
  document.addEventListener('change',event=>{
    const key=event.target.dataset?.colorToken;if(!key)return;
    const property='--'+key.replace(/([a-z0-9])([A-Z])/g,'$1-$2').toLowerCase();
    $('css-source').value+='\n:root { '+property+': '+event.target.value+'; }';applyCSS();
  });
  document.addEventListener('input',event=>{if($('prototype-root').contains(event.target))remember();});
  document.addEventListener('change',event=>{if($('prototype-root').contains(event.target))remember();});
  window.addEventListener('hashchange',()=>{const key=location.hash.replace(/^#\/?/,'');if(key&&key!==state.key){remember();state.key=key;render();}});
  const observer=new ResizeObserver(fit);
  observer.observe($('stage-viewport'));
  observer.observe($('prototype-root'));
  render();
}
if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',init,{once:true});else init();
