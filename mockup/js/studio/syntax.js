/* Подсветка Markdown и CSS. Редактирование, буфер обмена и выделение остаются у textarea. */
export function startSyntax() {
  const css = /\/\*[\s\S]*?(?:\*\/|$)|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'|#[a-f\d]{3,8}\b|@[\w-]+|!important|(?:-?\d*\.)?\d+(?:%|[a-z]+)?|[.#]?[a-z_-][\w-]*/gi;
  const markdown = /^#{1,6}[ \t][^\n]+|^[ \t]*(?:[-*+>]|\d+\.)[ \t]|\x60[^\x60\n]+\x60|\*\*[^*\n]+\*\*|\[[^\]\n]+\]\([^) \n]+\)/gm;
  function tone(token, language, text, end) {
    if (language === 'markdown') {
      if (token.startsWith('#')) return 'blue';
      if (token.startsWith('**')) return 'sand';
      if (token.startsWith('\x60')) return 'green';
      return token.startsWith('[') ? 'cyan' : 'violet';
    }
    if (token.startsWith('/*')) return 'muted';
    if (/^['"]/.test(token)) return 'green';
    if (/^(@|!)/.test(token) || text[end] === '(') return 'violet';
    if (/^(-?\d|\.\d|#[a-f0-9]{3,8}$)/i.test(token)) return 'sand';
    if (token.startsWith('--') || /^\s*:/.test(text.slice(end,end+20))) return 'cyan';
    if (/^[.#]/.test(token)) return 'green';
    return 'blue';
  }
  function enhance(input,language) {
    // Экспортированный HTML уже содержит оболочку поля CSS.
    let host = input.closest('.syntax-area');
    if (!host) {
      host = document.createElement('div');
      host.className = 'syntax-area syntax-' + language;
      const pre = document.createElement('pre');
      pre.className = 'syntax-layer';
      pre.setAttribute('aria-hidden','true');
      input.before(host);
      host.append(pre,input);
    }
    const layer = host.querySelector('.syntax-layer');
    const align = () => {
      if (!input.clientWidth) return;
      layer.style.width = input.clientWidth + 'px';
      layer.scrollTop = input.scrollTop;
      layer.scrollLeft = input.scrollLeft;
    };
    const paint = () => {
      const text = input.value;
      const highlighted = document.createDocumentFragment();
      let offset = 0;
      // Для больших вставок остается обычный редактор с тем же шрифтом.
      if (text.length <= 80000) {
        for (const match of text.matchAll(language === 'css' ? css : markdown)) {
          const value = match[0];
          const span = document.createElement('span');
          if (offset < match.index) highlighted.append(text.slice(offset,match.index));
          offset = match.index + value.length;
          span.className = 'token-' + tone(value,language,text,offset);
          span.textContent = value;
          highlighted.append(span);
        }
      }
      highlighted.append(text.slice(offset));
      layer.replaceChildren(highlighted);
      align();
    };
    input.addEventListener('input',paint);
    input.addEventListener('scroll',align,{passive:true});
    new ResizeObserver(align).observe(input);
    paint();
    return paint;
  }
  function init() {
    const field = document.getElementById('css-source');
    const refresh = enhance(field,'css');
    // При сбросе еще не примененного текста тег style остается пустым.
    document.getElementById('reset-css').addEventListener('click',() => queueMicrotask(refresh));
    new MutationObserver(refresh).observe(document.getElementById('design-overrides'),{childList:true});
    const root = document.getElementById('prototype-root');
    function watchRecord() {
      const editor = root.querySelector('.sb-markdown-editor');
      if (editor && !editor.closest('.syntax-area')) enhance(editor,'markdown');
    }
    new MutationObserver(watchRecord).observe(root,{childList:true,subtree:true});
    watchRecord();
  }
  init();
}
