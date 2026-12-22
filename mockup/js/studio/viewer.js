// Страница просмотра: каталог экранов, листание, масштаб, скрытие панелей, горячие клавиши.
// Запускается из js/app.js после первой отрисовки экрана.
export function startViewer() {
  const $ = id => document.getElementById(id);
  const paths = {
    sun:'M16.5 12a4.5 4.5 0 1 0-9 0 4.5 4.5 0 0 0 9 0ZM12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.4 1.4m11.2 11.2L19 19M5 19l1.4-1.4M17.6 6.4 19 5',
    moon:'M20.8 14.1A9 9 0 0 1 9.9 3.2a9 9 0 1 0 10.9 10.9Z',
    play:'M5 3.8v16.4L20 12Z',
    grid:'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
    down:'m6 9 6 6 6-6', left:'m15 5-7 7 7 7', right:'m9 5 7 7-7 7',
    minus:'M5 12h14', plus:'M5 12h14M12 5v14', close:'M6 6l12 12M18 6 6 18',
    fit:'M3 8V4h4m10 0h4v4M3 16v4h4m10 0h4v-4M7 9h10v6H7z',
    expand:'M3 9V3h6m6 0h6v6M3 15v6h6m6 0h6v-6',
    collapse:'M9 3v6H3m12-6v6h6M3 15h6v6m6 0v-6h6',
    info:'M12 21a9 9 0 1 0 0-18 9 9 0 1 0 0 18Zm0-10v5m0-9v.3',
    code:'m7 7-5 5 5 5M17 7l5 5-5 5M14 4l-4 16',
    download:'M12 3v12m-5-5 5 5 5-5M4 15v4q0 2 2 2h12q2 0 2-2v-4',
    search:'M17 10a7 7 0 1 0-14 0 7 7 0 1 0 14 0Zm-2 5 6 6',
    check:'M4 12l5 5L20 6', dialog:'M3 5H21V19H3zM3 9h18',
    screen:'M3 4h18v13H3zM12 17v3m-4 0h8', foundation:'M12 2l10 6-10 6L2 8zM2 12l10 6 10-6M2 16l10 6 10-6'
  };
  function glyph(name) {
    return '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="' + paths[name] + '"/></svg>';
  }
  function start() {
    document.querySelectorAll('.studio [data-glyph]').forEach(node => { node.innerHTML = glyph(node.dataset.glyph); });
    const picker = $('view-picker'), scale = $('scale-picker'), root = $('prototype-root');
    const surface = $('surface'), viewport = $('stage-viewport'), popup = $('library'), filter = $('filter');
    const options = Array.from(picker.options);
    const results = $('matches');
    let kind, savedFocus, statusTimer;
    function select(control, value) {
      control.value = value;
      control.dispatchEvent(new Event('change', {bubbles:true}));
    }
    function go(index) {
      const option = options[index];
      if (option) select(picker, option.value);
    }
    function update() {
      const index = picker.selectedIndex;
      $('position').innerHTML = (index + 1) + '<span> / ' + options.length + '</span>';
      $('prev').disabled = index === 0;
      $('next').disabled = index === options.length - 1;
      document.title = $('view-title').textContent + ' · SmartBase';
      surface.scrollTo(0,0);
      size();
    }
    function displayOptions() {
      const query = filter.value.trim().toLocaleLowerCase('ru');
      $('kinds').hidden = Boolean(query);
      for (const tab of $('kinds').children) tab.setAttribute('aria-pressed', String(tab.dataset.kind === kind));
      results.replaceChildren();
      if (query ? 'запуск приложения окно загрузки заставка smartbase'.includes(query) : kind === 'dialog') {
        const replay = document.createElement('button');
        replay.innerHTML = '<span data-glyph="play">'+glyph('play')+'</span>Запуск приложения';
        replay.dataset.startup = '';
        results.append(replay);
      }
      for (const option of options) {
        const group = option.value.split('/')[0];
        if (query ? !option.text.toLocaleLowerCase('ru').includes(query) : group !== kind) continue;
        const item = document.createElement('button');
        item.dataset.index = option.index;
        item.innerHTML = '<span data-glyph="'+group+'">'+glyph(group)+'</span>';
        item.append(option.text);
        if (option.selected) {
          item.setAttribute('aria-current', 'true');
          item.insertAdjacentHTML('beforeend','<span data-glyph="check">'+glyph('check')+'</span>');
        }
        results.append(item);
      }
      if (!results.childElementCount) results.innerHTML = '<p>Ничего не найдено</p>';
      results.scrollTop = 0;
      if (!query) results.querySelector('[aria-current]')?.scrollIntoView({block:'nearest'});
    }
    function library(open, focus = true) {
      popup.hidden = !open;
      $('browse').setAttribute('aria-expanded',String(open));
      if (open) {
        savedFocus = document.activeElement;
        filter.value = '';
        kind = picker.value.split('/')[0];
        displayOptions();
        filter.focus({preventScroll:true});
      } else {
        results.replaceChildren();
        if (focus) (savedFocus || $('browse')).focus({preventScroll:true});
      }
    }
    $('browse').onclick = $('position').onclick = () => library(popup.hidden);
    $('prev').onclick = () => go(picker.selectedIndex - 1);
    $('next').onclick = () => go(picker.selectedIndex + 1);
    $('kinds').onclick = e => {
      if (!e.target.dataset.kind) return;
      kind = e.target.dataset.kind;
      displayOptions();
    };
    filter.oninput = displayOptions;
    results.onclick = e => {
      const item = e.target.closest('button');
      if (!item) return;
      library(false);
      if (item.hasAttribute('data-startup')) $('replay-startup').click();
      else go(Number(item.dataset.index));
    };
    popup.onkeydown = e => {
      if (e.key === 'Enter' && e.target === filter) {
        results.querySelector('button')?.click();
      } else if (['ArrowDown','ArrowUp'].includes(e.key)) {
        const items = [...results.querySelectorAll('button')];
        const idx = items.indexOf(document.activeElement);
        e.preventDefault();
        if (idx === 0 && e.key === 'ArrowUp') filter.focus();
        else if (items.length) items[idx < 0 ? 0 : (idx + (e.key === 'ArrowDown' ? 1 : -1)) % items.length]?.focus();
      }
    };
    function dismiss(e) {
      if (!popup.hidden && !e.target.closest('.switcher,#position')) library(false, false);
    }
    document.addEventListener('pointerdown',dismiss);
    document.addEventListener('focusin',dismiss);
    // Существующий макет масштабируется по доступной ширине. Ограничиваем ее
    // соотношением сторон, оставляя длинные страницы каталога прокручиваемыми.
    function size() {
      const child = root.firstElementChild;
      if (!child) return;
      const css = getComputedStyle(surface);
      // Внешняя граница остается толщиной 1 CSS-пиксель при любом масштабе содержимого.
      const frame = $('app-window');
      const width = surface.clientWidth - parseFloat(css.paddingLeft) - parseFloat(css.paddingRight)
        - (frame.offsetWidth - frame.clientWidth);
      const height = Math.floor(surface.clientHeight - parseFloat(css.paddingTop) - parseFloat(css.paddingBottom))
        - (frame.offsetHeight - frame.clientHeight);
      // Над экраном программы системного заголовка нет: кнопки окна лежат на ее полосе заголовка.
      const screen = child.matches('.sb-window'), caption = screen ? 0 : $('window-caption').offsetHeight;
      if (document.body.classList.contains('presenting') && screen) {
        const natural = 813 + (child.querySelector('.sb-titlebar')?.offsetHeight || 0);
        const ratio = Math.max(.1, Math.min(1, width/1331, height/natural));
        surface.style.setProperty('--expanded-width', Math.floor(width / ratio) + 'px');
        surface.style.setProperty('--expanded-height', Math.floor(height / ratio) + 'px');
      }
      const w = child.offsetWidth, h = child.offsetHeight + caption;
      const available = child.matches('.sb-catalog') ? width : Math.min(width, w * height / h);
      viewport.style.width = Math.max(1, Math.floor(scale.value === 'fit' ? available : w * Number(scale.value))) + 'px';
      $('fit-view').setAttribute('aria-pressed',String(scale.value === 'fit'));
    }
    const resize = new ResizeObserver(size);
    resize.observe(surface);
    resize.observe(root);
    new MutationObserver(update).observe($('view-title'),{childList:true});
    function zoomLabel() {
      const ratio = root.getBoundingClientRect().width / root.offsetWidth;
      $('app-window').style.setProperty('--caption-scale', ratio || 1);
      $('percent').textContent = Math.round(ratio * 100) + '%';
      $('smaller').disabled = ratio <= .2501;
      $('larger').disabled = ratio >= 1.999;
    }
    new MutationObserver(zoomLabel).observe($('view-size'), {childList:true});
    function step(direction) {
      const value = root.getBoundingClientRect().width / root.offsetWidth;
      const stops = [...scale.options].map(o => Number(o.value)).filter(Number.isFinite);
      const target = (direction < 0 ? stops.reverse() : stops).find(n => (n - value)*direction > .002);
      if (target) select(scale, [...scale.options].find(o => Number(o.value) === target).value);
    }
    scale.addEventListener('change',size);
    $('fit-view').onclick = () => select(scale,'fit');
    $('smaller').onclick = () => step(-1);
    $('larger').onclick = () => step(1);
    function present(show) {
      library(false,false);
      document.body.classList.toggle('presenting', show);
      $('return-tools').hidden = !show;
      if (show) select(scale,'fit');
      (show ? $('return-tools') : $('present')).focus({preventScroll:true});
      size();
    }
    $('present').onclick = () => present(true);
    $('return-tools').onclick = () => present(false);
    $('show-source').addEventListener('click', () => {
      $('info-panel').hidden = $('source-info').hidden;
      if (!$('info-panel').hidden && !$('css-editor').hidden) $('toggle-editor').click();
    });
    $('toggle-editor').addEventListener('click', () => {
      if (!$('css-editor').hidden && !$('info-panel').hidden) $('show-source').click();
    });
    document.querySelectorAll('[data-close]').forEach(b => b.onclick = () => { $(b.dataset.close).click(); $(b.dataset.close).focus(); });
    document.addEventListener('keydown', e => {
      if (!$('modal-layer').hidden || e.defaultPrevented || e.isComposing) return;
      const showing = document.body.classList.contains('presenting');
      if (e.key === 'Escape') {
        if (!popup.hidden) library(false);
        else if (showing) present(false);
        else if (!$('css-editor').hidden) $('toggle-editor').click();
        else if (!$('info-panel').hidden) $('show-source').click();
        return;
      }
      if (e.target.closest('input,textarea,select,[contenteditable=true]') || e.repeat) return;
      if ((e.ctrlKey || e.metaKey) && e.code === 'KeyK' && !showing) {
        e.preventDefault();
        library(true);
      } else if (e.code === 'KeyF' && !e.ctrlKey && !e.metaKey && !e.altKey && popup.hidden) present(!showing);
    });
    new MutationObserver(() => {
      clearTimeout(statusTimer);
      if ($('workbench-status').textContent) statusTimer = setTimeout(() => { $('workbench-status').textContent = ''; }, 3400);
    }).observe($('workbench-status'), {childList:true});
    // Сохраненная копия всегда открывается с доступом к навигации.
    document.body.classList.remove('presenting');
    $('return-tools').hidden = true;
    library(false,false);
    update();
    zoomLabel();
  }
  start();
}
