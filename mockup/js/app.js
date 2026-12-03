(() => {
  'use strict';
  // Просмотрщик читает готовые изображения, интерфейс приложения здесь не строится.
  const groups = [
    { id: 'all', title: 'Все кадры', description: 'Исходные изображения, полученные при отрисовке настоящих контролов приложения.' },
    { id: 'screens', title: 'Экраны приложения', description: 'Кадры действующих разделов SmartBase на демонстрационной базе.' },
    { id: 'windows', title: 'Окна и диалоги', description: 'Клиентская область настоящих окон. Системное оформление окна зависит от операционной системы.' },
    { id: 'components', title: 'Компоненты', description: 'Элементы приложения, созданные из общих ресурсов, стилей и виджетов Avalonia.' },
    { id: 'states', title: 'Состояния', description: 'Настоящие состояния контролов: выбор, фокус, недоступность, ошибка и другие примеры экспорта.' },
  ];
  const state = { manifest: null, items: [], group: 'screens', query: '', zoom: 'fit', openId: null, returnId: null, pendingFocusId: null, visible: [] };
  const esc = value => String(value ?? '').replace(/[&<>"']/g, character => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[character]);
  const normalize = value => String(value ?? '').toLocaleLowerCase('ru-RU').replace(/\u0451/g, 'е').trim();
  const $ = id => document.getElementById(id);
  const groupInfo = id => groups.find(group => group.id === id) || groups[0];
  const dimensions = item => `${item.width} × ${item.height} px`;
  let elements;

  function sourceMarkup(item) {
    const path = String(item.source || 'Источник не указан');
    const commit = String(state.manifest.commit || '');
    if (/^[0-9a-f]{40}$/i.test(commit) && path && !path.startsWith('/') && !path.split('/').includes('..') && !/[\r\n]/.test(path)) {
      const encoded = path.split('/').map(encodeURIComponent).join('/');
      return `<a class="source-path" href="https://github.com/rvburov/smartbase/blob/${commit}/${encoded}" target="_blank" rel="noopener noreferrer"><code>${esc(path)}</code> ↗</a>`;
    }
    return `<span class="source-path"><code>${esc(path)}</code></span>`;
  }

  function validateManifest(manifest) {
    if (!manifest || manifest.schemaVersion !== 1 || !Array.isArray(manifest.items) || !manifest.items.length) throw new Error('В манифесте нет подготовленных кадров.');
    const ids = new Set();
    return manifest.items.map(item => {
      if (!item.id || ids.has(item.id) || !item.title || !Number.isFinite(item.width) || !Number.isFinite(item.height) || item.width <= 0 || item.height <= 0) throw new Error('Манифест содержит некорректное описание кадра.');
      ids.add(item.id);
      const image = String(item.image || '');
      let url;
      if (image.startsWith('data:image/png;base64,')) url = image;
      else {
        if (!image || /^[a-z][a-z\d+.-]*:/i.test(image) || image.startsWith('/') || image.includes('\\')) throw new Error('Кадры должны быть локальными файлами PNG.');
        const manifestUrl = new URL('./native/manifest.json', document.baseURI);
        const resolved = new URL(image, manifestUrl);
        const nativeDirectory = new URL('./', manifestUrl);
        if (resolved.origin !== nativeDirectory.origin || !resolved.pathname.startsWith(nativeDirectory.pathname) || !resolved.pathname.toLowerCase().endsWith('.png')) throw new Error('Путь к кадру выходит за пределы каталога native.');
        url = resolved.href;
      }
      return { ...item, id: String(item.id), source: String(item.source || ''), group: groups.some(group => group.id === item.group && group.id !== 'all') ? item.group : 'components', url };
    });
  }

  function renderContext() {
    const manifest = state.manifest;
    const platform = String(manifest.platform || 'Не указана');
    const os = String(manifest.osDescription || platform);
    const scale = Number.isFinite(manifest.scale) ? `${Math.round(manifest.scale * 100)}%` : String(manifest.scale || 'Не указан');
    const clientArea = manifest.nonClientIncluded === false;
    const platformText = /linux/i.test(`${platform} ${os}`)
      ? 'Для получения кадров Windows выполните экспорт на компьютере с Windows.'
      : 'Кадры показывают отрисовку на указанной платформе.';
    $('capture-context').innerHTML = `<p><strong>Платформа снимков: ${esc(platform)}.</strong> ${esc(platformText)}</p><p>${clientArea ? 'Снята клиентская область. Системная рамка и заголовок операционной системы в PNG не включены.' : 'Состав области захвата указан в данных экспорта.'} При подгонке размера сохраняются цвета и пропорции исходного PNG.</p>`;
    $('capture-context').hidden = false;
    const rows = [
      ['Коммит приложения', manifest.commit || 'Не указан'], ['Платформа', os], ['Среда', manifest.framework || 'Не указана'],
      ['Масштаб экспорта', scale], ['Семейство шрифтов из ресурсов', Array.isArray(manifest.fontFamily) ? manifest.fontFamily.join(', ') : manifest.fontFamily || 'Не указано'],
      ...(manifest.effectiveFont ? [['Шрифт отрисовки', manifest.effectiveFont]] : []), ['Область', clientArea ? 'Клиентская область окна' : 'См. параметры экспорта'],
    ];
    $('capture-metadata').innerHTML = rows.map(([label, value]) => `<dt>${esc(label)}</dt><dd>${esc(value)}</dd>`).join('');
    if (Array.isArray(manifest.sharedSources) && manifest.sharedSources.length) {
      $('capture-metadata').insertAdjacentHTML('beforeend', `<dt>Общие ресурсы и стили</dt><dd><details class="shared-source-list"><summary>Источников: ${manifest.sharedSources.length}</summary><ul>${manifest.sharedSources.map(item => `<li><code>${esc(item.source)}</code><span>SHA-256: ${esc(item.sha256)}</span></li>`).join('')}</ul></details></dd>`);
    }
    $('capture-details').hidden = false;
  }

  function renderNavigation() {
    $('category-nav').innerHTML = groups.map(group => {
      const count = group.id === 'all' ? state.items.length : state.items.filter(item => item.group === group.id).length;
      return `<a class="category-link" href="#/${group.id}" data-category="${group.id}" ${group.id === state.group ? 'aria-current="page"' : ''}><span>${group.title}</span><span class="category-count">${count}</span></a>`;
    }).join('');
  }

  function matches(item) {
    return (state.group === 'all' || item.group === state.group)
      && normalize(`${item.title} ${item.id} ${item.source} ${item.note || ''} ${groupInfo(item.group).title}`).includes(normalize(state.query));
  }

  function renderGallery() {
    const group = groupInfo(state.group);
    const visible = state.items.filter(matches);
    state.visible = visible;
    $('page-title').textContent = group.title;
    $('gallery-description').textContent = group.description;
    $('result-count').textContent = state.query.trim() ? `Найдено: ${visible.length}` : `Кадров: ${visible.length}`;
    elements.gallery.dataset.group = state.group;
    elements.gallery.innerHTML = visible.map(item => `<article class="frame-card" data-frame-id="${esc(item.id)}"><header><h2>${esc(item.title)}</h2><span class="frame-group">${groupInfo(item.group).title}</span></header><button type="button" class="frame-open" data-open-frame="${esc(item.id)}" aria-label="Открыть кадр: ${esc(item.title)}"><span class="frame-viewport"><img src="${esc(item.url)}" alt="${esc(item.title)} — кадр приложения" loading="lazy" decoding="async" data-native-frame="${esc(item.id)}"></span></button><div class="image-error" role="alert"></div><div class="frame-card-footer"><span>${dimensions(item)}</span><details class="source-info"><summary>Исходник</summary>${sourceMarkup(item)}${item.sourceSha256 ? `<span class="source-hash">SHA-256: <code>${esc(item.sourceSha256)}</code></span>` : ''}</details></div>${item.note ? `<p class="frame-note">${esc(item.note)}</p>` : ''}</article>`).join('');
    $('empty-result').hidden = visible.length > 0;
    renderNavigation();
    document.title = `${group.title} — кадры интерфейса SmartBase`;
  }

  function setZoom(mode) {
    state.zoom = mode === 'actual' ? 'actual' : 'fit';
    document.body.dataset.zoom = state.zoom;
    document.querySelectorAll('[data-zoom-mode]').forEach(button => button.setAttribute('aria-pressed', String(button.dataset.zoomMode === state.zoom)));
  }

  function restoreFrameFocus(id) {
    const button = [...document.querySelectorAll('[data-open-frame]')].find(element => element.dataset.openFrame === id);
    (button || elements.search).focus({ preventScroll: true });
  }

  function closeImage() {
    const id = state.returnId || state.openId;
    state.pendingFocusId = id;
    state.openId = null;
    if (elements.dialog.open) elements.dialog.close();
    if (location.hash.startsWith('#/item/')) location.hash = `#/${state.group}`;
    else {
      renderGallery();
      state.pendingFocusId = null;
      restoreFrameFocus(id);
    }
  }

  function openImage(item) {
    const first = !elements.dialog.open;
    state.openId = item.id;
    const list = state.items.filter(candidate => candidate.group === item.group);
    const index = list.findIndex(candidate => candidate.id === item.id);
    $('image-title').textContent = item.title;
    $('image-description').textContent = `${dimensions(item)} · ${state.manifest.platform || ''} · ${groupInfo(item.group).title}`;
    $('large-image').src = item.url;
    $('large-image').alt = `${item.title} — исходный кадр приложения`;
    $('large-image').dataset.nativeFrame = item.id;
    $('image-source').innerHTML = sourceMarkup(item) + (item.className ? `<span class="native-type"><code>${esc(item.className)}</code></span>` : '') + (item.sourceSha256 ? `<span class="source-hash">SHA-256: <code>${esc(item.sourceSha256)}</code></span>` : '');
    $('image-position').textContent = `${index + 1} / ${list.length}`;
    $('previous-image').disabled = index <= 0;
    $('next-image').disabled = index >= list.length - 1;
    $('download-image').href = item.url;
    $('download-image').download = `${item.id.replace(/[^a-z\d._-]/gi, '_')}.png`;
    $('image-note').textContent = item.note || '';
    $('image-note').hidden = !item.note;
    $('large-image-viewport').scrollTo(0, 0);
    if (first) {
      elements.dialog.showModal();
      $('close-image').focus();
    }
    document.title = `${item.title} — кадры интерфейса SmartBase`;
  }

  function moveImage(direction) {
    const item = state.items.find(candidate => candidate.id === state.openId);
    if (!item) return;
    const list = state.items.filter(candidate => candidate.group === item.group);
    const next = list[list.findIndex(candidate => candidate.id === item.id) + direction];
    if (next) location.hash = `#/item/${encodeURIComponent(next.id)}`;
  }

  function renderRoute() {
    let route;
    try { route = decodeURIComponent(location.hash.replace(/^#\/?/, '')); }
    catch { route = ''; }
    const id = route.startsWith('item/') ? route.slice(5) : null;
    const item = id && state.items.find(candidate => candidate.id === id);
    if (item) {
      if (state.group !== item.group || !elements.gallery.children.length) {
        state.group = item.group;
        state.query = '';
        elements.search.value = '';
        renderGallery();
      }
      openImage(item);
      return;
    }
    const focusId = state.pendingFocusId || (elements.dialog.open ? state.returnId || state.openId : null);
    if (elements.dialog.open) elements.dialog.close();
    state.openId = null;
    state.group = groups.some(group => group.id === route) ? route : 'screens';
    if (location.hash !== `#/${state.group}`) history.replaceState(null, '', `#/${state.group}`);
    renderGallery();
    state.pendingFocusId = null;
    if (focusId) restoreFrameFocus(focusId);
  }

  function showLoadError(error) {
    $('page-title').textContent = 'Кадры не загружены';
    $('result-count').textContent = '';
    const fromFile = location.protocol === 'file:';
    $('load-error').innerHTML = `<h2>${fromFile ? 'Откройте собранный HTML-файл' : 'Не удалось загрузить настоящие кадры'}</h2><p>${fromFile ? 'Исходный index.html читает отдельный манифест. Для открытия без сервера подготовьте автономный HTML с помощью упаковщика.' : 'Подготовьте native/manifest.json и PNG через экспортер интерфейса, затем обновите страницу.'}</p>${fromFile ? '<code>python3 mockup/scripts/package-preview.py --output /путь/к/SmartBase-UI.html</code>' : ''}<p>${esc(error.message || error)}</p>`;
    $('load-error').hidden = false;
    elements.gallery.innerHTML = '';
    $('gallery-description').textContent = 'Просмотрщик показывает только подготовленные изображения настоящего приложения.';
  }

  function bind() {
    elements.search.addEventListener('input', () => { state.query = elements.search.value; renderGallery(); });
    elements.search.addEventListener('keydown', event => {
      if (event.key === 'Enter' && state.visible[0]) {
        state.returnId = state.visible[0].id;
        location.hash = `#/item/${encodeURIComponent(state.visible[0].id)}`;
        event.preventDefault();
      }
      if (event.key === 'Escape') {
        state.query = '';
        elements.search.value = '';
        renderGallery();
        elements.search.blur();
      }
    });
    $('clear-search').addEventListener('click', () => {
      state.query = ''; elements.search.value = ''; renderGallery(); elements.search.focus();
    });
    document.addEventListener('click', event => {
      const open = event.target.closest('[data-open-frame]');
      if (open) { state.returnId = open.dataset.openFrame; location.hash = `#/item/${encodeURIComponent(open.dataset.openFrame)}`; }
      const zoom = event.target.closest('[data-zoom-mode]');
      if (zoom) setZoom(zoom.dataset.zoomMode);
    });
    document.addEventListener('keydown', event => {
      if (elements.dialog.open) {
        if (event.key === 'Tab') {
          const controls = [...elements.dialog.querySelectorAll('button:not(:disabled), a[href], input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])')]
            .filter(element => !element.hidden && element.getClientRects().length > 0);
          const first = controls[0];
          const last = controls[controls.length - 1];
          if (!first) { event.preventDefault(); elements.dialog.focus(); }
          else if (event.shiftKey && (document.activeElement === first || !elements.dialog.contains(document.activeElement))) { event.preventDefault(); last.focus(); }
          else if (!event.shiftKey && (document.activeElement === last || !elements.dialog.contains(document.activeElement))) { event.preventDefault(); first.focus(); }
          return;
        }
        if (event.key === 'ArrowLeft' && !event.target.matches('input, textarea')) { moveImage(-1); event.preventDefault(); }
        if (event.key === 'ArrowRight' && !event.target.matches('input, textarea')) { moveImage(1); event.preventDefault(); }
        return;
      }
      if (((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') || (event.key === '/' && !event.target.matches('input, textarea, select'))) {
        event.preventDefault(); elements.search.focus(); elements.search.select();
      }
    });
    $('close-image').addEventListener('click', closeImage);
    $('previous-image').addEventListener('click', () => moveImage(-1));
    $('next-image').addEventListener('click', () => moveImage(1));
    elements.dialog.addEventListener('cancel', event => { event.preventDefault(); closeImage(); });
    elements.dialog.addEventListener('click', event => {
      const rect = elements.dialog.getBoundingClientRect();
      if (event.target === elements.dialog && (event.clientX < rect.left || event.clientX > rect.right || event.clientY < rect.top || event.clientY > rect.bottom)) closeImage();
    });
    document.addEventListener('error', event => {
      if (!(event.target instanceof HTMLImageElement) || !event.target.dataset.nativeFrame) return;
      const error = event.target.closest('.frame-card')?.querySelector('.image-error');
      if (error) error.textContent = 'Файл PNG не удалось открыть. Пересоздайте экспорт кадров.';
    }, true);
    document.addEventListener('load', event => {
      if (!(event.target instanceof HTMLImageElement) || !event.target.dataset.nativeFrame) return;
      const item = state.items.find(candidate => candidate.id === event.target.dataset.nativeFrame);
      if (item && (event.target.naturalWidth !== item.width || event.target.naturalHeight !== item.height)) {
        const error = event.target.closest('.frame-card')?.querySelector('.image-error');
        if (error) error.textContent = 'Размер PNG отличается от манифеста. Пересоздайте экспорт кадров.';
      }
    }, true);
    window.addEventListener('hashchange', renderRoute);
  }

  async function init() {
    elements = { gallery: $('gallery'), search: $('frame-search'), dialog: $('image-dialog') };
    try {
      const manifest = window.__SMARTBASE_NATIVE__ || await fetch('./native/manifest.json', { cache: 'no-store' }).then(response => {
        if (!response.ok) throw new Error(`Манифест недоступен: HTTP ${response.status}.`);
        return response.json();
      });
      state.manifest = manifest;
      state.items = validateManifest(manifest);
      renderContext();
      elements.search.disabled = false;
      document.querySelectorAll('[data-zoom-mode]').forEach(button => { button.disabled = false; });
      bind();
      renderRoute();
    } catch (error) { showLoadError(error); }
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init, { once: true });
  else init();
})();
