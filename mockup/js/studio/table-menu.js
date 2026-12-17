// Меню столбца таблицы: сортировка и отбор по значениям.
export function startTableMenu() {
  const root = document.getElementById('prototype-root');
  const tableRows = table => [...table.querySelectorAll('tbody tr[data-record-id]')];
  const buttons = table => [...table.querySelectorAll('.sb-column-heading')];
  const value = (row, key) => key === 'files' ? row.querySelector('.sb-file-link')?.textContent || '' : row.querySelector('[data-cell="'+key+'"]').value;
  const compare = new Intl.Collator('ru',{numeric:true,sensitivity:'base'});
  const filters = new Map();
  let sortedBy = '', direction = 0, active;
  function compareValues(a,b,key) {
    const sortable = text => key === 'date' ? text.replace(/^(\d\d)\.(\d\d)\.(\d{4})/,'$3$2$1') : text;
    return compare.compare(sortable(a),sortable(b));
  }
  function passes(row, except) {
    for (const [key, allowed] of filters) if (key !== except && !allowed.has(value(row,key))) return false;
    return true;
  }
  function apply(table) {
    const rows = tableRows(table);
    const filtered = rows.filter(row => passes(row));
    if (direction) filtered.sort((a,b) => direction * compareValues(value(a,sortedBy),value(b,sortedBy),sortedBy));
    table.classList.toggle('ordered',Boolean(direction));
    // Меняем только порядок отображения. Ключи полей в сохраненном HTML остаются прежними.
    for (const row of rows) {
      const index = filtered.indexOf(row);
      row.hidden = index < 0;
      row.style.order = String(index);
      const number = row.querySelector('.sb-number-cell button');
      if (index >= 0 && number.textContent !== String(index+1)) number.textContent = index+1;
    }
    for (const btn of buttons(table)) {
      const key = btn.dataset.column;
      btn.classList.toggle('filtered', filters.has(key) || sortedBy === key);
      btn.setAttribute('aria-haspopup','dialog');
      btn.closest('th').setAttribute('aria-sort',key !== sortedBy ? 'none' : direction === 1 ? 'ascending' : 'descending');
    }
    const count = table.closest('.sb-collection-pane').querySelector('.sb-pager span');
    count.textContent = filtered.length ? '1 – '+filtered.length+' из '+rows.length : '0 из '+rows.length;
  }
  function close(focus = false) {
    if (!active) return;
    const {button,form} = active;
    active = null;
    form.remove();
    button.setAttribute('aria-expanded','false');
    if (focus) button.focus({preventScroll:true});
  }
  function open(button) {
    const table = button.closest('table');
    const key = button.dataset.column;
    const counts = new Map();
    for (const row of tableRows(table).filter(row => passes(row,key))) {
      const item = value(row,key);
      counts.set(item, (counts.get(item)||0) + 1);
    }
    const checked = new Set(filters.get(key) || counts.keys());
    let pending = key === sortedBy ? direction : 0;
    const labels = key === 'count' ? ['По возрастанию','По убыванию'] :
      key === 'date' ? ['Сначала старые','Сначала новые'] : ['От А до Я','От Я до А'];
    const form = document.createElement('form');
    form.id = 'column-menu';
    form.setAttribute('role','dialog');
    form.setAttribute('aria-label', button.textContent.trim());
    form.innerHTML = '<button type="button" data-order="1">'+labels[0]+'</button><button type="button" data-order="-1">'+labels[1]+'</button>' +
      '<button type="button" data-order="0">Снять сортировку</button><input type="search" aria-label="Поиск значений" placeholder="Поиск значений..."><fieldset></fieldset><button type="submit">Готово</button>';
    document.body.append(form);
    active = {button,form};
    button.setAttribute('aria-expanded','true');
    const search = form.querySelector('input');
    const list = form.querySelector('fieldset');
    const display = item => item || '(Пустые)';
    function render() {
      list.replaceChildren();
      const query = search.value.trim().toLocaleLowerCase('ru');
      const visible = [...counts.keys()].filter(item => display(item).toLocaleLowerCase('ru').includes(query))
        .sort((a,b) => (pending || 1) * compareValues(a,b,key));
      for (const b of form.querySelectorAll('[data-order]')) b.setAttribute('aria-pressed', String(pending === Number(b.dataset.order)));
      function choice(title,count) {
        const label = document.createElement('label');
        label.innerHTML = '<input type="checkbox"><span></span><small></small>';
        label.children[1].textContent = title;
        label.lastElementChild.textContent = count || '';
        list.append(label);
        return label.firstElementChild;
      }
      const all = choice('Выделить все');
      const sync = () => {
        const total = visible.filter(item => checked.has(item)).length;
        all.checked = total > 0 && total === visible.length;
        all.indeterminate = total > 0 && total !== visible.length;
        all.disabled = !visible.length;
      };
      all.onchange = () => {
        for (const item of visible) all.checked ? checked.add(item) : checked.delete(item);
        render();
      };
      for (const item of visible) {
        const box = choice(display(item),counts.get(item));
        box.checked = checked.has(item);
        box.onchange = () => { box.checked ? checked.add(item) : checked.delete(item); sync(); };
      }
      sync();
    }
    search.oninput = () => {
      const query = search.value.trim().toLocaleLowerCase('ru');
      checked.clear();
      for (const item of counts.keys()) if (display(item).toLocaleLowerCase('ru').includes(query)) checked.add(item);
      render();
    };
    form.onclick = e => {
      const sort = e.target.closest('[data-order]');
      if (sort) { pending = Number(sort.dataset.order); render(); }
    };
    form.onsubmit = e => {
      e.preventDefault();
      if (pending || sortedBy === key) { direction = pending; sortedBy = pending ? key : ''; }
      if ([...counts.keys()].every(item => checked.has(item))) filters.delete(key);
      else filters.set(key,checked);
      apply(table);
      close(true);
    };
    render();
    const rect = button.getBoundingClientRect();
    const scale = innerWidth < 720 ? 1 : Math.max(.75,rect.width / button.offsetWidth);
    form.style.transformOrigin = 'top left';
    form.style.transform = 'scale(' + scale + ')';
    form.style.maxHeight = Math.max(100, (innerHeight - 16) / scale) + 'px';
    form.style.left = Math.max(8,Math.min(rect.left,innerWidth - form.offsetWidth * scale - 8)) + 'px';
    form.style.top = Math.max(8,Math.min(rect.bottom,innerHeight - form.offsetHeight * scale - 8)) + 'px';
    search.focus({preventScroll:true});
  }
  document.addEventListener('click',event => {
    const button = event.target.closest('.sb-column-heading');
    if (!button) return;
    event.stopPropagation();
    const same = active?.button === button;
    close();
    if (!same) open(button);
  },true);
  document.addEventListener('pointerdown',e => { if (active && !e.target.closest('#column-menu,.sb-column-heading')) close(); });
  document.addEventListener('keydown',e => {
    if (active && e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(true); }
  },true);
  window.addEventListener('resize',() => close());
  document.addEventListener('scroll',e => { if (active && !active.form.contains(e.target)) close(); },true);
  root.addEventListener('change',e => {
    if (e.target.matches('[data-cell]')) apply(e.target.closest('table'));
  });
  const seen = new WeakSet();
  function added() {
    if (active && !active.button.isConnected) close();
    for (const el of root.querySelectorAll('.sb-constructor-table')) {
      if (seen.has(el)) continue;
      seen.add(el);
      apply(el);
    }
  }
  new MutationObserver(added).observe(root,{childList:true,subtree:true});
  added();
}
