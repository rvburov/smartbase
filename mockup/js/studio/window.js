// Рамка окна вокруг макета (Windows или macOS), окно запуска и переключатель темы.
// Над экраном программы рамка рисует только кнопки окна: заголовок — полоса программы (js/titlebar.js).
export function startWindow() {
  const $ = id => document.getElementById(id);
  function initWindow() {
    const doc = document.documentElement, theme = $('theme-toggle');
    const surface = $('surface'), viewport = $('stage-viewport'), picker = $('view-picker');
    const opener = $('window-open'), maximize = $('window-max');
    const startup = $('startup'), back = $('startup-back'), track = $('startup-track');
    let previous = 'screen/constructor', frame, timer;
    function syncTheme() {
      const dark = doc.dataset.theme === 'dark';
      theme.setAttribute('aria-checked', String(dark));
      theme.setAttribute('aria-label','Темная тема');
      theme.title = dark ? 'Включить светлую тему' : 'Включить темную тему';
    }
    theme.onclick = () => {
      doc.dataset.theme = doc.dataset.theme === 'dark' ? 'light' : 'dark';
      try { localStorage.setItem('smartbase-preview-theme', doc.dataset.theme); } catch {}
      syncTheme();
    };
    syncTheme();

    // Система окна: в Windows кнопки справа — свернуть, развернуть, закрыть; в macOS слева — закрыть,
    // свернуть, развернуть. Порядок в DOM меняется вместе с видом, чтобы Tab шел так же, как глаз.
    const osSwitch = $('os-switch'), captionBar = $('window-caption');
    function syncOs() {
      for (const button of osSwitch.querySelectorAll('[data-os]')) {
        const current = button.dataset.os === doc.dataset.os;
        button.setAttribute('aria-checked', String(current));
        button.tabIndex = current ? 0 : -1;
      }
      if (doc.dataset.os === 'mac') captionBar.prepend($('window-close'), $('window-min'), maximize);
      else captionBar.append($('window-min'), maximize, $('window-close'));
    }
    function chooseOs(os) {
      if (os === doc.dataset.os) return;
      doc.dataset.os = os;
      try { localStorage.setItem('smartbase-preview-os', os); } catch {}
      syncOs();
    }
    osSwitch.onclick = event => { const button = event.target.closest('[data-os]'); if (button) chooseOs(button.dataset.os); };
    osSwitch.onkeydown = event => {
      if (!['ArrowLeft','ArrowRight','ArrowUp','ArrowDown','Home','End'].includes(event.key)) return;
      event.preventDefault();
      const os = event.key === 'Home' ? 'windows' : event.key === 'End' ? 'mac' : doc.dataset.os === 'mac' ? 'windows' : 'mac';
      chooseOs(os);
      osSwitch.querySelector(`[data-os="${os}"]`).focus();
    };
    syncOs();

    // Окно поверх макета шире страницы уменьшается целиком.
    const layer = $('modal-layer');
    function resizeDialog() {
      const modal = layer.querySelector('.modal-wrapper');
      if (modal) modal.style.zoom = Math.min(1, (innerWidth - 40) / modal.offsetWidth);
    }
    new MutationObserver(resizeDialog).observe(layer, {childList:true, attributes:true, attributeFilter:['hidden']});
    window.addEventListener('resize', resizeDialog);

    function state(next) {
      clearTimeout(timer);
      cancelAnimationFrame(frame);
      surface.dataset.state = next;
      viewport.inert = next !== 'open';
      startup.hidden = next !== 'loading';
      opener.hidden = next !== 'minimized' && next !== 'closed';
      if (!opener.hidden) {
        opener.lastElementChild.textContent = next === 'minimized' ? 'Восстановить SmartBase' : 'Открыть SmartBase';
        opener.focus({preventScroll:true});
      }
    }
    function show() { state('open'); }
    function launch(manual = false) {
      state('loading');
      back.hidden = !manual;
      const reduced = matchMedia('(prefers-reduced-motion: reduce)').matches;
      const start = performance.now(), duration = manual ? 2100 : 1350;
      let last = -1;
      function tick() {
        const t = Math.min(1, (performance.now() - start) / duration);
        const progress = reduced ? 100 : Math.floor(100 * (1 - Math.pow(1 - t, 1.24)));
        if (last !== progress) {
          $('startup-status').textContent = progress < 12 ? 'Подготовка…' :
            progress < 85 ? 'Открытие базы данных…' : 'Запуск интерфейса…';
          track.setAttribute('aria-valuenow', progress);
          track.firstElementChild.style.width = progress + '%';
          $('startup-percent').textContent = progress + '%';
          last = progress;
        }
        if (progress < 100) frame = requestAnimationFrame(tick);
        else if (!manual) timer = setTimeout(show, reduced ? 600 : 520);
      }
      tick();
      if (manual) back.focus({preventScroll:true});
    }
    new ResizeObserver(([entry]) => {
      const {width, height} = entry.contentRect;
      startup.style.setProperty('--splash-scale', Math.max(.1, Math.min(1,width/460,(height-84)/230)));
    }).observe(surface);
    $('replay-startup').onclick = () => {
      if (!$('info-panel').hidden) $('show-source').click();
      launch(true);
    };
    back.onclick = show;
    $('splash').onclick = show;
    document.addEventListener('keydown', e => {
      if (e.key === 'Escape' && !startup.hidden && $('library').hidden) {
        e.preventDefault();
        show();
      }
    }, true);
    function caption() {
      const dialog = picker.value.startsWith('dialog/');
      if (!dialog) previous = picker.value;
      const name = ['dialog/import-standard','dialog/export-standard'].includes(picker.value)
        ? 'Импорт/Экспорт' : $('view-title').textContent;
      $('window-title').textContent = dialog ? name : 'SmartBase';
      $('window-min').hidden = maximize.hidden = dialog;
    }
    new MutationObserver(() => { caption(); show(); }).observe($('view-title'), {childList:true});
    picker.addEventListener('change', show);
    $('window-min').onclick = () => state('minimized');
    $('window-close').onclick = () => {
      if (picker.value.startsWith('dialog/')) {
        picker.value = previous;
        picker.dispatchEvent(new Event('change', {bubbles:true}));
      } else {
        if (document.body.classList.contains('presenting')) $('return-tools').click();
        state('closed');
      }
    };
    opener.onclick = () => surface.dataset.state === 'closed' ? launch() : show();
    const expanded = () => document.body.classList.contains('presenting');
    maximize.onclick = () => $(expanded() ? 'return-tools' : 'present').click();
    $('window-caption').ondblclick = event => {
      if (!maximize.hidden && !event.target.closest('button')) maximize.click();
    };
    function maxLabel() {
      maximize.title = expanded() ? 'Восстановить размер' : 'Развернуть';
      maximize.setAttribute('aria-label', maximize.title);
      maximize.querySelector('path').setAttribute('d', expanded() ?
        'M2.5 2.5v-2h7v7h-2M.5 2.5h7v7h-7z' : 'M.5 .5h9v9h-9z');
    }
    new MutationObserver(maxLabel).observe(document.body, {attributes:true, attributeFilter:['class']});
    maxLabel();
    caption();
    launch(new URLSearchParams(location.search).get('startup') === '1');
  }
  initWindow();
}
