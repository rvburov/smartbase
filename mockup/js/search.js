// Общий поиск с полосы заголовка — только по данным пользователя: группы, коллекции, свойства
// коллекций и записи со значениями всех свойств. Настройки и инструкция в него не входят.
// Запрос — как в поиске программ для заметок: слова, "фраза", -исключение, ИЛИ, группа:, коллекция: и
// [свойство:значение]. В программе тот же язык — Core/Search, записи ищет Database/DataSearchService.cs.
// Модуль только считает: панель строит js/titlebar.js.

// Буква «е с точками» записана кодом: в текстах проекта ее нет, а в запросе она возможна.
const YO = /\u0451/g, YO_UPPER = /\u0401/g;
// Регистр букв не важен: «ПЛАН» и «план» находят одно и то же.
const fold = text => String(text ?? '').replace(YO, 'е').replace(YO_UPPER, 'Е').toLocaleLowerCase('ru');
const unique = items => [...new Set(items.filter(Boolean))];
const wordChar = /[\p{L}\p{N}]/u;
// Где в тексте найдено слово запроса. Слово из букв совпадает с началом слова: «план» находит
// «План.txt», но не «Запланировано». Число или знак ищутся в любом месте: «024» найдет «ПР-024.07».
function positions(text, term) {
  const folded = fold(text), needle = fold(term), found = [];
  if (!needle) return found;
  const anywhere = !/^\p{L}/u.test(needle);
  for (let at = folded.indexOf(needle); at >= 0; at = folded.indexOf(needle, at + 1)) {
    if (anywhere || at === 0 || !wordChar.test(folded[at - 1])) found.push(at);
  }
  return found;
}
const contains = (text, term) => positions(text, term).length > 0;

export const plural = (count, one, few, many) => {
  const tens = count % 100, units = count % 10;
  return tens > 10 && tens < 20 ? many : units === 1 ? one : units > 1 && units < 5 ? few : many;
};
const counted = (count, one, few, many) => `${count} ${plural(count, one, few, many)}`;

// Что ищет поиск — в порядке разделов панели: от групп дерева к записям.
export const kinds = [
  { key: 'group', title: 'Группы', icon: 'IconFolder', where: 'по названию' },
  { key: 'collection', title: 'Коллекции', icon: 'IconCollection', where: 'по названию' },
  { key: 'property', title: 'Свойства', icon: 'IconSliders', where: 'по названию и типу («Дата», «Файл», «Пользователь»…)' },
  { key: 'record', title: 'Записи', icon: 'IconFileText', where: 'по названию и значениям всех свойств (текст, числа, даты, статусы, люди, файлы и описание)' },
];

// Где искать: место в дереве. Значение — часть названия группы или коллекции.
const placeKeys = ['группа', 'коллекция'];
// Как уточнить запрос: что значит и пример на данных макета. Щелчок по строке выполняет пример.
export const refinements = [
  { title: 'Точная фраза', example: '"исходные данные"' },
  { title: 'Значение свойства записи', example: '[Статус:В работе]' },
  { title: 'Без этого условия', example: 'комплект -[Статус:Выполнено]' },
  { title: 'Только в одной коллекции', example: 'коллекция:"Рабочие материалы" отчет' },
  { title: 'Любое из слов', example: 'план ИЛИ отчет' },
];

// Описание записи хранится в Markdown: ищется и показывается текст без разметки.
const stripMarkdown = text => String(text || '')
  .replace(/```[\s\S]*?```/g, ' ')
  .replace(/^\s{0,3}(#{1,6}|>|[-*]|\d+\.)\s+/gm, '')
  .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
  .replace(/[*_`]+/g, '')
  .replace(/\s+/g, ' ')
  .trim();
function valueText(row, key) {
  if (key === 'files') return (row.files || []).join(', ');
  if (key === 'description') return stripMarkdown(row.description);
  if (key === 'date') return [row.date, row.time].filter(Boolean).join(' ');
  return row[key] == null ? '' : String(row[key]);
}

// События календаря и задачи — те же записи коллекций: событие — запись с датой календаря, задача —
// запись с исполнителем. Значки разделов в строке найденного говорят, где еще живет запись; в
// подсказке значка — дата события, фамилия исполнителя и стадия задачи.
function marksOf(row) {
  const date = /^\d{1,2}\.\d{1,2}\.\d{4}/.exec(row.date || '')?.[0];
  const executor = String(row.executor || '').trim();
  return {
    calendar: date || '',
    task: executor ? [executor.split(/\s+/)[0], row.status].filter(Boolean).join(', ') : '',
  };
}

// Данные — живое дерево макета (screens.js liveData): правка записи сразу видна в поиске.
// Свойство коллекции: [ключ, название, значок типа, тип].
export function buildIndex(data) {
  const items = [], properties = [];
  for (const base of data) {
    for (const group of base.groups) {
      items.push({
        kind: 'group', id: `group:${base.name}/${group.name}`, title: group.name, icon: 'IconFolder',
        base: base.name, group: group.name, path: [base.name],
        info: counted(group.collections.length, 'коллекция', 'коллекции', 'коллекций'),
        fields: [{ key: 'title', name: 'Название', text: group.name }], reveal: { type: 'group', name: group.name },
      });
      for (const collection of group.collections) {
        const place = { base: base.name, group: group.name, collection: collection.name };
        const records = collection.records;
        items.push({
          kind: 'collection', id: `collection:${base.name}/${collection.name}`, title: collection.name, icon: 'IconCollection',
          ...place, path: [base.name, group.name],
          // У коллекции без свойств и записей чисел нет: в макете ее данные не заданы.
          info: collection.properties.length || records.length
            ? [counted(collection.properties.length, 'свойство', 'свойства', 'свойств'), counted(records.length, 'запись', 'записи', 'записей')].join(' · ') : '',
          fields: [{ key: 'title', name: 'Название', text: collection.name }], reveal: { type: 'collection', name: collection.name },
        });
        for (const [key, name, icon, type] of collection.properties) {
          const filled = records.filter(row => valueText(row, key).trim()).length;
          properties.push({ key, name, icon, type, collection: collection.name });
          items.push({
            kind: 'property', id: `property:${collection.name}/${key}`, title: name, icon, type, ...place, path: [group.name, collection.name],
            info: `заполнено у ${filled} из ${counted(records.length, 'записи', 'записей', 'записей')}`,
            fields: [{ key: 'title', name: 'Название', text: name }, { key: 'type', name: 'Тип', text: type }],
            reveal: { type: 'property', collection: collection.name, key },
          });
        }
        for (const row of records) {
          const fields = collection.properties.map(([key, name, icon, type]) => ({ key, name, icon, type, text: valueText(row, key) }));
          items.push({
            kind: 'record', id: 'record-' + row.id, recordId: row.id, title: valueText(row, 'title'), icon: 'IconFileText',
            ...place, path: [group.name, collection.name], fields, values: Object.fromEntries(fields.map(field => [field.key, field.text])),
            marks: marksOf(row), reveal: { type: 'record', id: row.id },
          });
        }
      }
    }
  }
  return { items, properties, records: items.filter(item => item.kind === 'record'), places: {
    группа: data.flatMap(base => base.groups.map(group => ({ name: group.name, hint: 'группа · ' + counted(group.collections.length, 'коллекция', 'коллекции', 'коллекций') }))),
    коллекция: data.flatMap(base => base.groups.flatMap(group => group.collections.map(collection => ({ name: collection.name, hint: 'коллекция · ' + counted(collection.records.length, 'запись', 'записи', 'записей') })))),
  } };
}

// Разбор запроса. У каждого условия есть начало и конец в строке: по ним строятся подсказки.
export function parseQuery(query) {
  const text = String(query || ''), tokens = [];
  let index = 0;
  const readValue = () => {
    if (text[index] === '"') {
      const close = text.indexOf('"', index + 1);
      const value = text.slice(index + 1, close < 0 ? text.length : close);
      index = close < 0 ? text.length : close + 1;
      return { value, quoted: true, closed: close >= 0 };
    }
    const start = index;
    while (index < text.length && !/\s/.test(text[index])) index++;
    return { value: text.slice(start, index), quoted: false, closed: true };
  };
  while (index < text.length) {
    if (/\s/.test(text[index])) { index++; continue; }
    const start = index;
    let negate = false;
    if (text[index] === '-' && index + 1 < text.length && !/\s/.test(text[index + 1])) { negate = true; index++; }
    if (text[index] === '[') {
      const close = text.indexOf(']', index);
      const inner = text.slice(index + 1, close < 0 ? text.length : close);
      index = close < 0 ? text.length : close + 1;
      const colon = inner.indexOf(':');
      const name = (colon < 0 ? inner : inner.slice(0, colon)).trim();
      const value = colon < 0 ? null : inner.slice(colon + 1).trim().replace(/^"|"$/g, '');
      tokens.push({ type: 'property', negate, name, value, closed: close >= 0, start, end: index });
      continue;
    }
    const place = /^([\p{L}]+):/u.exec(text.slice(index));
    if (place && placeKeys.includes(place[1].toLocaleLowerCase('ru'))) {
      index += place[0].length;
      const { value, quoted, closed } = /\s/.test(text[index] ?? ' ') ? { value: '', quoted: false, closed: true } : readValue();
      tokens.push({ type: 'place', negate, key: place[1].toLocaleLowerCase('ru'), value, quoted, closed, start, end: index });
      continue;
    }
    const { value, quoted, closed } = readValue();
    if (!negate && !quoted && (value === 'ИЛИ' || value === 'OR')) { tokens.push({ type: 'or', start, end: index }); continue; }
    if (value) tokens.push({ type: quoted ? 'phrase' : 'text', negate, value, closed, start, end: index });
  }
  const groups = [[]];
  for (const token of tokens) {
    if (token.type === 'or') { if (groups.at(-1).length) groups.push([]); continue; }
    groups.at(-1).push(token);
  }
  if (!groups.at(-1).length && groups.length > 1) groups.pop();
  return { text, tokens, groups };
}

// Недописанное условие (коллекция:, [Ста, [Статус:) пока ничего не отбирает: оно ждет подсказки.
// [Статус] и [Статус:] — свойство заполнено.
const active = token => token.type === 'property' ? Boolean(token.name) && (token.closed || Boolean(token.value)) : Boolean(token.value);
const propertyMatches = (field, name) => fold(field.name).startsWith(fold(name));

function fieldsFor(item, token) {
  if (token.type === 'text' || token.type === 'phrase') return item.fields;
  // Значения свойств есть только у записей.
  if (token.type === 'property') return item.kind === 'record' ? item.fields.filter(field => propertyMatches(field, token.name)) : [];
  // группа: и коллекция: — место в дереве. Группа сама в коллекции не лежит.
  const place = token.key === 'группа' ? item.group : item.kind === 'group' ? '' : item.collection;
  return place ? [{ key: token.key, name: token.key, text: place, hidden: true }] : [];
}
function test(item, token) {
  const fields = fieldsFor(item, token);
  if (token.type === 'property' && !token.value) return fields.some(field => field.text.trim());
  return fields.some(field => contains(field.text, token.value));
}
function matchGroup(item, group) {
  const conditions = group.filter(active);
  if (!conditions.length) return false;
  if (item.kind !== 'record' && conditions.some(token => token.type === 'property')) return false;
  return conditions.every(token => test(item, token) !== token.negate);
}

// Где совпало: поля со словами запроса (кроме названия — оно и так на виду) или поле условия.
function evidence(item, group) {
  const positive = group.filter(token => active(token) && !token.negate && token.type !== 'place');
  const terms = unique(positive.map(token => token.value).filter(Boolean));
  const found = [];
  for (const token of positive) {
    for (const field of fieldsFor(item, token)) {
      if (field.hidden || field.key === 'title' || !field.text || found.includes(field)) continue;
      if (!token.value || contains(field.text, token.value)) found.push(field);
    }
  }
  return { fields: found.slice(0, 2), terms };
}

function score(item, terms) {
  return terms.reduce((sum, term) => {
    const first = positions(item.title, term)[0];
    return sum + (first === 0 ? 3 : first > 0 ? 2 : 0);
  }, 0);
}

// scope — раздел панели: all, group, collection, property или record. Числа считаются по всем.
export function runSearch(query, index, { scope = 'all' } = {}) {
  const parsed = parseQuery(query);
  const effective = parsed.groups.some(group => group.some(active));
  const sections = new Map(kinds.map(kind => [kind.key, { ...kind, items: [] }]));
  if (effective) {
    for (const [order, item] of index.items.entries()) {
      const group = parsed.groups.find(candidate => matchGroup(item, candidate));
      if (!group) continue;
      const { fields, terms } = evidence(item, group);
      sections.get(item.kind).items.push({ item, fields, terms, order, score: score(item, terms) });
    }
  }
  for (const section of sections.values()) section.items.sort((a, b) => b.score - a.score || a.order - b.order);
  const counts = Object.fromEntries([...sections.values()].map(section => [section.key, section.items.length]));
  counts.all = Object.values(counts).reduce((sum, count) => sum + count, 0);
  const shown = [...sections.values()].filter(section => section.items.length && (scope === 'all' || section.key === scope));
  return { parsed, effective, sections: shown, counts, total: counts.all };
}

// Отрезок текста вокруг первого совпадения, чтобы оно было видно в одной строке.
export function snippet(text, terms, width = 90) {
  const plain = String(text || '');
  const hits = terms.map(term => positions(plain, term)[0]).filter(position => position >= 0);
  const first = hits.length ? Math.min(...hits) : 0;
  if (plain.length <= width) return plain;
  const start = Math.max(0, Math.min(first - Math.round(width / 3), plain.length - width));
  const cut = plain.slice(start, start + width).replace(/^\S*\s/, start ? '' : '$&').replace(/\s\S*$/, start + width < plain.length ? '' : '$&');
  return (start ? '…' : '') + cut + (start + width < plain.length ? '…' : '');
}

// Участки текста, совпавшие со словами запроса: [начало, конец] без пересечений.
export function highlights(text, terms) {
  const ranges = [];
  for (const term of terms) {
    const length = fold(term).length;
    for (const at of positions(text, term)) ranges.push([at, at + length]);
  }
  ranges.sort((a, b) => a[0] - b[0]);
  const merged = [];
  for (const range of ranges) {
    const last = merged.at(-1);
    if (last && range[0] <= last[1]) last[1] = Math.max(last[1], range[1]);
    else merged.push([...range]);
  }
  return merged;
}

// Подсказка для условия под курсором: свойство и его значение после [, группа или коллекция после
// группа: и коллекция:. Обычные слова подсказок не получают: Enter у них открывает найденное.
export function suggest(query, caret, index) {
  const parsed = parseQuery(query);
  const token = parsed.tokens.find(item => item.type !== 'or' && caret >= item.start && caret === item.end);
  if (!token) return [];
  const quote = value => /\s/.test(value) ? `"${value}"` : value;
  const nameOf = value => value.name ?? value;
  const pick = (values, partial) => values.filter(value => fold(nameOf(value)).includes(fold(partial)) && fold(nameOf(value)) !== fold(partial)).slice(0, 6);
  const minus = token.negate ? '-' : '';
  if (token.type === 'property' && !token.closed) {
    if (token.value == null) {
      const seen = new Set();
      return index.properties.filter(item => fold(item.name).startsWith(fold(token.name)) && !seen.has(item.name) && seen.add(item.name)).map(item => ({
        label: `[${item.name}:`, hint: `свойство · тип «${item.type}» · ${item.collection}`, icon: item.icon,
        insert: `${minus}[${item.name}:`, start: token.start, end: token.end,
      }));
    }
    const fields = index.records.flatMap(record => record.fields.filter(field => propertyMatches(field, token.name)));
    const name = fields[0]?.name || token.name;
    const values = unique(fields.flatMap(field => field.key === 'files' ? field.text.split(', ') : [field.text])).filter(value => value.length <= 40);
    return pick(values, token.value).map(value => ({
      label: `[${name}:${value}]`, hint: counted(fields.filter(field => contains(field.text, value)).length, 'запись', 'записи', 'записей'), icon: fields[0]?.icon,
      insert: `${minus}[${name}:${value}] `, start: token.start, end: token.end,
    }));
  }
  if (token.type === 'place' && !(token.quoted && token.closed)) {
    return pick(index.places[token.key], token.value).map(place => ({
      label: `${token.key}:${quote(place.name)}`, hint: place.hint, icon: token.key === 'группа' ? 'IconFolder' : 'IconCollection',
      insert: `${minus}${token.key}:${quote(place.name)} `, start: token.start, end: token.end,
    }));
  }
  return [];
}
