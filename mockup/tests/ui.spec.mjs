import { test, expect } from '@playwright/test';
import { readFileSync, writeFileSync, copyFileSync, mkdirSync, mkdtempSync, rmSync, readdirSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { tokens } from '../js/tokens.js';
import { icons } from '../js/icons.js';
import { dialogCatalog } from '../js/dialogs.js';

// Редактируемый DOM: для этих проверок не нужны PNG и запуск Avalonia.
const mockup = fileURLToPath(new URL('../', import.meta.url));
const repository = path.resolve(mockup, '..');
const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
const modules = ['constructor', 'calendar', 'tasks', 'extensions', 'profile', 'settings'];
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const runPython = (...args) => execFileSync(python, args, { encoding: 'utf8' });
// Окно запуска закрывается сразу: у него отдельный тест.
const enter = page => page.evaluate(() => { if (!document.getElementById('startup').hidden) document.getElementById('splash').click(); });
const go = async (page, view = 'screen/constructor', theme = 'light') => {
  await page.goto(`/index.html?theme=${theme}#/${view}`);
  await enter(page);
};
const root = page => page.locator('#prototype-root');
const stage = page => root(page).locator('.sb-stage');
const dialog = page => root(page).locator('.sb-dialog');
const control = (page, name) => dialog(page).locator(`[data-control="${name}"]`);
async function choose(page, view) {
  await page.locator('#view-picker').selectOption(view);
  await expect(page.locator('#view-picker')).toHaveValue(view);
  await expect.poll(() => new URL(page.url()).hash).toBe('#/' + view);
}
async function noRaster(scope) {
  // Растр в окне — только значок программы (Assets/Branding/icon.ico): тот же, что у страницы.
  await expect(scope.locator('img:not([data-app-icon]),canvas,picture,iframe,object,embed,svg image,[data-native-frame]')).toHaveCount(0);
  expect(await scope.locator('img[data-app-icon]').evaluateAll(images => {
    const icons = new Set([...document.querySelectorAll('link[rel="icon"]')].map(link => link.href));
    return images.filter(image => !icons.has(image.getAttribute('src'))
      || !(image.getAttribute('srcset') || '').split(/\s+\d+x\s*,?\s*/).filter(Boolean).every(url => icons.has(url))).length;
  })).toBe(0);
  const backgrounds = await scope.evaluate(element => [element, ...element.querySelectorAll('*')].flatMap(node =>
    ['', '::before', '::after'].flatMap(pseudo => {
      const image = getComputedStyle(node, pseudo || null).backgroundImage;
      return /data:image\/(?!svg\+xml)|\.(?:png|jpe?g|webp|gif|avif)(?:[?#"')]|$)/i.test(image) ? [image] : [];
    })));
  expect(backgrounds).toEqual([]);
}

test('ресурсы и SHA-256 соответствуют действующим AXAML', () => {
  expect(tokens.values.FontSizeBase).toBe('12');
  expect(tokens.values.FontWeightBold).toBe('SemiBold');
  expect(tokens.fontWeights.find(item => item.key === 'FontWeightBold').cssValue).toBe('600');
  expect(tokens.values.ControlHeightStandard).toBe('30');
  expect(tokens.values.DialogWidthBase).toBe('520');
  expect(tokens.values.DialogWidthCompact).toBe('420');
  for (const [source, hash] of Object.entries(tokens.sourceHashes)) {
    expect(hash).toMatch(/^[a-f0-9]{64}$/);
    expect(sha256(readFileSync(path.join(repository, source)))).toBe(hash);
  }
  const generator = path.join(mockup, 'scripts/sync-tokens.py');
  expect(sha256(readFileSync(generator))).toBe(tokens.metadata.generatorSha256);
  expect(runPython(generator, '--check')).toContain('актуальны');
});

// Отдельная копия AXAML, токенов и генератора: push и pull не трогают рабочие файлы.
function tokenSandbox(run) {
  const temporary = mkdtempSync(path.join(tmpdir(), 'smartbase-token-guard-'));
  try {
    for (const file of [...tokens.sources, 'mockup/scripts/sync-tokens.py', 'mockup/tokens/tokens.json', 'mockup/js/tokens.js', 'mockup/js/icons.js', 'mockup/styles/tokens.css']) {
      const destination = path.join(temporary, file);
      mkdirSync(path.dirname(destination), { recursive: true });
      copyFileSync(path.join(repository, file), destination);
    }
    run(temporary, path.join(temporary, 'mockup/scripts/sync-tokens.py'));
  } finally { rmSync(temporary, { recursive: true, force: true }); }
}
// Действующий цвет темы: проба themes, а без нее — значение программы.
const colorOf = (theme, key) => tokens.palette.find(item => item.key === key)[theme];
const failureOf = (...args) => { try { runPython(...args); } catch (error) { return error; } return null; };

test('check отклоняет AXAML, измененный мимо tokens.json, pull забирает правку', () => {
  tokenSandbox((temporary, generator) => {
    expect(runPython(generator, 'check')).toContain('актуальны');
    const source = path.join(temporary, 'Assets/Styles/Colors.axaml');
    const before = readFileSync(source, 'utf8');
    const after = before.replace(/(<Color x:Key="ColorAccent">)[^<]+/, '$1#123456');
    expect(after).not.toBe(before);
    writeFileSync(source, after);
    const failure = failureOf(generator, 'check');
    expect(failure?.status).toBe(1);
    expect(String(failure?.stderr)).toContain(`ColorAccent: tokens.json ${tokens.values.ColorAccent} | AXAML #123456`);
    runPython(generator, 'pull');
    const json = JSON.parse(readFileSync(path.join(temporary, 'mockup/tokens/tokens.json'), 'utf8'));
    expect(json.resources.ColorAccent.value).toBe('#123456');
    // Первая запись цвета — светлый словарь: темное значение осталось прежним.
    expect(json.resources.ColorAccent.dark).toBe(colorOf('dark', 'ColorAccent'));
    expect(readFileSync(path.join(temporary, 'mockup/styles/tokens.css'), 'utf8')).toContain('--color-accent: #123456;');
    expect(runPython(generator, 'check')).toContain('актуальны');
  });
});

test('push переносит значения tokens.json в AXAML точечно, разметка и комментарии целы', () => {
  tokenSandbox((temporary, generator) => {
    const tokensFile = path.join(temporary, 'mockup/tokens/tokens.json');
    const json = JSON.parse(readFileSync(tokensFile, 'utf8'));
    json.resources.ColorSeparator.value = '#DDDDE2';
    json.resources.ColorScrollbarThumb.dark = '#70809A';
    json.resources.FontSizeBase.value = '13';
    writeFileSync(tokensFile, JSON.stringify(json, null, 2) + '\n');
    expect(failureOf(generator, 'check')?.status).toBe(1);
    const colors = path.join(temporary, 'Assets/Styles/Colors.axaml'), colorsBefore = readFileSync(colors, 'utf8');
    expect(runPython(generator, 'push')).toContain('записано значений: 3');
    const colorsAfter = readFileSync(colors, 'utf8'), line = (key, value) => `<Color x:Key="${key}">${value}</Color>`;
    // Каждая тема правится в своем словаре, вторая не тронута.
    expect(colorsAfter).toBe(colorsBefore
      .replace(line('ColorSeparator', tokens.values.ColorSeparator), line('ColorSeparator', '#DDDDE2'))
      .replace(line('ColorScrollbarThumb', colorOf('dark', 'ColorScrollbarThumb')), line('ColorScrollbarThumb', '#70809A')));
    expect(readFileSync(path.join(temporary, 'Assets/Styles/Typography.axaml'), 'utf8')).toContain('<x:Double x:Key="FontSizeBase">13</x:Double>');
    expect(runPython(generator, 'check')).toContain('актуальны');
    // Неверное значение не пишется никуда.
    json.resources.ColorBg.value = 'белый';
    writeFileSync(tokensFile, JSON.stringify(json, null, 2) + '\n');
    const failure = failureOf(generator, 'push');
    expect(failure?.status).toBe(1);
    expect(String(failure?.stderr)).toContain('ColorBg: цвет пишется как #RRGGBB');
    expect(readFileSync(colors, 'utf8')).toBe(colorsAfter);
  });
});

test('стили используют только объявленные переменные и не держат цвета мимо токенов', () => {
  expect(runPython(path.join(mockup, 'scripts/check-vars.py'))).toContain('объявлены');
  for (const file of ['styles/components', 'styles/screens'].flatMap(folder => readdirSync(path.join(mockup, folder)).map(name => path.join(folder, name)))) {
    const text = readFileSync(path.join(mockup, file), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
    expect(text.match(/#(?:[\da-f]{3,4}|[\da-f]{6}|[\da-f]{8})\b/gi) || [], file).toEqual([]);
  }
});

test('adopt принимает пробные цвета обеих тем в значения программы, AXAML меняет только push', () => {
  tokenSandbox((temporary, generator) => {
    const colors = path.join(temporary, 'Assets/Styles/Colors.axaml'), before = readFileSync(colors, 'utf8');
    const read = () => JSON.parse(readFileSync(path.join(temporary, 'mockup/tokens/tokens.json'), 'utf8'));
    const initial = read();
    initial.themes = { light: { ColorAccent: '#0A5FA8', ColorRed: '#A01010' }, dark: { ColorAccent: '#88AAFF' } };
    writeFileSync(path.join(temporary, 'mockup/tokens/tokens.json'), JSON.stringify(initial, null, 2) + '\n');
    runPython(generator, 'build');
    expect(readFileSync(path.join(temporary, 'mockup/styles/tokens.css'), 'utf8')).toContain('#0A5FA8');
    runPython(generator, 'adopt', 'ColorAccent');
    const adopted = read();
    expect([adopted.resources.ColorAccent.value, adopted.resources.ColorAccent.dark]).toEqual(['#0A5FA8', '#88AAFF']);
    // Не названный цвет остается пробой.
    expect(adopted.resources.ColorRed.value).toBe(initial.resources.ColorRed.value);
    expect(adopted.themes.light).toEqual({ ColorRed: '#A01010' });
    expect(readFileSync(colors, 'utf8')).toBe(before);
    expect(runPython(generator, 'push')).toContain('записано значений: 2');
    const accents = ['#0A5FA8', '#88AAFF'];
    expect(readFileSync(colors, 'utf8')).toBe(before.replace(/(<Color x:Key="ColorAccent">)[^<]+/g, (_, open) => open + accents.shift()));
    expect(failureOf(generator, 'adopt', 'НетТакого')?.status).toBeGreaterThan(0);
  });
});

const rgb = hex => `rgb(${[1, 3, 5].map(index => parseInt(hex.slice(index, index + 2), 16)).join(', ')})`;

test('тема переключается кнопкой, цвета сцены берутся из tokens.json и запоминаются', async ({ page }) => {
  await go(page);
  const colorsOf = () => stage(page).evaluate(element => {
    const color = (selector, name) => getComputedStyle(element.querySelector(selector))[name];
    return [color('.sb-collection-pane', 'backgroundColor'), color('.sb-activity', 'backgroundColor'), color('.sb-screen-heading', 'color')];
  });
  const expected = theme => ['ColorBg', 'ColorActivityBar', 'ColorHeading'].map(key => rgb(colorOf(theme, key)));
  expect(await colorsOf()).toEqual(expected('light'));
  await page.locator('#theme-toggle').click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
  await expect(page.locator('#theme-toggle')).toHaveAttribute('aria-checked', 'true');
  expect(await colorsOf()).toEqual(expected('dark'));
  // Без параметра в адресе открывается последняя выбранная тема.
  for (const theme of ['dark', 'light']) {
    if (theme === 'light') await page.locator('#theme-toggle').click();
    await page.goto('about:blank'); await page.goto('/index.html'); await enter(page);
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    expect(await colorsOf()).toEqual(expected(theme));
  }
});

test('«Настройки → Оформление → Тема» и кнопка над окном показывают одну тему', async ({ page }) => {
  await go(page, 'screen/settings-appearance');
  const combo = stage(page).locator('[data-setting="ThemeCombo"]'), html = page.locator('html');
  await expect(combo).toHaveValue('Светлая');
  await combo.selectOption('Темная');
  await expect(html).toHaveAttribute('data-theme', 'dark');
  await page.locator('#theme-toggle').click();
  await expect(html).toHaveAttribute('data-theme', 'light');
  await expect(combo).toHaveValue('Светлая');
});

test('текст читается в обеих темах: контраст не ниже 4,5', async ({ page }) => {
  const luminance = color => color.map(value => value / 255).map(value => value <= .03928 ? value / 12.92 : ((value + .055) / 1.055) ** 2.4)
    .reduce((sum, value, index) => sum + value * [.2126, .7152, .0722][index], 0);
  for (const theme of ['light', 'dark']) for (const [view, selectors] of [
    ['screen/calendar-year', ['.sb-extra-year-current', '.sb-extra-heat-1', '.sb-extra-year-weekend']],
    ['screen/calendar-week', ['.sb-week-event', '.sb-week-heading .sb-weekend', '.sb-week-heading .sb-week-today']],
    ['screen/tasks', ['.sb-quick-add', '.sb-task-people', '.sb-overdue']],
  ]) {
    await go(page, view, theme);
    for (const selector of selectors) {
      const [front, back] = await stage(page).locator(selector).first().evaluate(element => {
        const parse = text => text.startsWith('color(srgb') ? text.match(/[\d.]+/g).map((value, index) => index < 3 ? value * 255 : +value) : text.match(/[\d.]+/g).map(Number);
        const text = parse(getComputedStyle(element).color).slice(0, 3);
        for (let node = element; node; node = node.parentElement) {
          const background = parse(getComputedStyle(node).backgroundColor);
          if (background.length === 3 || background[3] === 1) return [text, background.slice(0, 3)];
        }
      });
      const [light, dark] = [luminance(front), luminance(back)].sort((a, b) => b - a);
      expect((light + .05) / (dark + .05), `${theme} ${view} ${selector}`).toBeGreaterThanOrEqual(4.5);
    }
  }
});

test('компоненты главного окна: список, недоступная кнопка, ступени дерева', async ({ page }) => {
  await go(page);
  // ComboBox: своя геометрия шаблона, а не иконка IconChevronDown.
  await expect(stage(page).locator('.sb-select-wrap .sb-combo-glyph').first()).toHaveAttribute('data-icon-resource', 'ComboBoxDropDownGlyph');
  const pager = stage(page).locator('.sb-pager .sb-nav-button').first();
  await expect(pager).toBeDisabled();
  expect(await pager.evaluate(element => { const style = getComputedStyle(element); return [style.opacity, style.backgroundColor, style.color]; }))
    .toEqual(['1', rgb(colorOf('light', 'ColorDisabledFace')), rgb(colorOf('light', 'ColorDisabledText'))]);
  // Каждый уровень дерева — на 18 правее: значок коллекции правее значка группы.
  const lefts = await stage(page).evaluate(element => ['.sb-tree-db', '.sb-tree-group', '.sb-tree-collection'].map(selector =>
    element.querySelector(selector + ' > svg').getBoundingClientRect().left));
  const scale = await stage(page).evaluate(element => element.getBoundingClientRect().width / element.offsetWidth);
  expect((lefts[1] - lefts[0]) / scale).toBeCloseTo(18, 0);
  expect((lefts[2] - lefts[1]) / scale).toBeCloseTo(18, 0);
});

test('панели меняют ширину мышью и стрелками, двойной щелчок возвращает размер', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await go(page, 'screen/constructor-record'); await page.locator('#scale-picker').selectOption('1');
  const width = selector => stage(page).locator(selector).evaluate(element => element.getBoundingClientRect().width);
  const side = stage(page).locator('[data-split="side"]'), box = await side.boundingBox();
  await page.mouse.move(box.x + 3, box.y + 200); await page.mouse.down(); await page.mouse.move(box.x - 37, box.y + 200, { steps: 4 }); await page.mouse.up();
  expect(await width('.sb-sidebar')).toBeCloseTo(212, 0);
  await expect(side).toHaveAttribute('aria-valuenow', '212');
  // Размер живет при переходе между разделами и после перезагрузки.
  await choose(page, 'screen/tasks'); expect(await width('.sb-sidebar')).toBeCloseTo(212, 0);
  await page.reload(); await enter(page); await page.locator('#scale-picker').selectOption('1');
  expect(await width('.sb-sidebar')).toBeCloseTo(212, 0);
  await choose(page, 'screen/constructor-record');
  const record = stage(page).locator('[data-split="record"]');
  await record.focus(); await record.press('ArrowLeft');
  expect(await width('.sb-record-pane')).toBeCloseTo(392, 0);
  await record.dblclick(); expect(await width('.sb-record-pane')).toBeCloseTo(384, 0);
  await stage(page).locator('[data-action="toggle-sidebar"]').click();
  await expect(stage(page).locator('.sb-sidebar')).toBeHidden(); await expect(stage(page).locator('[data-split="side"]')).toBeHidden();
});

test('окно запуска закрывается само, кнопки рамки сворачивают и открывают окно', async ({ page }) => {
  await page.goto('/index.html?theme=light');
  const surface = page.locator('#surface');
  await expect(surface).toHaveAttribute('data-state', 'loading');
  const version = readFileSync(path.join(repository, 'SmartBase.csproj'), 'utf8').match(/<Version>([^<]+)<\/Version>/)[1];
  await expect(page.locator('#splash')).toContainText('Версия ' + version);
  await expect(surface).toHaveAttribute('data-state', 'open');
  await page.locator('#window-min').click(); await expect(stage(page)).toBeHidden();
  await page.locator('#window-open').click(); await expect(stage(page)).toBeVisible();
  await page.locator('#window-max').click(); await expect(page.locator('.studio-bar')).toBeHidden();
  await page.keyboard.press('Escape'); await expect(page.locator('.studio-bar')).toBeVisible();
  // Значок окна — тот же 16 × 16, что в программе.
  expect(await page.locator('#window-caption img').evaluate(image => image.naturalWidth)).toBe(16);
});

test('полоса заголовка входит в окно: поиск по центру, кнопки окна справа в Windows и слева в macOS', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await page.goto('/index.html?theme=light&os=windows#/screen/constructor'); await enter(page);
  await page.locator('#scale-picker').selectOption('1');
  const geometry = () => page.evaluate(() => {
    const box = selector => { const rect = document.querySelector(selector).getBoundingClientRect(); return { x: rect.left, y: rect.top, right: rect.right, width: rect.width, height: rect.height }; };
    return { window: box('.sb-window'), bar: box('.sb-titlebar'), stage: box('.sb-stage'), search: box('[data-titlebar="search"]'),
      caption: box('#window-caption'), zoomIn: box('[data-titlebar="zoom-in"]'), start: box('.sb-titlebar-center'),
      theme: box('[data-titlebar="theme"]'), zoomOut: box('[data-titlebar="zoom-out"]'), zoomValue: box('[data-titlebar="zoom-reset"]'),
      close: box('#window-close'),
      icon: box('.sb-titlebar-icon'), name: box('.sb-titlebar-name'),
      order: [...document.querySelectorAll('#window-caption button')].map(button => button.id) };
  });
  let actual = await geometry();
  // Окно 1331 × 853: полоса 40 и прежняя клиентская область 1331 × 813 под ней.
  expect(actual.window.width).toBeCloseTo(1331, 0); expect(actual.window.height).toBeCloseTo(853, 0);
  expect(actual.bar.height).toBeCloseTo(40, 0); expect(actual.stage.y - actual.window.y).toBeCloseTo(40, 0);
  expect(actual.stage.height).toBeCloseTo(813, 0);
  expect(actual.search.x + actual.search.width / 2 - actual.window.x).toBeCloseTo(1331 / 2, 0);
  // Поле поиска, тема и масштаб — стандартной высоты 30, по середине полосы.
  for (const control of [actual.search, actual.theme, actual.zoomOut, actual.zoomValue, actual.zoomIn]) {
    expect(control.height).toBeCloseTo(30, 0);
    expect(control.y + control.height / 2).toBeCloseTo(actual.bar.y + actual.bar.height / 2, 0);
  }
  expect(actual.theme.width).toBeCloseTo(30, 0); expect(actual.zoomIn.width).toBeCloseTo(30, 0);
  // Кнопки окна рисует система поверх полосы: справа, полоса оставляет им место.
  expect(actual.caption.right).toBeCloseTo(actual.window.right, 0); expect(actual.caption.height).toBeCloseTo(40, 0);
  expect(actual.close.height).toBeCloseTo(40, 0);
  expect(actual.order).toEqual(['window-min', 'window-max', 'window-close']);
  expect(actual.zoomIn.right).toBeLessThanOrEqual(actual.caption.x);
  await expect(page.locator('#window-title')).toBeHidden();
  // Значок и название программы рисует сама программа: слева, по центру полосы, до поиска.
  await expect(root(page).locator('.sb-titlebar-name')).toHaveText('SmartBase');
  expect(actual.icon.x - actual.window.x).toBeCloseTo(12, 0);
  expect(actual.icon.width).toBeCloseTo(16, 0); expect(actual.icon.height).toBeCloseTo(16, 0);
  expect(actual.icon.y + actual.icon.height / 2).toBeCloseTo(actual.bar.y + actual.bar.height / 2, 0);
  expect(actual.name.x - actual.icon.right).toBeCloseTo(8, 0);
  expect(actual.name.right).toBeLessThan(actual.search.x);
  // Кадры 16 и 32 из icon.ico: браузер берет нужный по плотности экрана, размер на экране — 16.
  const appIcon = await root(page).locator('.sb-titlebar-icon').evaluate(image => ({ loaded: image.complete && image.naturalWidth,
    small: image.getAttribute('src') === document.querySelector('link[rel="icon"][sizes="16x16"]').href,
    retina: image.srcset.endsWith(document.querySelector('link[rel="icon"][sizes="32x32"]').href + ' 2x') }));
  expect(appIcon).toEqual({ loaded: 16, small: true, retina: true });
  await expect(root(page).locator('.sb-titlebar-search kbd')).toHaveText('Ctrl+Shift+F');
  await noRaster(root(page));

  await page.locator('#os-switch [data-os="mac"]').click();
  await expect(page.locator('html')).toHaveAttribute('data-os', 'mac');
  await expect(page.locator('#os-switch [data-os="mac"]')).toHaveAttribute('aria-checked', 'true');
  actual = await geometry();
  expect(actual.caption.x).toBeCloseTo(actual.window.x, 0);
  expect(actual.order).toEqual(['window-close', 'window-min', 'window-max']);
  expect(actual.caption.right).toBeLessThanOrEqual(actual.window.x + 80);
  // В macOS значок и название — после светофора, светофор — по середине полосы.
  expect(actual.close.y + actual.close.height / 2).toBeCloseTo(actual.bar.y + actual.bar.height / 2, 0);
  expect(actual.icon.x - actual.window.x).toBeCloseTo(80, 0);
  expect(actual.icon.x - actual.caption.right).toBeGreaterThanOrEqual(8);
  // Кнопки окна слева: после «+» черты нет, между темой и масштабом есть.
  await expect(root(page).locator('.sb-titlebar-rule:visible')).toHaveCount(1);
  await expect(root(page).locator('.sb-titlebar-rule-caption')).toBeHidden();
  expect(actual.icon.y + actual.icon.height / 2).toBeCloseTo(actual.bar.y + actual.bar.height / 2, 0);
  // Подписи клавиш — как у программы: на Mac «Ctrl» читается как «Cmd».
  await expect(root(page).locator('.sb-titlebar-search kbd')).toHaveText('Cmd+Shift+F');
  // Выбор системы запоминается. Окна поверх главного — со своей полосой программы, как у главного:
  // высота 40, подложка полосы главного окна, значок и название полужирным слева (в macOS — после
  // светофора, с 80), кнопки окна поверх полосы.
  await page.goto('about:blank'); await page.goto('/index.html?theme=light#/dialog/create-item'); await enter(page);
  await expect(page.locator('html')).toHaveAttribute('data-os', 'mac');
  await expect(page.locator('#window-title')).toBeVisible();
  const strip = () => page.evaluate(() => {
    const caption = document.querySelector('#window-caption'), scale = caption.getBoundingClientRect().width / caption.offsetWidth;
    const left = selector => (document.querySelector(selector).getBoundingClientRect().left - caption.getBoundingClientRect().left) / scale;
    return { height: caption.getBoundingClientRect().height / scale, background: getComputedStyle(caption).backgroundColor,
      icon: left('#window-caption img'), weight: getComputedStyle(document.querySelector('#window-title')).fontWeight };
  });
  let dialogStrip = await strip();
  expect(dialogStrip.height).toBeCloseTo(40, 0); expect(dialogStrip.icon).toBeCloseTo(80, 0);
  expect(dialogStrip.background).toBe(await tokenColor(page, '--pane-bed')); expect(Number(dialogStrip.weight)).toBeGreaterThanOrEqual(600);
  await page.locator('#os-switch [data-os="windows"]').press('ArrowLeft');
  await expect(page.locator('html')).toHaveAttribute('data-os', 'windows');
  dialogStrip = await strip();
  expect(dialogStrip.height).toBeCloseTo(40, 0); expect(dialogStrip.icon).toBeCloseTo(12, 0);
  await page.locator('#theme-toggle').click(); await expect(page.locator('#theme-toggle')).toHaveAttribute('aria-checked', 'true');
  expect((await strip()).background).toBe(await tokenColor(page, '--pane-bed'));
});

test('окна поверх главного не сливаются с ним: линия края, как у главного окна, и ореол вокруг; главное окно целиком не затемнено', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  for (const theme of ['light', 'dark']) {
    await page.goto(`/index.html?theme=${theme}&os=windows#/screen/constructor`); await enter(page);
    const frame = await page.locator('#app-window').evaluate(element => getComputedStyle(element).borderTopColor);
    await stage(page).locator('.sb-tree-toolbar .sb-nav-button').first().click();
    const modal = page.locator('#modal-layer .modal-wrapper'); await expect(modal).toBeVisible();
    const look = await modal.evaluate(element => {
      const style = getComputedStyle(element), caption = element.querySelector('.modal-caption');
      return { outline: `${style.outlineWidth} ${style.outlineStyle} ${style.outlineColor}`, shadow: style.boxShadow,
        backdrop: getComputedStyle(element.parentElement).backgroundColor,
        logo: caption.querySelector('img').getBoundingClientRect().right, title: caption.querySelector('strong').getBoundingClientRect().left,
        titleInset: getComputedStyle(caption.querySelector('strong')).paddingLeft };
    });
    // Край — та же линия, что у главного окна, своим цветом темы; вокруг — ореол цветом --window-halo,
    // одинаковый со всех сторон, и примерная тень системы. Главное окно целиком не затемнено.
    expect(frame).toBe(await tokenColor(page, '--frame-line'));
    expect(look.outline).toBe(`1px solid ${frame}`);
    expect(look.shadow.startsWith(`${await tokenColor(page, '--window-halo')} 0px 0px 36px 6px, `)).toBe(true);
    expect(look.backdrop).toBe('rgba(0, 0, 0, 0)');
    // Название в заголовке окна — через 8 от значка, как у главного окна.
    expect(look.title).toBeCloseTo(look.logo, 0); expect(look.titleInset).toBe('8px');
    // Окно отдельно: та же линия края, что у главного окна; ореола нет — под ним нет главного окна.
    await page.goto(`/index.html?theme=${theme}&os=windows#/dialog/create-item`); await enter(page);
    expect(await page.locator('#app-window').evaluate(element => getComputedStyle(element).borderTopColor)).toBe(frame);
  }
});

// Цвет переменной темы в виде, в каком его отдает getComputedStyle.
const tokenColor = (page, name) => page.evaluate(token => {
  const probe = document.createElement('i');
  probe.style.color = `var(${token})`;
  document.body.append(probe);
  const color = getComputedStyle(probe).color;
  probe.remove();
  return color;
}, name);

test('поле поиска на полосе — с рамкой кнопок, щелчок оставляет его на месте и красит рамку; кнопки 30 × 30 без рамки, значки 16', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await page.goto('/index.html?theme=light&os=windows&search-delay=0#/screen/calendar'); await enter(page);
  await page.locator('#scale-picker').selectOption('1');
  const field = root(page).locator('[data-titlebar="search"]'), input = field.locator('.sb-search-input');
  const panel = root(page).locator('.sb-search-panel');
  const look = locator => locator.evaluate(element => {
    const style = getComputedStyle(element), rect = element.getBoundingClientRect();
    return { height: Math.round(rect.height), border: `${style.borderTopWidth} ${style.borderTopStyle} ${style.borderTopColor}`,
      radius: style.borderTopLeftRadius, background: style.backgroundColor, color: style.color };
  });
  // Кнопки темы и масштаба — размера кнопок «Создать» и «Развернуть все» (30 × 30), значок 16, без рамки
  // и фона; под указателем — серая подложка с тем же скруглением 8.
  const button = stage(page).locator('.sb-tree-toolbar .sb-nav-button').first();
  const standard = await look(button);
  const hover = await tokenColor(page, '--hover');
  for (const name of ['theme', 'zoom-out', 'zoom-in']) {
    const control = root(page).locator(`[data-titlebar="${name}"]`);
    const box = await control.boundingBox();
    expect([Math.round(box.width), Math.round(box.height)]).toEqual([30, 30]);
    expect(await control.locator('svg').evaluate(icon => Math.round(icon.getBoundingClientRect().width))).toBe(16);
    expect(await look(control)).toMatchObject({ border: expect.stringMatching(/^0px/), background: 'rgba(0, 0, 0, 0)', radius: standard.radius });
    await control.hover();
    await expect.poll(async () => (await look(control)).background).toBe(hover);
  }
  await page.mouse.move(5, 5);
  // Черты: между темой и масштабом и после «+» перед кнопками окна.
  const rules = await root(page).locator('.sb-titlebar-rule').evaluateAll(items => items.map(item => { const rect = item.getBoundingClientRect(); return [rect.left, rect.right, rect.width, rect.height]; }));
  const at = async name => root(page).locator(`[data-titlebar="${name}"]`).boundingBox();
  const [theme, zoomOut, zoomIn, caption] = [await at('theme'), await at('zoom-out'), await at('zoom-in'), await page.locator('#window-caption').boundingBox()];
  expect(rules.map(rule => [Math.round(rule[2]), Math.round(rule[3])])).toEqual([[1, 18], [1, 18]]);
  expect(rules[0][0]).toBeGreaterThan(theme.x + theme.width); expect(rules[0][1]).toBeLessThan(zoomOut.x);
  expect(rules[1][0]).toBeGreaterThan(zoomIn.x + zoomIn.width); expect(rules[1][1]).toBeLessThan(caption.x);
  expect(rules[1][0] - (zoomIn.x + zoomIn.width)).toBeCloseTo(caption.x - rules[1][1], 0);
  // Поле — белое поле ввода с рамкой и скруглением кнопок: высота 30, не «таблетка».
  const idle = await look(field);
  expect(idle).toEqual({ ...standard, height: 30, background: await tokenColor(page, '--field'), color: idle.color });
  expect(idle.radius).toBe('8px');
  await expect(field.locator('kbd')).toBeVisible();
  // Щелчок не прячет и не растягивает поле: оно на месте и того же размера, рамка синяя, как у полей программы.
  const before = await field.boundingBox();
  await field.click();
  await expect(input).toBeFocused(); await expect(panel).toBeVisible(); await expect(field).toBeVisible();
  expect(await field.boundingBox()).toEqual(before);
  expect((await look(field)).border).toBe(`1px solid ${await tokenColor(page, '--accent')}`);
  await expect(field.locator('kbd')).toBeHidden();
  // Найденное раскрывается списком под полем, через 4 от его края; набор идет в том же поле.
  const list = await panel.boundingBox();
  expect(list.y - (before.y + before.height)).toBeCloseTo(4, 0);
  await page.keyboard.type('отчет');
  await expect(input).toHaveValue('отчет'); await expect(panel.locator('.sb-search-result').first()).toBeVisible();
  // Tab из поля ведет к плиткам «Где искать»; щелчок мимо — по названию программы, оно под затемнением —
  // закрывает список, поле снова обычное.
  await page.keyboard.press('Tab'); await expect(panel.locator('[data-search-tile="all"]')).toBeFocused();
  const name = await root(page).locator('.sb-titlebar-name').boundingBox();
  await page.mouse.click(name.x + name.width / 2, name.y + name.height / 2);
  await expect(panel).toBeHidden(); await expect(input).not.toBeFocused(); await expect(input).toHaveValue('');
  expect(await look(field)).toEqual(idle);
});

test('ручка между свойствами и описанием — плашка с тонкой рамкой на сплошной линии, рамка фокуса только с клавиатуры', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await page.goto('/index.html?theme=light#/screen/constructor-record'); await enter(page);
  await page.locator('#scale-picker').selectOption('1');
  const grip = stage(page).locator('[data-split="properties"]'), side = stage(page).locator('[data-split="record"]');
  const look = locator => locator.evaluate(element => {
    const plate = getComputedStyle(element, '::before'), dots = getComputedStyle(element, '::after');
    return { width: plate.width, height: plate.height, border: `${plate.borderTopWidth} ${plate.borderTopColor}`, radius: plate.borderTopLeftRadius,
      outline: plate.outlineStyle === 'none' ? 'none' : `${plate.outlineWidth} ${plate.outlineColor}`, dots: dots.color,
      line: getComputedStyle(element).backgroundSize };
  });
  const border = await tokenColor(page, '--border'), accent = await tokenColor(page, '--accent');
  // Как была в программе (PropsResizeGrip): плашка 34 × 11, скругление 4, тонкая рамка цвета линии.
  // Линия между свойствами и описанием — сплошная, толщиной 1.
  const plain = await look(grip);
  expect(plain).toMatchObject({ width: '34px', height: '11px', border: `1px ${border}`, radius: '4px', outline: 'none', line: '100% 1px' });
  // Потянули мышью и отпустили: ручка в фокусе для стрелок, но рамки фокуса нет и точки прежнего цвета.
  const drag = async handle => {
    const box = await handle.boundingBox();
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2); await page.mouse.down();
    await page.mouse.move(box.x + box.width / 2 + (handle === side ? -6 : 0), box.y + box.height / 2 + (handle === side ? 0 : 6));
    await page.mouse.up(); await page.mouse.move(5, 5);
    await expect(handle).toBeFocused();
  };
  await drag(grip);
  await expect.poll(() => look(grip)).toEqual(plain);
  // С клавиатуры — тонкая синяя рамка самой плашки, без второй рамки вокруг.
  await page.keyboard.press('ArrowDown');
  await expect.poll(() => look(grip)).toMatchObject({ border: `1px ${accent}`, radius: '4px', outline: 'none', dots: accent });
  // Ручка между таблицей и записью: после мыши рамки нет, с клавиатуры — тонкая и скругленная.
  await drag(side);
  await expect.poll(async () => (await look(side)).outline).toBe('none');
  await page.keyboard.press('ArrowLeft');
  await expect.poll(() => look(side)).toMatchObject({ outline: `1px ${accent}`, radius: '15px' });
});

test('кнопка темы и масштаб «− 100 % +» на полосе действуют как настройки и сочетания клавиш', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await go(page); await page.locator('#scale-picker').selectOption('1');
  const theme = root(page).locator('[data-titlebar="theme"]');
  await expect(theme.locator('[data-icon-resource="IconSun"]')).toHaveCount(1);
  await theme.click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
  await expect(theme).toHaveAttribute('aria-checked', 'true'); await expect(theme).toBeFocused();
  // Луна — ресурс программы IconMoon из Assets/Styles/Icons.axaml.
  await expect(theme.locator('[data-icon-resource="IconMoon"]')).toHaveCount(1);
  await expect(page.locator('#theme-toggle')).toHaveAttribute('aria-checked', 'true');
  await theme.click(); await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');

  const value = root(page).locator('[data-titlebar="zoom-reset"]');
  const rail = () => stage(page).locator('.sb-activity').evaluate(element => element.getBoundingClientRect().width);
  await expect(value).toHaveText('100\u00a0%');
  await root(page).locator('[data-titlebar="zoom-in"]').click(); await root(page).locator('[data-titlebar="zoom-in"]').click();
  await expect(value).toHaveText('120\u00a0%');
  // Масштаб меняет содержимое, а не окно: сцена прежняя, значки на 20 % крупнее.
  expect(await stage(page).evaluate(element => element.getBoundingClientRect().width)).toBeCloseTo(1331, 0);
  expect(await rail()).toBeCloseTo(60, 0);
  for (let step = 0; step < 6; step++) await root(page).locator('[data-titlebar="zoom-out"]').click({ force: true });
  await expect(value).toHaveText('70\u00a0%'); await expect(root(page).locator('[data-titlebar="zoom-out"]')).toBeDisabled();
  // Ползунок «Уровень масштабирования» показывает тот же масштаб и меняет его.
  await choose(page, 'screen/settings-appearance');
  const slider = stage(page).locator('[data-setting="ScaleSlider"]');
  await expect(slider).toHaveValue('70');
  await slider.fill('110'); await expect(value).toHaveText('110\u00a0%');
  // Сочетания работают в окне программы: Ctrl + Plus, Ctrl + Minus, Ctrl + Shift + 0.
  await stage(page).locator('.sb-screen-heading').click();
  await page.keyboard.press('Control+Equal'); await expect(value).toHaveText('120\u00a0%'); await expect(slider).toHaveValue('120');
  await page.keyboard.press('Control+Minus'); await page.keyboard.press('Control+Minus'); await expect(value).toHaveText('100\u00a0%');
  await page.keyboard.press('Control+Equal'); await page.keyboard.press('Control+Shift+Digit0'); await expect(value).toHaveText('100\u00a0%');
  await expect(stage(page).locator('[data-caller="app.globalSearch"]')).toHaveCount(0);
  await choose(page, 'screen/settings-shortcuts');
  await expect(stage(page).locator('[data-caller="app.globalSearch"] .sb-settings-key')).toHaveText(['Ctrl', 'Shift', 'F']);
});

test('общий поиск ищет только данные: группы, коллекции, свойства и записи, разделы и переход к найденному', async ({ page }) => {
  await go(page);
  const panel = root(page).locator('.sb-search-panel'), input = root(page).locator('.sb-titlebar-search .sb-search-input');
  const results = panel.locator('.sb-search-result'), count = panel.locator('.sb-search-count');
  // Запрос набирают в самом поле на полосе: подпись «Поиск по данным» — подсказка пустого поля.
  await expect(input).toHaveAttribute('placeholder', 'Поиск по данным'); await expect(input).toHaveValue('');
  await page.keyboard.press('Control+Shift+F');
  await expect(panel).toBeVisible(); await expect(input).toBeFocused(); await expect(input).toHaveAttribute('aria-expanded', 'true');
  // Где ищет поиск — плитками «Где искать» над списком: название, сколько этого в базе и что ищется;
  // «Все» выбрана, других кнопок разделов нет. Полностью «где ищет» — в подсказке плитки; углы — 8.
  const tile = name => panel.locator(`[data-search-tile="${name}"]`), amounts = panel.locator('.sb-search-tile-count');
  await expect(panel.locator('.sb-search-scopes, [data-search-scope]')).toHaveCount(0);
  await expect(panel.locator('.sb-search-tile-title')).toHaveText(['Все', 'Группы', 'Коллекции', 'Свойства', 'Записи']);
  await expect(panel.locator('.sb-search-tile-hint')).toHaveText(['везде сразу', 'по названию', 'по названию', 'название и тип', 'все значения']);
  await expect(amounts).toHaveText(['19', '1', '2', '9', '7']);
  // Число — на своей строке между названием и подсказкой, во всю ширину плитки: ничего не обрезано.
  expect(await panel.locator('.sb-search-tile').evaluateAll(items => items.map(item => {
    const [top, count, hint] = ['.sb-search-tile-top', '.sb-search-tile-count', '.sb-search-tile-hint'].map(part => item.querySelector(part).getBoundingClientRect());
    const number = item.querySelector('.sb-search-tile-count');
    return top.bottom <= count.top && count.bottom <= hint.top && Math.round(count.width) === Math.round(hint.width) && number.scrollWidth <= number.clientWidth;
  }))).toEqual([true, true, true, true, true]);
  await expect(tile('all')).toHaveAttribute('aria-checked', 'true');
  await expect(tile('property')).toHaveAttribute('title', 'Свойства: по названию и типу («Дата», «Файл», «Пользователь»…)');
  expect(await tile('all').evaluate(element => getComputedStyle(element).borderRadius)).toBe('8px');
  // Справки «Как уточнить поиск» нет: пока ничего не искали, в панели одна «Где искать»; она над списком,
  // не прокручивается с ним и отделена линией.
  expect(await panel.locator('.sb-search-section').evaluateAll(items => items.map(item => item.getAttribute('aria-label')))).toEqual(['Где искать']);
  await expect(panel.locator('.sb-search-results .sb-search-tiles')).toHaveCount(0);
  expect(await panel.locator('.sb-search-where').evaluate(element => getComputedStyle(element).borderBottomStyle)).toBe('solid');
  await expect(panel.locator('.sb-search-about, [data-search-option], .sb-search-explain, [data-search-toggle], .sb-search-example')).toHaveCount(0);
  // Плитка выбирает раздел: набранный запрос ищет только там, плитки остаются, выбор прежний.
  await tile('record').click(); await expect(input).toBeFocused(); await expect(tile('record')).toHaveAttribute('aria-checked', 'true');
  await input.fill('материал'); await expect(panel.locator('.sb-search-tile')).toHaveCount(5);
  await expect(tile('record')).toHaveAttribute('aria-checked', 'true'); await expect(results).toHaveCount(2);
  await tile('all').click(); await input.fill('');
  // С клавиатуры: Tab из поля — к выбранной плитке, стрелки и Home переключают раздел.
  await input.press('Tab'); await expect(tile('all')).toBeFocused();
  await page.keyboard.press('ArrowRight'); await expect(tile('group')).toBeFocused(); await expect(tile('group')).toHaveAttribute('aria-checked', 'true');
  await page.keyboard.press('Home'); await expect(tile('all')).toBeFocused(); await expect(tile('all')).toHaveAttribute('aria-checked', 'true');
  // Клавиши внизу — плашки одной высоты, стрелки — значками программы.
  const keys = panel.locator('.sb-search-keys kbd');
  expect(await keys.evaluateAll(items => items.map(item => [item.textContent, item.querySelector('[data-icon-resource]')?.dataset.iconResource || '',
    Math.round(item.getBoundingClientRect().width), Math.round(item.getBoundingClientRect().height)]))).toEqual([
    ['', 'IconArrowUp', 16, 16], ['', 'IconArrowDown', 16, 16], ['Enter', '', expect.any(Number), 16], ['Esc', '', expect.any(Number), 16]]);
  await expect(panel.locator('.sb-search-key > span')).toHaveText(['выбрать', 'открыть', 'закрыть']);
  // Настройки и инструкция в поиск не входят. Ответ «нет» — только по центру панели.
  await input.fill('масштаб');
  await expect(panel.locator('.sb-search-empty')).toHaveText('Таких данных нетПроверьте написание или уберите часть условий.');
  await expect(count).toHaveText('');

  // Одно слово находит коллекции и записи: у записи видно свойство, в котором совпало. На плитках —
  // сколько найдено в разделе; раздел без найденного серый.
  await input.fill('материал');
  await expect(panel.locator('.sb-search-group')).toHaveCount(2);
  expect(await panel.locator('.sb-search-group').evaluateAll(groups => groups.map(group => group.getAttribute('aria-label')))).toEqual(['Коллекции', 'Записи']);
  await expect(amounts).toHaveText(['4', '0', '2', '0', '2']);
  const muted = await tokenColor(page, '--muted'), heading = await tokenColor(page, '--heading');
  expect(await panel.locator('.sb-search-tile:not([aria-checked=true])').evaluateAll(items => items.map(item => [
    item.dataset.searchTile, item.classList.contains('sb-search-tile-empty'), getComputedStyle(item.querySelector('.sb-search-tile-count')).color]))).toEqual([
    ['group', true, muted], ['collection', false, heading], ['property', true, muted], ['record', false, heading]]);
  await expect(results.locator('.sb-search-title')).toHaveText(['Рабочие материалы', 'Справочник материалов', 'Комплект рабочих материалов', 'План первого этапа']);
  await expect(results.nth(3).locator('.sb-search-context')).toContainText('Описание:');
  await expect(results.nth(3).locator('mark').first()).toHaveText('материал');
  await expect(results.nth(2).locator('.sb-search-place')).toHaveText('Рабочий проект › Рабочие материалы');
  await expect(results.nth(2).locator('.sb-search-place')).toHaveAttribute('title', 'Демонстрационная база › Рабочий проект › Рабочие материалы');
  await expect(results.first().locator('.sb-search-place')).toHaveText('Рабочий проект');
  await expect(results.first().locator('.sb-search-context')).toHaveText('9 свойств · 7 записей');
  // Плитка оставляет только свои строки; стрелки переключают разделы.
  await tile('collection').click(); await expect(input).toBeFocused();
  await expect(results).toHaveCount(2); await expect(count).toHaveText('Найдено: 2 из 4');
  await input.press('ArrowDown'); await input.press('Enter');
  await expect(panel).toBeHidden(); await expect(page.locator('#view-picker')).toHaveValue('screen/constructor');
  await expect(stage(page).locator('[data-sb-title="collection"]')).toHaveText('Справочник материалов');
  // Коллекция выделена в дереве так же, как щелчком, без подсветки найденного.
  await expect(stage(page).locator('.sb-tree-collection[data-name="Справочник материалов"]')).toHaveClass(/sb-selected/);
  await expect(stage(page).locator('.sb-tree-collection[data-name="Рабочие материалы"]')).not.toHaveClass(/sb-selected/);
  await expect(stage(page).locator('.sb-search-found')).toHaveCount(0);

  await root(page).locator('[data-titlebar="search"]').click(); await expect(input).toBeFocused();
  await expect(tile('collection')).toHaveAttribute('aria-checked', 'true');
  await input.fill('пользователь');
  await expect(panel.locator('.sb-search-empty')).toContainText('В разделе «Коллекции» таких данных нет');
  await expect(panel.locator('.sb-search-empty')).toContainText('В других разделах — 2: выберите «Все».');
  await input.press('Tab'); await expect(tile('collection')).toBeFocused();
  await page.keyboard.press('Home'); await expect(tile('all')).toBeFocused(); await expect(tile('all')).toHaveAttribute('aria-checked', 'true');
  await page.keyboard.press('ArrowRight'); await expect(tile('group')).toHaveAttribute('aria-checked', 'true'); await expect(tile('group')).toBeFocused();
  await page.keyboard.press('Home');
  // Свойства находятся и по типу; свойство открывается заголовком столбца в таблице.
  await expect(results.locator('.sb-search-title')).toHaveText(['Исполнитель', 'Назначил']);
  await expect(results.first().locator('.sb-search-context')).toContainText('Тип «Пользователь»');
  await input.focus(); await input.press('Enter');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor');
  await expect(stage(page).locator('.sb-column-heading[data-column="executor"]')).toHaveClass(/sb-search-found/);

  // [свойство:значение]: подсказка дописывает свойство и значение.
  await root(page).locator('[data-titlebar="search"]').click(); await input.fill('');
  await input.pressSequentially('[Ста');
  await expect(panel.locator('.sb-search-suggestion[aria-selected="true"]')).toContainText('[Статус:');
  await expect(panel.locator('.sb-search-suggestion').first()).toContainText('тип «Статус»');
  await input.press('Tab'); await expect(input).toHaveValue('[Статус:');
  await expect(results).toHaveCount(0); await expect(count).toHaveText('Допишите условие или выберите подсказку');
  await expect(panel.locator('.sb-search-suggestion .sb-search-token')).toHaveText(['[Статус:В работе]', '[Статус:Запланировано]', '[Статус:Выполнено]']);
  await expect(panel.locator('.sb-search-suggestion').first()).toContainText('2 записи');
  await input.press('Enter'); await expect(input).toHaveValue('[Статус:В работе] ');
  await expect(results.locator('.sb-search-title')).toHaveText(['План первого этапа', 'Проверка спецификации']);
  await expect(amounts).toHaveText(['2', '0', '0', '0', '2']);
  // Фраза, исключение, место в дереве и ИЛИ — как в Obsidian; регистр букв не важен.
  for (const [query, titles] of [
    ['"исходные данные"', ['План первого этапа']],
    ['комплект -[Статус:Выполнено]', ['Комплект рабочих материалов', 'План первого этапа']],
    ['коллекция:"Рабочие материалы" отчет', ['Отчет по этапу']],
    ['[Статус:Выполнено] ИЛИ [Статус:"В работе"]', ['План первого этапа', 'Проверка спецификации', 'Выпуск комплекта']],
    ['ПЛАН ПЕРВОГО', ['План первого этапа']],
    // Слово совпадает с началом слова: «план» не находит «Запланировано»; число — в любом месте.
    ['план', ['План первого этапа']],
    ['024.07', ['Отчет по этапу']],
  ]) {
    await input.fill(query);
    await expect(results.locator('.sb-search-title')).toHaveText(titles);
  }
  // Запись выделена в таблице, как щелчком по ее номеру, и открыта на странице записи; совпавшее
  // свойство подсвечено.
  await input.fill('ПР-024.07');
  await expect(results.first().locator('.sb-search-context')).toContainText('Обозначение: ПР-024.07');
  await input.press('Enter');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-record');
  await expect(stage(page).locator('.sb-record-pane [data-record-field="title"]')).toHaveValue('Отчет по этапу');
  await expect(stage(page).locator('.sb-constructor-table tr.sb-current-record')).toHaveAttribute('data-record-id', '7');
  await expect(stage(page).locator('.sb-record-pane .sb-property-card[data-property="code"]')).toHaveClass(/sb-search-found/);
  // Пустой запрос показывает недавние; щелчок по недавнему запросу выполняет его.
  await page.keyboard.press('Control+Shift+F'); await input.fill('');
  await expect(panel.locator('.sb-search-recent')).toHaveText(['ПР-024.07', 'пользователь', 'материал']);
  await panel.locator('.sb-search-recent', { hasText: 'ПР-024.07' }).click(); await expect(input).toBeFocused();
  await expect(input).toHaveValue('ПР-024.07'); await expect(results.locator('.sb-search-title')).toHaveText(['Отчет по этапу']);
  await input.fill('[Статус:В работе]'); await expect(results).toHaveCount(2);
  // Escape закрывает только поиск: окно без панелей просмотра остается развернутым.
  await page.locator('#window-max').click(); await expect(page.locator('.studio-bar')).toBeHidden();
  await page.keyboard.press('Control+Shift+F'); await expect(input).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(panel).toBeHidden(); await expect(page.locator('.studio-bar')).toBeHidden();
  // Поле отпускает фокус и снова показывает подпись; запрос вернется при следующем открытии.
  await expect(input).not.toBeFocused(); await expect(input).toHaveValue(''); await expect(input).toHaveAttribute('aria-expanded', 'false');
  await page.keyboard.press('Control+Shift+F'); await expect(input).toHaveValue('[Статус:В работе]');
  await page.keyboard.press('Escape');
  // «Очистить» убирает недавние запросы вместе с заголовком, курсор остается в поле.
  await page.keyboard.press('Control+Shift+F'); await input.fill('');
  await panel.locator('[data-search-clear="recent"]').click(); await expect(input).toBeFocused();
  await expect(panel.locator('.sb-search-recent')).toHaveCount(0);
  await expect(panel.locator('[role="group"][aria-label="Недавние запросы"]')).toHaveCount(0);
  await page.keyboard.press('Escape');
});

test('пока база ищет записи, «Поиск…» стоит только по центру панели, а выбор строки не сбивается', async ({ page }) => {
  // Медленная база: записи приходят через 2,5 с после паузы в наборе.
  await page.goto('/index.html?theme=light&search-delay=2500#/screen/constructor'); await enter(page);
  const panel = root(page).locator('.sb-search-panel'), input = root(page).locator('.sb-titlebar-search .sb-search-input');
  const count = panel.locator('.sb-search-count'), amounts = panel.locator('.sb-search-tile-count');
  const words = () => panel.evaluate(element => ({ search: (element.textContent.match(/Поиск…/g) || []).length, old: /Ищу|ищу/.test(element.textContent) }));
  await page.keyboard.press('Control+Shift+F');
  // Ничего другого не найдено: по центру — «Поиск…», нижняя строка слова не повторяет.
  await input.fill('масштаб');
  await expect(panel.locator('.sb-search-searching')).toHaveText('Поиск…');
  await expect(count).toHaveText('');
  expect(await words()).toEqual({ search: 1, old: false });
  // База прошла все и ничего не нашла.
  await expect(panel.locator('.sb-search-empty strong')).toHaveText('Таких данных нет', { timeout: 8000 });
  await expect(panel.locator('.sb-search-searching')).toHaveCount(0);
  await expect(count).toHaveText('');
  // Коллекции нашлись сразу, записи еще ищутся: «Поиск…» под найденным, у «Все» и «Записи» вместо числа «…».
  await input.fill('материал');
  await expect(panel.locator('.sb-search-group')).toHaveCount(1);
  await expect(panel.locator('.sb-search-pending')).toHaveText('Поиск…');
  await expect(amounts).toHaveText(['…', '0', '2', '0', '…']);
  await expect(count).toHaveText('Найдено: 2');
  expect(await words()).toEqual({ search: 1, old: false });
  // Строка, выбранная до ответа базы, остается выбранной, когда записи пришли.
  await input.press('ArrowDown');
  const active = panel.locator('.sb-search-result[aria-selected="true"] .sb-search-title');
  await expect(active).toHaveText('Справочник материалов');
  await expect(panel.locator('.sb-search-group')).toHaveCount(2, { timeout: 8000 });
  await expect(panel.locator('.sb-search-pending')).toHaveCount(0);
  await expect(amounts).toHaveText(['4', '0', '2', '0', '2']);
  await expect(count).toHaveText('Найдено: 4');
  await expect(active).toHaveText('Справочник материалов');
  expect(await words()).toEqual({ search: 0, old: false });
  // В разделе «Записи» ожидание тоже по центру; записей нет — так и сказано, с числом в других разделах.
  await panel.locator('[data-search-tile="record"]').click();
  await input.fill('справочник');
  await expect(panel.locator('.sb-search-searching')).toHaveText('Поиск…');
  await expect(panel.locator('.sb-search-empty strong')).toHaveText('В разделе «Записи» таких данных нет', { timeout: 8000 });
  await expect(panel.locator('.sb-search-empty span')).toHaveText('В других разделах — 1: выберите «Все».');
  await expect(count).toHaveText('');
  // Каждое открытие панели ищет записи заново, как программа.
  await page.keyboard.press('Escape'); await page.keyboard.press('Control+Shift+F');
  await expect(panel.locator('.sb-search-searching')).toHaveText('Поиск…');
});

test('найденные группа и запись выделены так же, как щелчком: строка дерева, строка списка и карточка', async ({ page }) => {
  await page.goto('/index.html?theme=light&search-delay=0#/screen/constructor-list'); await enter(page);
  const panel = root(page).locator('.sb-search-panel'), input = root(page).locator('.sb-titlebar-search .sb-search-input');
  const first = panel.locator('.sb-search-result').first().locator('.sb-search-title');
  const group = stage(page).locator('.sb-tree-group[data-name="Рабочий проект"]');
  // Группа раскрыта и выделена строкой дерева, открытая коллекция остается открытой.
  await page.keyboard.press('Control+Shift+F');
  await input.fill('проект');
  await expect(first).toHaveText('Рабочий проект');
  await input.press('Enter');
  await expect(panel).toBeHidden(); await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-list');
  await expect(group).toHaveClass(/sb-selected/); await expect(group).toHaveAttribute('aria-expanded', 'true');
  await expect(stage(page).locator('.sb-tree-collection.sb-selected')).toHaveCount(0);
  await expect(stage(page).locator('.sb-search-found')).toHaveCount(0);
  // Щелчок по дереву возвращает выделение к открытой коллекции.
  await stage(page).locator('.sb-tree-collection[data-name="Рабочие материалы"]').click();
  await expect(group).not.toHaveClass(/sb-selected/);
  await expect(stage(page).locator('.sb-tree-collection[data-name="Рабочие материалы"]')).toHaveClass(/sb-selected/);
  // В «Списке» запись выделена строкой, как щелчком, и открыта на странице записи.
  await page.keyboard.press('Control+Shift+F');
  await input.fill('Выпуск комплекта');
  await expect(first).toHaveText('Выпуск комплекта');
  await input.press('Enter');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-record');
  await expect(stage(page).locator('.sb-constructor-list-row.sb-current-record')).toHaveAttribute('data-record-id', '6');
  await expect(stage(page).locator('.sb-record-pane [data-record-field="title"]')).toHaveValue('Выпуск комплекта');
  // В «Карточках» — карточкой.
  await stage(page).locator('[data-sb-collection-view]').selectOption('Карточки');
  await page.keyboard.press('Control+Shift+F');
  await input.fill('Согласование');
  await expect(first).toHaveText('Согласование исходных данных');
  await input.press('Enter');
  await expect(stage(page).locator('.sb-constructor-card.sb-current-record')).toHaveAttribute('data-record-id', '2');
  await expect(stage(page).locator('.sb-constructor-card.sb-current-record')).toBeInViewport();
});

test('запись, скрытую отбором таблицы, поиск открывает на странице записи и отбор не меняет', async ({ page }) => {
  await page.goto('/index.html?theme=light&search-delay=0#/screen/constructor'); await enter(page);
  const row = id => stage(page).locator(`.sb-constructor-table tr[data-record-id="${id}"]`);
  // Отбор столбца «Статус»: только «В работе» — записи 1 и 4.
  await stage(page).locator('.sb-column-heading[data-column="status"]').click();
  const menu = page.locator('#column-menu');
  await menu.getByRole('searchbox', { name: 'Поиск значений' }).fill('В работе');
  await menu.getByRole('button', { name: 'Готово' }).click();
  await expect(row(7)).toBeHidden(); await expect(row(1)).toBeVisible();
  const panel = root(page).locator('.sb-search-panel'), input = root(page).locator('.sb-titlebar-search .sb-search-input');
  await page.keyboard.press('Control+Shift+F'); await input.fill('ПР-024.07');
  await expect(panel.locator('.sb-search-result').first().locator('.sb-search-title')).toHaveText('Отчет по этапу');
  await input.press('Enter');
  await expect(stage(page).locator('.sb-record-pane [data-record-field="code"]')).toHaveValue('ПР-024.07');
  await expect(row(7)).toBeHidden(); await expect(row(1)).toBeVisible(); await expect(row(4)).toBeVisible();
  await expect(page.locator('#workbench-status')).toHaveText('Запись скрыта отбором таблицы: она открыта на странице записи, отбор не изменен.');
  // Видимая запись открывается без этого сообщения.
  await page.locator('#workbench-status').evaluate(element => { element.textContent = ''; });
  await page.keyboard.press('Control+Shift+F'); await input.fill('ПР-024.04');
  await expect(panel.locator('.sb-search-result').first().locator('.sb-search-title')).toHaveText('Проверка спецификации');
  await input.press('Enter');
  await expect(row(4)).toHaveClass(/sb-current-record/);
  await expect(page.locator('#workbench-status')).toHaveText('');
});

test('пока открыт поиск, затемнено все окно, и место кнопок окна тоже; кнопки окна над затемнением; щелчок по затемнению только закрывает поиск', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await page.goto('/index.html?theme=light&os=windows&search-delay=0#/screen/constructor'); await enter(page);
  await page.locator('#scale-picker').selectOption('1');
  const panel = root(page).locator('.sb-search-panel'), scrim = root(page).locator('.sb-window > .sb-search-scrim');
  const barScrim = root(page).locator('.sb-titlebar > .sb-search-scrim');
  const at = (x, y) => page.evaluate(([x, y]) => { const element = document.elementFromPoint(x, y); return element?.closest('.sb-search-scrim') ? 'scrim' : element?.closest('.sb-search-panel') ? 'panel' : element?.closest('.sb-titlebar') ? 'bar' : element?.closest('#window-caption') ? 'caption' : element?.closest('.sb-stage') ? 'stage' : 'other'; }, [x, y]);
  // Что лежит под верхним элементом точки: затемнение под кнопкой окна видно сквозь ее прозрачный фон.
  const dimmedUnder = (x, y) => page.evaluate(([x, y]) => document.elementsFromPoint(x, y).some(element => element.matches('.sb-titlebar > .sb-search-scrim')), [x, y]);
  const center = box => [box.x + box.width / 2, box.y + box.height / 2];
  const row = stage(page).locator('.sb-constructor-table tr[data-record-id="4"] .sb-number-cell button');
  const rowPoint = center(await row.boundingBox());
  await expect(scrim).toBeHidden(); await expect(barScrim).toBeHidden();
  expect(await at(...rowPoint)).toBe('stage');
  // Фокус был на кнопке над деревом: щелчок по затемнению вернет его туда.
  const create = stage(page).locator('.sb-tree-toolbar .sb-nav-button').first();
  await create.focus();
  await page.keyboard.press('Control+Shift+F');
  await expect(panel).toBeVisible(); await expect(scrim).toBeVisible(); await expect(barScrim).toBeVisible();
  // Затемнение накрывает всю рабочую область под полосой: 1331 × 813, и всю полосу 1331 × 40, вместе
  // с местом кнопок окна Windows (3 × 46); цвет — затемнение за окнами макета.
  const [win, layer, barLayer] = [await root(page).locator('.sb-window').boundingBox(), await scrim.boundingBox(), await barScrim.boundingBox()];
  expect([layer.x - win.x, layer.y - win.y, layer.width, layer.height].map(Math.round)).toEqual([0, 40, 1331, 813]);
  expect([barLayer.x - win.x, barLayer.y - win.y, barLayer.width, barLayer.height].map(Math.round)).toEqual([0, 0, 1331, 40]);
  for (const element of [scrim, barScrim]) expect(await element.evaluate(element => getComputedStyle(element).backgroundColor)).toBe(await tokenColor(page, '--overlay'));
  // Поле, кнопки окна и список найденного — над затемнением; значок с названием, тема, масштаб, угол
  // полосы за скруглением поля и таблица — под ним.
  const field = await root(page).locator('[data-titlebar="search"]').boundingBox();
  expect(await at(...center(field))).toBe('bar');
  expect(await at(field.x + 1, field.y + 1)).toBe('scrim');
  expect(await at(...center(await root(page).locator('[data-titlebar="theme"]').boundingBox()))).toBe('scrim');
  expect(await at(...center(await root(page).locator('.sb-titlebar-name').boundingBox()))).toBe('scrim');
  expect(await at(...center(await root(page).locator('[data-titlebar="zoom-in"]').boundingBox()))).toBe('scrim');
  for (const id of ['#window-close', '#window-min']) {
    const point = center(await page.locator(id).boundingBox());
    expect(await at(...point)).toBe('caption');
    expect(await dimmedUnder(...point)).toBe(true);
  }
  expect(await at(...center(await panel.boundingBox()))).toBe('panel');
  expect(await at(...rowPoint)).toBe('scrim');
  // Щелчок по затемненной кнопке темы только закрывает поиск: тема прежняя.
  await page.mouse.click(...center(await root(page).locator('[data-titlebar="theme"]').boundingBox()));
  await expect(panel).toBeHidden(); await expect(barScrim).toBeHidden();
  expect(await page.evaluate(() => document.documentElement.dataset.theme)).toBe('light');
  await create.focus();
  await page.keyboard.press('Control+Shift+F');
  await expect(panel).toBeVisible();
  // Щелчок по затемнению над строкой 4 закрывает поиск, строку не открывает, фокус — на прежнем месте.
  await page.mouse.click(...rowPoint);
  await expect(panel).toBeHidden(); await expect(scrim).toBeHidden();
  await expect(create).toBeFocused();
  expect(new URL(page.url()).hash).toBe('#/screen/constructor');
  await expect(stage(page).locator('.sb-constructor-table tr[data-record-id="4"]')).not.toHaveClass(/sb-current-record/);
  // Следующий щелчок уже попадает в таблицу.
  await page.mouse.click(...rowPoint);
  await expect.poll(() => new URL(page.url()).hash).toBe('#/screen/constructor-record');
  // В macOS полоса затемнена тоже целиком; светофор слева — над затемнением.
  await page.goto('/index.html?theme=light&os=mac&search-delay=0#/screen/constructor'); await enter(page);
  await page.keyboard.press('Control+Shift+F');
  await expect(barScrim).toBeVisible();
  const [macWin, macBar] = [await root(page).locator('.sb-window').boundingBox(), await barScrim.boundingBox()];
  expect([macBar.x - macWin.x, macBar.y - macWin.y, macBar.width, macBar.height].map(Math.round)).toEqual([0, 0, 1331, 40]);
  const light = center(await page.locator('#window-close').boundingBox());
  expect(await at(...light)).toBe('caption');
  expect(await dimmedUnder(...light)).toBe(true);
  expect(await at(...center(await root(page).locator('.sb-titlebar-icon').boundingBox()))).toBe('scrim');
  // В темной теме затемнение сильнее — свой цвет темы.
  await page.goto('/index.html?theme=dark&os=windows&search-delay=0#/screen/constructor'); await enter(page);
  await page.keyboard.press('Control+Shift+F');
  await expect(scrim).toBeVisible(); await expect(barScrim).toBeVisible();
  for (const element of [scrim, barScrim]) expect(await element.evaluate(element => getComputedStyle(element).backgroundColor)).toBe(await tokenColor(page, '--overlay'));
  // Переход к найденному убирает затемнение.
  await root(page).locator('.sb-titlebar-search .sb-search-input').fill('ПР-024.03');
  await panel.locator('.sb-search-result').first().waitFor();
  await page.keyboard.press('Enter');
  await expect(scrim).toBeHidden(); await expect(barScrim).toBeHidden();
});

test('панели начинаются сразу под полосой заголовка, вплотную к кнопкам окна; по бокам и снизу — зазор 6', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await page.goto('/index.html?theme=light&os=windows#/screen/constructor'); await enter(page);
  await page.locator('#scale-picker').selectOption('1');
  const [win, caption, navigation, content] = [await root(page).locator('.sb-window').boundingBox(), await page.locator('#window-caption').boundingBox(),
    await stage(page).locator('.pane-navigation').boundingBox(), await stage(page).locator('.sb-collection-pane').boundingBox()];
  expect(Math.round(caption.y + caption.height - win.y)).toBe(40);
  for (const pane of [navigation, content]) {
    expect(Math.round(pane.y - win.y)).toBe(40);
    expect(Math.round(win.y + win.height - (pane.y + pane.height))).toBe(6);
  }
  expect(Math.round(navigation.x - win.x)).toBe(6);
  expect(Math.round(win.x + win.width - (content.x + content.width))).toBe(6);
  // Под крестиком — сама панель, а не подложка окна.
  const [closeX, closeBottom] = [caption.x + caption.width - 23, caption.y + caption.height + 1];
  expect(await page.evaluate(([x, y]) => Boolean(document.elementFromPoint(x, y)?.closest('.sb-collection-pane')), [closeX, closeBottom])).toBe(true);
});

test('у записи — значки разделов календаря, задач и конструктора; Enter открывает ее там, где пользователь', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await page.goto('/index.html?theme=light&os=windows&search-delay=0#/screen/calendar-week'); await enter(page);
  await page.locator('#scale-picker').selectOption('1');
  const panel = root(page).locator('.sb-search-panel'), input = root(page).locator('.sb-titlebar-search .sb-search-input');
  const status = page.locator('#workbench-status');
  const find = async text => {
    await page.keyboard.press('Control+Shift+F'); await input.fill(text);
    const result = panel.locator('.sb-search-result').first();
    await expect(result.locator('.sb-search-title')).not.toHaveText('');
    return result;
  };
  // Пустая панель: где искать — пятью плитками, рамки-пояснения нет.
  await page.keyboard.press('Control+Shift+F');
  await expect(panel.locator('.sb-search-tile')).toHaveCount(5); await expect(panel.locator('.sb-search-about')).toHaveCount(0);
  // Справа под путем — значки разделов без текста, в порядке и цветах левой панели; дата, исполнитель
  // и стадия — в подсказке.
  let result = await find('ПР-024.07');
  await expect(result.locator('.sb-search-title')).toHaveText('Отчет по этапу');
  const marks = result.locator('.sb-search-mark');
  expect(await marks.evaluateAll(items => items.map(item => [item.dataset.searchOpen, item.title, item.textContent]))).toEqual([
    ['calendar', 'Календарь · 10.12.2026', ''], ['task', 'Задача · Иванов, Запланировано', ''], ['constructor', 'Конструктор', '']]);
  const rail = await page.evaluate(() => Object.fromEntries(['calendar', 'tasks', 'constructor'].map(name =>
    [name, getComputedStyle(document.querySelector(`.sb-activity-button[data-module="${name}"] svg`)).color])));
  expect(await marks.evaluateAll(items => items.map(item => getComputedStyle(item.querySelector('svg')).color))).toEqual([rail.calendar, rail.tasks, rail.constructor]);
  expect(await marks.evaluateAll(items => items.map(item => { const box = item.getBoundingClientRect(), icon = item.querySelector('svg').getBoundingClientRect(); return [box.width, box.height, icon.width]; })))
    .toEqual([[20, 20, 14], [20, 20, 14], [20, 20, 14]]);
  await marks.first().hover();
  await expect.poll(() => marks.first().evaluate(item => getComputedStyle(item).borderTopLeftRadius)).toBe('8px');
  // В календаре Enter ведет к событию: вид прежний (неделя), дата — неделя события, событие выделено, как щелчком.
  await input.press('Enter');
  await expect.poll(() => new URL(page.url()).hash).toBe('#/screen/calendar-week');
  await expect(stage(page).locator('.sb-screen-heading')).toHaveText('7 дек. – 13 дек. 2026');
  const event = stage(page).locator('[data-calendar-select="7"]');
  await expect(event).toHaveAttribute('aria-selected', 'true'); await expect(event).toBeFocused();
  await expect(stage(page).locator('[data-calendar-select][aria-selected="true"]')).toHaveCount(1);
  // В «Годе» событий нет: раскрыт день события.
  await choose(page, 'screen/calendar-year');
  await find('ПР-024.05'); await input.press('Enter');
  await expect(stage(page).locator('.sb-extra-year-cell[open] > summary')).toHaveAttribute('aria-label', '06.12.2026');
  // В задачах — карточка задачи выделена, как щелчком.
  await choose(page, 'screen/tasks');
  await find('ПР-024.06'); await input.press('Enter');
  await expect.poll(() => new URL(page.url()).hash).toBe('#/screen/tasks');
  const card = stage(page).locator('.sb-task-card[data-record-id="6"]');
  await expect(card).toHaveClass(/sb-task-selected/); await expect(card).toBeFocused();
  await expect(stage(page).locator('.sb-task-selected')).toHaveCount(1);
  // Задача, скрытая отбором раздела, открывается в конструкторе, отбор не меняется.
  await stage(page).locator('[data-sb-task-filter]').selectOption('В работе');
  await find('ПР-024.06'); await input.press('Enter');
  await expect.poll(() => new URL(page.url()).hash).toBe('#/screen/constructor-record');
  await expect(stage(page).locator('.sb-record-pane [data-record-field="code"]')).toHaveValue('ПР-024.06');
  await expect(status).toHaveText('Задача скрыта отбором «В работе»: запись открыта в конструкторе, отбор не изменен.');
  // В конструкторе Enter открывает запись в конструкторе; щелчок по метке — там, где метка.
  await status.evaluate(element => { element.textContent = ''; });
  result = await find('ПР-024.03');
  // Календарь открывается в последнем своем виде — здесь «Год»: раскрыт день события.
  await result.locator('[data-search-open="calendar"]').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/screen/calendar-year');
  await expect(stage(page).locator('.sb-extra-year-cell[open] > summary')).toHaveAttribute('aria-label', '05.12.2026');
  await expect(status).toHaveText('');
  result = await find('ПР-024.01');
  await result.locator('[data-search-open="task"]').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/screen/tasks');
  await expect(stage(page).locator('.sb-task-card[data-record-id="1"]')).toHaveClass(/sb-task-selected/);
  // Из календаря значок конструктора открывает запись в конструкторе.
  await choose(page, 'screen/calendar');
  result = await find('ПР-024.02');
  await result.locator('[data-search-open="constructor"]').click();
  await expect.poll(() => new URL(page.url()).hash).toBe('#/screen/constructor-record');
  await expect(stage(page).locator('.sb-record-pane [data-record-field="code"]')).toHaveValue('ПР-024.02');
  await expect(stage(page).locator('.sb-constructor-table tr[data-record-id="2"]')).toHaveClass(/sb-current-record/);
  // Своих полей поиска у календаря и задач нет: ищет общий поиск на полосе.
  for (const view of ['screen/calendar', 'screen/calendar-week', 'screen/tasks']) {
    await choose(page, view);
    await expect(stage(page).locator('.sb-screen-navbar .sb-screen-search')).toHaveCount(0);
  }
});

test('переходы к записям не переносят значения одной записи в другую и не откатывают правку', async ({ page }) => {
  await page.goto('/index.html?theme=light&search-delay=0#/screen/constructor'); await enter(page);
  const panel = root(page).locator('.sb-search-panel'), input = root(page).locator('.sb-titlebar-search .sb-search-input');
  const first = panel.locator('.sb-search-result').first().locator('.sb-search-title');
  const field = key => stage(page).locator(`.sb-record-pane [data-record-field="${key}"]`);
  const hide = () => stage(page).locator('[aria-label="Скрыть страницу записи"]').click();
  const find = async (query, title) => {
    await page.keyboard.press('Control+Shift+F'); await input.fill(query);
    await expect(first).toHaveText(title); await input.press('Enter');
  };
  await find('ПР-024.07', 'Отчет по этапу');
  await expect(field('code')).toHaveValue('ПР-024.07');
  // Страница записи скрыта, затем открыта другая запись: у нее свои значения.
  await hide(); await expect(page.locator('#view-picker')).toHaveValue('screen/constructor');
  await find('Выпуск комплекта', 'Выпуск комплекта');
  await expect(field('title')).toHaveValue('Выпуск комплекта'); await expect(field('code')).toHaveValue('ПР-024.06');
  // Правка на странице записи остается и после возврата к таблице.
  await field('title').fill('Выпуск комплекта, исправлено'); await field('title').press('Tab');
  await hide();
  await expect(stage(page).locator('input[data-cell="title"][data-id="6"]')).toHaveValue('Выпуск комплекта, исправлено');
  await expect(stage(page).locator('input[data-cell="title"][data-id="7"]')).toHaveValue('Отчет по этапу');
  await expect(stage(page).locator('input[data-cell="code"][data-id="7"]')).toHaveValue('ПР-024.07');
});

test('каталог находит экран по названию, листание идет по списку', async ({ page }) => {
  await go(page); await page.keyboard.press('Control+k');
  await page.locator('#filter').fill('водяной'); await page.locator('#matches button').last().click();
  await expect(page.locator('#library')).toBeHidden();
  await expect(page.locator('#view-title')).toContainText('одяной');
  await choose(page, 'screen/constructor'); await page.locator('#next').click();
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-record');
});

test('меню столбца сортирует и отбирает строки таблицы', async ({ page }) => {
  await go(page);
  const visible = () => stage(page).locator('.sb-constructor-table tbody tr:not(.sb-add-row)').evaluateAll(rows => rows
    .filter(row => row.getClientRects().length).sort((a, b) => a.getBoundingClientRect().top - b.getBoundingClientRect().top)
    .map(row => row.querySelector('[data-cell="title"]').value));
  const initial = await visible(); expect(initial.length).toBe(7);
  const header = stage(page).locator('.sb-constructor-table .sb-column-heading').first();
  const menu = page.locator('#column-menu'), done = menu.locator('[type="submit"]');
  await header.click(); await menu.locator('[data-order="-1"]').click(); await done.click();
  expect(await visible()).toEqual([...initial].sort((a, b) => b.localeCompare(a, 'ru')));
  await header.click(); await menu.locator('input[type="search"]').fill('план'); await done.click();
  expect(await visible()).toEqual(['План первого этапа']);
  await expect(stage(page).locator('.sb-pager')).toContainText('1 – 1 из 7');
});

test('подписи недели и описания расширений — как в программе', async ({ page }) => {
  await go(page, 'screen/calendar-week');
  await expect(stage(page).locator('.sb-week-heading > div').nth(1)).toHaveText('Пн 30');
  await expect(stage(page).locator('.sb-screen-heading')).toHaveText('30 нояб. – 6 дек. 2026');
  await choose(page, 'screen/extensions-docscollection');
  const text = stage(page).locator('.sb-markdown');
  await expect(text.locator('table tr')).toHaveCount(5);
  // Перенос внутри пункта не рвет список: нумерация одна.
  await expect(text.locator('ol').first().locator('li')).toHaveCount(5);
  await choose(page, 'screen/settings-guide');
  await expect(stage(page).locator('blockquote').first()).toContainText('Данные одни, представления разные.');
});

test('пипетка в каталоге меняет цвет своей темы', async ({ page }) => {
  await go(page, 'foundation/colors');
  const before = await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--color-accent').trim());
  await root(page).locator('[data-color-token="ColorAccent"][data-color-theme="dark"]').fill('#aa5500');
  const accent = () => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--color-accent').trim());
  expect(await accent()).toBe(before);
  await page.locator('#theme-toggle').click(); expect(await accent()).toBe('#aa5500');
});

test('формы связаны с существующими вызовами UI, неиспользуемого окна записи нет', () => {
  expect(dialogCatalog.length).toBeGreaterThanOrEqual(13);
  expect(new Set(dialogCatalog.map(item => item.id)).size).toBe(dialogCatalog.length);
  expect(dialogCatalog.some(item => ['record-new', 'record-edit'].includes(item.id))).toBe(false);
  for (const item of dialogCatalog) {
    expect(readFileSync(path.join(repository, item.source), 'utf8')).toContain(item.className);
    expect(readFileSync(path.join(repository, item.caller.replace(/:\d+$/, '')), 'utf8')).toContain(item.className);
    expect(item.context.length).toBeGreaterThan(10);
  }
  expect(dialogCatalog.filter(item => item.className === 'RecordDialog').map(item => item.id)).toEqual(['calendar-record', 'calendar-record-edit']);
});

for (const module of modules) {
  test(`раздел ${module}: DOM, источники и навигация панели разделов`, async ({ page }) => {
    await go(page, `screen/${module}`);
    await expect(page.locator('#view-picker')).toHaveValue(`screen/${module}`);
    await expect(stage(page)).toBeVisible();
    await expect(stage(page).locator('.sb-main')).toBeVisible();
    await expect(stage(page).locator('.sb-sidebar')).toBeVisible();
    await expect(stage(page)).toHaveAttribute('data-source', /(?:Views|Controls)\/.+\.axaml/);
    const actualModules = await stage(page).locator('.sb-activity [data-module]').evaluateAll(elements => elements.map(element => element.dataset.module).sort());
    expect(actualModules).toEqual([...modules].sort());
    await noRaster(stage(page));
    await stage(page).locator('.sb-activity [data-module="constructor"]').click();
    await expect(page.locator('#view-picker')).toHaveValue('screen/constructor');
    await stage(page).locator('.sb-activity [data-module="settings"]').click();
    await expect(page.locator('#view-picker')).toHaveValue('screen/settings');
  });
}

test('окно 1331×813, значки 50, дерево 252, зазоры 6 по бокам, сверху вплотную и навбар 56', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await go(page);
  await page.locator('#scale-picker').selectOption('1');
  const actual = await stage(page).evaluate(element => {
    const outer = element.getBoundingClientRect();
    const box = selector => {
      const bounds = element.querySelector(selector).getBoundingClientRect();
      return { x: bounds.left - outer.left, y: bounds.top - outer.top, width: bounds.width, height: bounds.height };
    };
    return { width: outer.width, height: outer.height, activity: box('.sb-activity'), sidebar: box('.sb-sidebar'),
      main: box('.sb-main'), navbar: box('.sb-screen-navbar'), fontSize: getComputedStyle(element).fontSize };
  });
  expect(actual.width).toBeCloseTo(1331, 0); expect(actual.height).toBeCloseTo(813, 0);
  expect(actual.activity.x).toBeCloseTo(6, 0); expect(actual.activity.width).toBeCloseTo(50, 0);
  expect(actual.sidebar.x).toBeCloseTo(56, 0); expect(actual.sidebar.width).toBeCloseTo(252, 0);
  expect(actual.main.x).toBeCloseTo(314, 0); expect(actual.main.y).toBeCloseTo(0, 0);
  expect(actual.navbar.height).toBeCloseTo(56, 0); expect(actual.fontSize).toBe('12px');
});

test('SVG берет исходные геометрии ресурсов', async ({ page }) => {
  await go(page);
  const actual = await stage(page).locator('svg[data-icon-resource]').evaluateAll(elements => elements.map(element =>
    ({ key: element.dataset.iconResource, path: element.querySelector('path')?.getAttribute('d') })));
  expect(actual.length).toBeGreaterThan(5);
  for (const item of actual) expect(item.path).toBe(icons[item.key]);
  const navigationIcons = stage(page).locator('.sb-activity [data-module] svg');
  await expect(navigationIcons).toHaveCount(6);
  for (const element of await navigationIcons.all()) {
    await expect(element).toHaveAttribute('width', tokens.values.IconSizeXLarge);
    await expect(element.locator('path')).toHaveCSS('stroke-width', tokens.values.IconStrokeXLargeBold + 'px');
  }
});

test('все экраны и формы открываются без растров, ошибок и внешних запросов', async ({ page }) => {
  test.setTimeout(90000);
  const errors = [], requests = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('response', response => { if (response.status() >= 400) errors.push(`${response.status()} ${response.url()}`); });
  page.on('request', request => {
    const url = new URL(request.url());
    if (/^https?:$/.test(url.protocol) && url.origin !== 'http://127.0.0.1:3017') requests.push(request.url());
    if (url.pathname.includes('/native/')) requests.push(request.url());
    if (!['GET', 'HEAD'].includes(request.method())) requests.push(request.method() + ' ' + request.url());
  });
  await go(page);
  const views = await page.locator('#view-picker option').evaluateAll(options => options.map(option => option.value).filter(Boolean));
  for (const id of ['foundation/colors', 'foundation/typography', 'foundation/components', 'foundation/states', 'foundation/icons']) expect(views).toContain(id);
  for (const view of views) {
    await choose(page, view);
    await expect(root(page)).not.toBeEmpty();
    await noRaster(root(page));
    if (view.startsWith('dialog/')) {
      await expect(dialog(page)).toHaveAttribute('data-dialog-id', view.slice(7));
      await expect(dialog(page)).toHaveAttribute('data-caller', /\.cs:\d+$/);
    }
  }
  expect(views).not.toContain('dialog/record-new'); expect(views).not.toContain('dialog/record-edit');
  expect(errors).toEqual([]); expect(requests).toEqual([]);
});

test('ширины типов окон равны 420, 520, 800 и 760 при 100%', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1100 });
  await go(page); await page.locator('#scale-picker').selectOption('1');
  for (const [id, width] of [['confirm', 420], ['collection-edit', 520], ['task-edit', 520], ['display-properties', 800], ['display-records', 800], ['pdf-watermark', 760]]) {
    await choose(page, `dialog/${id}`);
    await expect(dialog(page)).toBeVisible();
    await expect.poll(() => dialog(page).evaluate(element => element.getBoundingClientRect().width)).toBeCloseTo(width, 0);
  }
});

test('семь видов календаря имеют разные структуры и соответствующие исходники', async ({ page }) => {
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  await go(page, 'screen/calendar');
  const bodies = [];
  for (const [view, title, source, selector, count] of [
    ['month', 'Месяц', 'MonthView', '.sb-month-cell', 42],
    ['week', 'Неделя', 'WeekView', '.sb-week-column', 7],
    ['schedule', 'Расписание', 'ListView', '.sb-extra-list-row', 1],
    ['journal', 'Журнал', 'JournalView', '.sb-extra-journal-day', 7],
    ['day', 'День', 'DayView', '.sb-extra-hour', 24],
    ['year', 'Год', 'YearView', '.sb-extra-year-month', 12],
    ['diagram', 'Диаграмма', 'DiagramView', '.sb-extra-diagram-group', 1],
  ]) {
    await choose(page, view === 'month' ? 'screen/calendar' : `screen/calendar-${view}`);
    const body = stage(page).locator(`[data-calendar-view="${view}"]`);
    await expect(body).toBeVisible();
    await expect(stage(page).locator('[data-sb-calendar-view]')).toHaveValue(title);
    await expect(stage(page).locator(`[data-source="Views/ConstructorDb/Calendar/${source}.axaml"]`)).toBeVisible();
    await expect(body.locator(selector)).toHaveCount(count);
    bodies.push(await body.innerHTML());
  }
  expect(new Set(bodies).size).toBe(7);
  await choose(page, 'screen/calendar');
  for (const [title, key] of [['Расписание', 'schedule'], ['Журнал', 'journal'], ['День', 'day'],
    ['Неделя', 'week'], ['Месяц', 'month'], ['Журнал', 'journal'], ['Месяц', 'month']]) {
    await stage(page).locator('[data-sb-calendar-view]').selectOption({ label: title });
    await expect(stage(page).locator(`[data-calendar-view="${key}"]`)).toBeVisible();
  }
  expect(errors).toEqual([]);
});

test('двойной клик открывает редактирование ячейки, правка переживает расфокус', async ({ page }) => {
  await go(page);
  const cell = stage(page).locator('input[data-cell="title"][data-id="1"]');
  await expect(cell).toHaveAttribute('readonly', '');
  await cell.dblclick();
  await expect(cell).not.toHaveAttribute('readonly', '');
  await cell.fill('Проверяемая правка ячейки'); await cell.press('Tab');
  await expect(cell).toHaveValue('Проверяемая правка ячейки');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor');
});

test('поля профиля редактируются, тумблер настроек переключается только в макете', async ({ page }) => {
  await go(page, 'screen/profile');
  const input = stage(page).locator('[data-profile-field="LastNameBox"]');
  await input.fill('Демонстрационный'); await input.press('Tab');
  await expect(input).toHaveValue('Демонстрационный');
  await choose(page, 'screen/settings');
  const checkbox = stage(page).locator('.sb-main input[type="checkbox"]:enabled').first();
  const before = await checkbox.isChecked(); await checkbox.setChecked(!before);
  await expect(checkbox).toBeChecked({ checked: !before });
});

test('панель записи открывается рядом с коллекцией и содержит редактируемое название', async ({ page }) => {
  await go(page);
  await stage(page).locator('[data-sb-action="open-record"][data-id="1"]').first().click();
  const panel = stage(page).locator('.sb-record-pane');
  await expect(panel).toBeVisible();
  const title = panel.locator('[data-record-field="title"]');
  await title.fill('Название в панели записи'); await title.press('Tab');
  await expect(title).toHaveValue('Название в панели записи');
});

test('вид коллекции переключает таблицу, список и карточки, у каждого вида свой экран', async ({ page }) => {
  await go(page);
  const view = () => stage(page).locator('[data-sb-collection-view]');
  await expect(view().locator('option')).toHaveText(['Таблица', 'Список', 'Карточки']);
  await view().selectOption('Список');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-list');
  await expect(stage(page).locator('.sb-constructor-list-row')).toHaveCount(7);
  await expect(stage(page).locator('.sb-constructor-table')).toHaveCount(0);
  await view().selectOption('Карточки');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-cards');
  const card = stage(page).locator('.sb-constructor-card').first();
  await expect(stage(page).locator('.sb-constructor-card')).toHaveCount(7);
  // По умолчанию на карточке название, статус и дата.
  await expect(card.locator('.sb-card-title')).toHaveText('План первого этапа');
  await expect(card.locator('[data-view-property]')).toHaveCount(2);
  await expect(card.locator('[data-view-property="status"]')).toHaveText('В работе');
  await expect(card.locator('[data-view-property="date"]')).toHaveText('03.12.2026');
  // Запись открывается справа от карточек, «Скрыть страницу записи» возвращает к карточкам.
  await card.click();
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-record');
  await expect(stage(page).locator('.sb-record-pane')).toBeVisible();
  await expect(stage(page).locator('.sb-constructor-card.sb-current-record .sb-card-title')).toHaveText('План первого этапа');
  await stage(page).locator('[aria-label="Скрыть страницу записи"]').click();
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-cards');
  // Экран таблицы показывает таблицу, даже если до этого выбирали другой вид.
  await choose(page, 'screen/constructor');
  await expect(stage(page).locator('.sb-constructor-table')).toBeVisible();
  await expect(view()).toHaveValue('Таблица');
});

test('свойства списка и карточки выбираются в окне: не больше трех, у каждого вида свои', async ({ page }) => {
  await go(page, 'screen/constructor-list');
  const button = () => stage(page).locator('[data-sb-action="view-properties"]');
  const menu = () => stage(page).locator('.sb-view-properties-menu');
  const box = key => menu().locator(`[data-sb-view-property="${key}"]`);
  const shown = item => item.locator('[data-view-property]').evaluateAll(cells => cells.map(cell => cell.dataset.viewProperty));
  const row = () => stage(page).locator('.sb-constructor-list-row').first();
  await expect(button()).toHaveAttribute('title', 'Свойства в списке');
  expect(await shown(row())).toEqual(['status', 'date']);
  await expect(menu()).toBeHidden();
  await button().click();
  await expect(menu()).toBeVisible();
  await expect(button()).toHaveAttribute('aria-expanded', 'true');
  await expect(menu().locator('[data-view-properties-count]')).toHaveText('2 из 3');
  await expect(menu().locator('.sb-view-property-fixed input')).toBeChecked();
  await expect(menu().locator('.sb-view-property-fixed input')).toBeDisabled();
  await box('executor').check();
  await expect(menu()).toBeVisible();
  await expect(menu().locator('[data-view-properties-count]')).toHaveText('3 из 3');
  expect(await shown(row())).toEqual(['status', 'date', 'executor']);
  await expect(row().locator('[data-view-property="executor"]')).toContainText('Иванов А. С.');
  // Предел набран: остальные свойства недоступны, пока одно не снять.
  await expect(box('code')).toBeDisabled();
  await expect(box('description')).toBeDisabled();
  await box('status').uncheck();
  await expect(box('code')).toBeEnabled();
  await box('code').check();
  // Порядок — как у столбцов таблицы, а не как выбирали.
  expect(await shown(row())).toEqual(['code', 'date', 'executor']);
  await expect(row().locator('[data-view-property="code"]')).toHaveText('ПР-024.01');
  await page.keyboard.press('Escape');
  await expect(menu()).toBeHidden();
  await expect(button()).toBeFocused();
  // У карточек свой выбор, список помнит свой.
  await stage(page).locator('[data-sb-collection-view]').selectOption('Карточки');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-cards');
  await expect(button()).toHaveAttribute('title', 'Свойства на карточке');
  expect(await shown(stage(page).locator('.sb-constructor-card').first())).toEqual(['status', 'date']);
  await stage(page).locator('[data-sb-collection-view]').selectOption('Список');
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-list');
  expect(await shown(row())).toEqual(['code', 'date', 'executor']);
  // «Сбросить» возвращает статус и дату, щелчок мимо окна закрывает его.
  await button().click();
  await menu().locator('[data-sb-action="view-properties-reset"]').click();
  expect(await shown(row())).toEqual(['status', 'date']);
  await expect(box('code')).not.toBeChecked();
  await expect(box('code')).toBeEnabled();
  await stage(page).locator('.sb-screen-heading').click();
  await expect(menu()).toBeHidden();
  await expect(button()).toHaveAttribute('aria-expanded', 'false');
});

test('карточки одной высоты, и она известна заранее по числу выбранных свойств', async ({ page }) => {
  await go(page, 'screen/constructor-cards');
  const tiles = () => stage(page).locator('.sb-constructor-card, .sb-constructor-card-add');
  const heights = async () => [...new Set(await tiles().evaluateAll(cards => cards.map(card => card.offsetHeight)))];
  const box = key => stage(page).locator(`.sb-view-properties-menu [data-sb-view-property="${key}"]`);
  // Размеры без масштаба сцены. Рамка и поля 26, название — две строки по 18, отступ 10, свойство — строка 22 через 6.
  await expect(tiles()).toHaveCount(8);
  await expect.poll(heights).toEqual([122]);
  // Описание есть только у первой записи, но высота у всех одна: описание — одна строка.
  await stage(page).locator('[data-sb-action="view-properties"]').click();
  await box('description').check();
  await expect.poll(heights).toEqual([150]);
  const description = stage(page).locator('.sb-constructor-card').first().locator('[data-view-property="description"]');
  expect(await description.evaluate(cell => cell.offsetHeight)).toBe(22);
  // Узкая колонка при открытой записи переносит названия, но высоту не меняет.
  await page.keyboard.press('Escape');
  await stage(page).locator('.sb-constructor-card').nth(1).click();
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-record');
  await expect.poll(heights).toEqual([150]);
  await stage(page).locator('[aria-label="Скрыть страницу записи"]').click();
  // Без свойств остается название.
  await stage(page).locator('[data-sb-action="view-properties"]').click();
  for (const key of ['status', 'date', 'description']) await box(key).uncheck();
  await expect.poll(heights).toEqual([62]);
});

test('пункты карточек в «Настройках → Конструктор базы данных» меняют размер, подписи и пустые значения', async ({ page }) => {
  await go(page, 'screen/settings-constructor');
  const setting = id => stage(page).locator(`[data-setting="${id}"]`);
  await expect(setting('ConstructorViewCombo').locator('option')).toHaveText(['Таблица', 'Список', 'Карточки']);
  await expect(stage(page).locator('[data-checklist="ConstructorVisibility"]')).toHaveCount(3);
  await expect(setting('ConstructorCardSizeCombo')).toHaveValue('Средняя');
  await setting('ConstructorCardSizeCombo').selectOption('Большая');
  await setting('ConstructorCardEmptyCombo').selectOption('Показывать прочерк');
  await expect(setting('ConstructorCardStatusStripeToggle')).toHaveCount(0);
  await setting('ConstructorPropertyLabelsCombo').selectOption('Название свойства');
  await choose(page, 'screen/constructor-cards');
  const cards = stage(page).locator('.sb-constructor-card');
  const menu = stage(page).locator('.sb-view-properties-menu');
  const count = menu.locator('[data-view-properties-count]');
  const shown = card => card.locator('[data-view-property]').evaluateAll(cells => cells.map(cell => cell.dataset.viewProperty));
  const heights = async () => [...new Set(await cards.evaluateAll(items => items.map(item => item.offsetHeight)))];
  await stage(page).locator('[data-sb-action="view-properties"]').click();
  await expect(count).toHaveText('2 из 6');
  for (const key of ['code', 'files', 'executor', 'description']) await menu.locator(`[data-sb-view-property="${key}"]`).check();
  await expect(count).toHaveText('6 из 6');
  await expect(menu.locator('[data-sb-view-property="count"]')).toBeDisabled();
  await page.keyboard.press('Escape');
  // Большая: колонка от 300, описание в три строки. 26 + 2 × 18 + 10 + 5 × 22 + (3 × 18 + 4) + 5 × 6 = 270.
  await expect.poll(heights).toEqual([270]);
  expect(await cards.first().evaluate(card => card.offsetWidth)).toBeGreaterThanOrEqual(300);
  expect(await cards.first().locator('[data-view-property="description"] .sb-view-text').evaluate(text => text.offsetHeight)).toBe(54);
  // Подпись — название свойства, пустое значение — прочерк, у каждой карточки одни и те же строки.
  await expect(cards.first().locator('[data-view-property="status"] .sb-view-key')).toHaveText('Статус:');
  await expect(cards.nth(1).locator('[data-view-property="description"] .sb-view-empty')).toHaveText('—');
  const whole = item => item.evaluate(element => element.scrollWidth <= element.clientWidth);
  expect(await whole(cards.first().locator('[data-view-property="description"] .sb-view-key'))).toBe(true);
  expect(await shown(cards.nth(1))).toEqual(['code', 'status', 'date', 'files', 'executor', 'description']);
  // Полосы цвета статуса у края карточки нет.
  expect(await cards.first().evaluate(item => getComputedStyle(item).boxShadow)).toBe('none');
  // Маленькая: до двух свойств — видны первые по порядку столбцов, название в одну строку.
  await choose(page, 'screen/settings-constructor');
  await setting('ConstructorCardSizeCombo').selectOption('Маленькая');
  await choose(page, 'screen/constructor-cards');
  expect(await shown(cards.first())).toEqual(['code', 'status']);
  await expect.poll(heights).toEqual([26 + 18 + 10 + 2 * 22 + 6]);
  expect(await cards.nth(1).locator('.sb-card-title').evaluate(title => title.offsetHeight)).toBe(18);
  // Выбор хранится целиком: вернули большую — вернулись все шесть.
  await choose(page, 'screen/settings-constructor');
  await setting('ConstructorCardSizeCombo').selectOption('Большая');
  await choose(page, 'screen/constructor-cards');
  expect(await shown(cards.first())).toEqual(['code', 'status', 'date', 'files', 'executor', 'description']);
});

test('пункты списка в «Настройках → Конструктор базы данных» меняют высоту строк, предел, описание и фон', async ({ page }) => {
  await go(page, 'screen/constructor-list');
  const setting = id => stage(page).locator(`[data-setting="${id}"]`);
  const rows = stage(page).locator('.sb-constructor-list-row');
  const menu = stage(page).locator('.sb-view-properties-menu');
  const heights = async () => [...new Set(await rows.evaluateAll(items => items.map(item => item.offsetHeight)))];
  const shown = row => row.locator('[data-view-property]').evaluateAll(cells => cells.map(cell => cell.dataset.viewProperty));
  await expect.poll(heights).toEqual([28]);
  await choose(page, 'screen/settings-constructor');
  await setting('ConstructorListDensityCombo').selectOption('Стандартная');
  await setting('ConstructorListPropertiesCombo').selectOption('До 5');
  await setting('ConstructorListStripesToggle').check();
  await choose(page, 'screen/constructor-list');
  await expect.poll(heights).toEqual([36]);
  // Фон чередуется через строку.
  await page.mouse.move(0, 0);
  const background = index => rows.nth(index).evaluate(row => getComputedStyle(row).backgroundColor);
  expect(await background(1)).not.toBe(await background(0));
  expect(await background(2)).toBe(await background(0));
  // Предел — пять свойств.
  await stage(page).locator('[data-sb-action="view-properties"]').click();
  await expect(menu.locator('[data-view-properties-count]')).toHaveText('2 из 5');
  for (const key of ['code', 'count', 'executor']) await menu.locator(`[data-sb-view-property="${key}"]`).check();
  await expect(menu.locator('[data-view-properties-count]')).toHaveText('5 из 5');
  await expect(menu.locator('[data-sb-view-property="assigner"]')).toBeDisabled();
  await page.keyboard.press('Escape');
  expect(await shown(rows.first())).toEqual(['code', 'status', 'count', 'date', 'executor']);
  // Описание под названием: все строки выше на 14, отдельным столбцом его не выбрать.
  await choose(page, 'screen/settings-constructor');
  await setting('ConstructorListDensityCombo').selectOption('Просторная');
  await setting('ConstructorListDescriptionToggle').check();
  await choose(page, 'screen/constructor-list');
  await expect.poll(heights).toEqual([44 + 14]);
  await expect(rows.first().locator('.sb-list-description')).toContainText('Подготовить исходные данные');
  await expect(rows.nth(1).locator('.sb-list-description')).toHaveText('');
  await stage(page).locator('[data-sb-action="view-properties"]').click();
  await expect(menu.locator('[data-sb-view-property="description"]')).toHaveCount(0);
  // С подписями-названиями столбцы шире, и значение не обрезается: сжимается сначала подпись.
  await choose(page, 'screen/settings-constructor');
  await setting('ConstructorPropertyLabelsCombo').selectOption('Название свойства');
  await choose(page, 'screen/constructor-list');
  const whole = item => item.evaluate(element => element.scrollWidth <= element.clientWidth);
  await expect(rows.first().locator('[data-view-property="code"] .sb-view-key')).toHaveText('Обозначение:');
  for (const value of ['[data-view-property="code"] .sb-view-text', '.sb-view-status', '[data-view-property="date"] .sb-view-text'])
    expect(await whole(rows.first().locator(value)), value).toBe(true);  // Узкий список при открытой записи: подпись сокращается, значение остается целым.
  await rows.first().click();
  await expect(page.locator('#view-picker')).toHaveValue('screen/constructor-record');
  const code = rows.first().locator('[data-view-property="code"]');
  expect(await whole(code.locator('.sb-view-key'))).toBe(false);
  expect(await whole(code.locator('.sb-view-text'))).toBe(true);
});

test('пустое название дает видимую ошибку, фокус и безопасный текстовый ввод', async ({ page }) => {
  await go(page, 'dialog/create-item'); await dialog(page).locator('[type="submit"]').click();
  await expect(dialog(page).locator('[data-error]')).toContainText('название коллекции');
  await expect(control(page, 'NameBox')).toHaveAttribute('aria-invalid', 'true');
  await expect(control(page, 'NameBox')).toBeFocused();
  await control(page, 'NameBox').fill('<b>Рабочая коллекция & пример</b>');
  await expect(control(page, 'NameBox')).toHaveValue('<b>Рабочая коллекция & пример</b>');
  await expect(dialog(page).locator('[data-error]')).toBeHidden();
  await expect(dialog(page).locator('b')).toHaveCount(0);
});

test('форма пароля проверяет повтор без сетевых операций', async ({ page }) => {
  const requests = []; page.on('request', request => { if (!['GET', 'HEAD'].includes(request.method())) requests.push(request.url()); });
  await go(page, 'dialog/password-set');
  await control(page, 'PasswordBox').fill('fake-demo-password'); await control(page, 'RepeatBox').fill('different-demo-password');
  await dialog(page).locator('[type="submit"]').click();
  await expect(dialog(page).locator('[data-error]')).toContainText('Пароли не совпадают'); expect(requests).toEqual([]);
});

test('Без даты и Весь день меняют доступность настоящих полей формы', async ({ page }) => {
  await go(page, 'dialog/task-edit'); await control(page, 'NoDateCheck').check();
  await expect(dialog(page).locator('[data-date-section]:visible')).toHaveCount(0);
  await expect(control(page, 'AllDayCheck')).toBeDisabled(); await expect(control(page, 'CollectionCombo')).toBeDisabled();
  await control(page, 'NoDateCheck').uncheck();
  await expect(dialog(page).locator('[data-date-section]:visible')).toHaveCount(2);
  await control(page, 'AllDayCheck').check();
  await expect(dialog(page).locator('[data-date-kind="time"]:visible')).toHaveCount(0);
  await expect(control(page, 'CollectionCombo')).toBeEnabled();
});

test('режимы импорта и экспорта раскрывают соответствующие редактируемые поля', async ({ page }) => {
  await go(page, 'dialog/import-standard'); await control(page, 'TypeCombo').selectOption({ label: 'Ручной (только Excel)' });
  await expect(dialog(page).locator('[data-import-manual]')).toBeVisible();
  await control(page, 'HeaderRowBox').fill('2'); await expect(control(page, 'HeaderRowBox')).toHaveValue('2');
  await control(page, 'ModeCombo').selectOption({ label: 'Экспорт' });
  await expect(dialog(page).locator('[data-export-fields]')).toBeVisible(); await expect(dialog(page).locator('[data-import-fields]')).toBeHidden();
  await control(page, 'ExportTypeCombo').selectOption({ label: 'Ручная выгрузка Excel' });
  await expect(dialog(page).locator('[data-export-manual]')).toBeVisible();
});

test('водяной знак принимает нули и отрицательный наклон, сохраняет компактную строку', async ({ page }) => {
  await go(page, 'dialog/pdf-watermark'); await page.locator('#scale-picker').selectOption('1');
  await expect(control(page, 'ModeCombo')).toHaveValue('Свободный текст');
  await expect(control(page, 'PlacementCombo')).toHaveValue('Блоками по всей странице');
  await control(page, 'TransparencyBox').fill('0'); await control(page, 'AngleBox').fill('0'); await control(page, 'AngleBox').press('Tab');
  await expect(control(page, 'TransparencyBox')).toHaveValue('0'); await expect(control(page, 'AngleBox')).toHaveValue('0');
  const first = await control(page, 'TransparencyBox').boundingBox(), second = await control(page, 'AngleBox').boundingBox();
  expect(first.y).toBeCloseTo(second.y, 0); expect(first.x + first.width).toBeLessThan(second.x);
  await control(page, 'AngleBox').fill('-35'); await expect(control(page, 'AngleBox')).toHaveValue('-35');
  await control(page, 'ModeCombo').selectOption({ label: 'С записью в таблицу' });
  await expect(dialog(page).locator('[data-pdf-journal]')).toBeVisible(); await expect(dialog(page).locator('[data-pdf-free]')).toBeHidden();
  await control(page, 'PlacementCombo').selectOption({ label: 'По центру' }); await expect(dialog(page).locator('[data-pdf-gaps]')).toBeHidden();
});

test('модальная форма удерживает фокус, Escape возвращает его кнопке экрана', async ({ page }) => {
  await go(page); const trigger = stage(page).locator('button[data-dialog]').first(); await expect(trigger).toBeVisible(); await trigger.click();
  const modal = page.locator('#modal-layer [role="dialog"]'); await expect(modal).toBeVisible(); await noRaster(modal.locator('.sb-dialog'));
  for (const key of ['Tab', 'Shift+Tab']) for (let index = 0; index < 10; index++) {
    await page.keyboard.press(key); expect(await modal.evaluate(element => element.contains(document.activeElement))).toBe(true);
  }
  await page.keyboard.press('Escape'); await expect(page.locator('#modal-layer')).toBeHidden(); await expect(trigger).toBeFocused();
});

test('редактор CSS применяет видимые правила, сохраняет их при навигации и сбрасывает', async ({ page }) => {
  await go(page); const sidebar = stage(page).locator('.sb-sidebar');
  const before = await sidebar.evaluate(element => getComputedStyle(element).backgroundColor);
  await page.locator('#toggle-editor').click(); await expect(page.locator('#css-editor')).toBeVisible();
  await expect(page.locator('#toggle-editor')).toHaveAttribute('aria-expanded', 'true');
  await page.locator('#css-source').fill('.sb-sidebar { background-color: rgb(12, 34, 56) !important; }'); await page.locator('#apply-css').click();
  await expect(sidebar).toHaveCSS('background-color', 'rgb(12, 34, 56)'); await choose(page, 'screen/tasks');
  await expect(stage(page).locator('.sb-sidebar')).toHaveCSS('background-color', 'rgb(12, 34, 56)');
  await page.locator('#reset-css').click(); await expect(page.locator('#css-source')).toHaveValue('');
  await choose(page, 'screen/constructor'); await expect(sidebar).toHaveCSS('background-color', before);
});

test('подгонка на узком экране сохраняет сетку внутри доступной ширины', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  for (const view of ['screen/constructor', 'screen/settings', 'dialog/pdf-watermark', 'dialog/display-properties']) {
    await go(page, view); await expect(root(page)).not.toBeEmpty(); await expect(page.locator('#scale-picker')).toHaveValue('fit');
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true); await noRaster(root(page));
  }
});

test('самостоятельный HTML работает без HTTP и сохраняет редактируемый DOM', async ({ page, context }) => {
  const directory = mkdtempSync(path.join(tmpdir(), 'smartbase-dom-package-'));
  try {
    const output = path.join(directory, 'SmartBase.html'); runPython(path.join(mockup, 'scripts/package-preview.py'), '--output', output);
    const requests = []; page.on('request', request => { if (/^https?:/.test(request.url())) requests.push(request.url()); });
    // Политика управляемого Chromium блокирует file://; тот же HTML разбирается
    // браузером с about:blank при полностью отключенной сети.
    await context.setOffline(true); await page.goto('about:blank#/screen/constructor'); await page.setContent(readFileSync(output, 'utf8')); await enter(page);
    await expect(stage(page)).toBeVisible(); await expect(page.locator('script[src],link[rel="stylesheet"]')).toHaveCount(0); await noRaster(stage(page));
    const cell = stage(page).locator('input[data-cell="title"][data-id="1"]'); await cell.dblclick(); await cell.fill('Правка автономного макета');
    await expect(cell).toHaveValue('Правка автономного макета'); await choose(page, 'dialog/collection-edit');
    await control(page, 'NameBox').fill('Автономная коллекция'); await expect(control(page, 'NameBox')).toHaveValue('Автономная коллекция'); expect(requests).toEqual([]);
  } finally { await context.setOffline(false); rmSync(directory, { recursive: true, force: true }); }
});

test('Сохранить HTML включает текущий экран и CSS, самостоятельный DOM работает без HTTP', async ({ page, context }) => {
  const directory = mkdtempSync(path.join(tmpdir(), 'smartbase-dom-download-'));
  try {
    await go(page, 'dialog/collection-edit'); await page.locator('#toggle-editor').click();
    await page.locator('#css-source').fill('.sb-dialog { background-color: rgb(231, 239, 253) !important; }'); await page.locator('#apply-css').click();
    await expect(dialog(page)).toHaveCSS('background-color', 'rgb(231, 239, 253)');
    const pending = page.waitForEvent('download'); await page.locator('#export-prototype').click(); const download = await pending;
    const output = path.join(directory, 'Export.html'); await download.saveAs(output);
    const requests = []; page.on('request', request => { if (/^https?:/.test(request.url())) requests.push(request.url()); });
    await context.setOffline(true); await page.goto('about:blank'); await page.setContent(readFileSync(output, 'utf8')); await enter(page);
    await expect(page.locator('body')).toHaveAttribute('data-initial-view', 'dialog/collection-edit');
    await expect(page.locator('#view-picker')).toHaveValue('dialog/collection-edit'); await expect(dialog(page)).toHaveCSS('background-color', 'rgb(231, 239, 253)');
    await expect(page.locator('script[src],link[rel="stylesheet"]')).toHaveCount(0); await noRaster(dialog(page));
    await control(page, 'NameBox').fill('Изменено после экспорта'); await expect(control(page, 'NameBox')).toHaveValue('Изменено после экспорта'); expect(requests).toEqual([]);
  } finally { await context.setOffline(false); rmSync(directory, { recursive: true, force: true }); }
});

test('экспорт сохраняет обычные правки и нули, исключает пароли и свободный текст PDF', async ({ page, context }) => {
  const directory = mkdtempSync(path.join(tmpdir(), 'smartbase-dom-edits-'));
  const title = 'Измененная коллекция перед сохранением';
  const password = 'SECRET-CATALOG-ONLY-83K2';
  const watermark = 'VOLATILE-PDF-TEXT-94M3';
  try {
    await go(page, 'dialog/collection-edit');
    await control(page, 'NameBox').fill(title);
    await choose(page, 'dialog/password-set');
    await control(page, 'PasswordBox').fill(password); await control(page, 'RepeatBox').fill(password);
    await choose(page, 'dialog/pdf-watermark');
    await control(page, 'FreeTextBox').fill(watermark);
    await control(page, 'TransparencyBox').fill('50'); await control(page, 'AngleBox').fill('0');
    await choose(page, 'dialog/collection-edit'); await expect(control(page, 'NameBox')).toHaveValue(title);
    const pending = page.waitForEvent('download'); await page.locator('#export-prototype').click();
    const output = path.join(directory, 'Edited.html'); await (await pending).saveAs(output);
    const html = readFileSync(output, 'utf8');
    expect(html.includes(password), 'Пароль не должен попадать в сохраненный HTML').toBe(false);
    expect(html.includes(watermark), 'Свободный текст PDF не должен попадать в сохраненный HTML').toBe(false);
    const requests = []; page.on('request', request => { if (/^https?:/.test(request.url())) requests.push(request.url()); });
    await context.setOffline(true); await page.goto('about:blank'); await page.setContent(html); await enter(page);
    await expect(control(page, 'NameBox')).toHaveValue(title);
    const edits = await page.locator('#prototype-edits').textContent();
    const fields = Object.values(JSON.parse(edits)).flat();
    expect(fields.every(field => field.type !== 'password' && !field.key.includes('FreeTextBox'))).toBe(true);
    await choose(page, 'dialog/pdf-watermark');
    await expect(control(page, 'TransparencyBox')).toHaveValue('50'); await expect(control(page, 'AngleBox')).toHaveValue('0');
    await expect(control(page, 'FreeTextBox')).toHaveValue('');
    await choose(page, 'dialog/password-set');
    await expect(control(page, 'PasswordBox')).toHaveValue(''); await expect(control(page, 'RepeatBox')).toHaveValue('');
    expect(requests).toEqual([]);
  } finally { await context.setOffline(false); rmSync(directory, { recursive: true, force: true }); }
});

test('Сохранить HTML уносит правки записей: после загрузки таблица и страница записи показывают их', async ({ page, context }) => {
  const directory = mkdtempSync(path.join(tmpdir(), 'smartbase-dom-records-'));
  const title = 'План, сохраненный в HTML';
  try {
    await go(page);
    const cell = stage(page).locator('input[data-cell="title"][data-id="1"]');
    await cell.dblclick(); await cell.fill(title); await cell.press('Tab');
    const pending = page.waitForEvent('download'); await page.locator('#export-prototype').click();
    const output = path.join(directory, 'Records.html'); await (await pending).saveAs(output);
    await context.setOffline(true); await page.goto('about:blank'); await page.setContent(readFileSync(output, 'utf8')); await enter(page);
    await expect(stage(page).locator('input[data-cell="title"][data-id="1"]')).toHaveValue(title);
    await expect(stage(page).locator('input[data-cell="title"][data-id="2"]')).toHaveValue('Согласование исходных данных');
    await stage(page).locator('[data-sb-action="open-record"][data-id="1"]').first().click();
    await expect(stage(page).locator('.sb-record-pane [data-record-field="title"]')).toHaveValue(title);
  } finally { await context.setOffline(false); rmSync(directory, { recursive: true, force: true }); }
});

test('настройки отражают исходные значения установленной Windows-версии', async ({ page }) => {
  const settings = readFileSync(path.join(repository, 'Utils/AppSettings.cs'), 'utf8');
  const defaultBoolean = name => {
    const match = settings.match(new RegExp(name + '\\s*=\\s*(true|false)'));
    expect(match, `В исходнике должен существовать ${name}`).not.toBeNull();
    return match[1] === 'true';
  };
  const version = readFileSync(path.join(repository, 'SmartBase.csproj'), 'utf8').match(/<Version>([^<]+)<\/Version>/)?.[1];
  expect(version).toMatch(/^\d+\.\d+\.\d+/);
  await go(page, 'screen/settings');
  await expect(stage(page).locator('[data-setting="NotificationsToggle"]')).toBeChecked({ checked: defaultBoolean('NotificationsEnabledDefault') });
  const autostart = stage(page).locator('[data-setting="AutostartToggle"]');
  await expect(autostart).toBeEnabled();
  await expect(autostart).toBeChecked({ checked: defaultBoolean('AutostartEnabledDefault') });
  await expect(autostart.locator('xpath=ancestor::*[contains(@class,"sb-setting-row")]')).not.toContainText(/Debug|сборк[аи] для разработки/);
  await choose(page, 'screen/settings-about');
  await expect(stage(page).locator('.sb-settings-about')).toContainText('Версия ' + version);

  await choose(page, 'screen/settings-appearance');
  const checklist = stage(page).locator('details').filter({ has: page.locator('input[data-checklist="NavigationVisibility"]') });
  await checklist.locator('summary').click();
  const boxes = checklist.locator('input[type="checkbox"]');
  const total = await boxes.count(); expect(total).toBeGreaterThan(1);
  await boxes.first().uncheck();
  await expect(checklist.locator('summary')).toContainText(`Показано ${total - 1} из ${total}`);
  for (let index = 1; index < total - 1; index++) await boxes.nth(index).uncheck();
  await expect(checklist.locator('summary')).toContainText(`Показано 1 из ${total}`);
  await expect(boxes.last()).toBeChecked(); await expect(boxes.last()).toBeDisabled();

  await choose(page, 'screen/settings-calendar');
  for (const [field, constant] of [['CalendarDayStartField', 'CalendarDayStartDefault'], ['CalendarDayEndField', 'CalendarDayEndDefault']]) {
    const minutes = Number(settings.match(new RegExp(constant + '\\s*=\\s*(\\d+)'))?.[1]);
    expect(Number.isFinite(minutes)).toBe(true);
    const expected = `${String(Math.floor(minutes % 1440 / 60)).padStart(2, '0')}:${String(minutes % 60).padStart(2, '0')}`;
    const input = stage(page).locator(`[data-setting="${field}"]`);
    expect(await input.evaluate(element => element.type)).toBe('text');
    await expect(input).toHaveValue(expected);
    await expect(input.locator('..').locator('svg[data-icon-resource="IconClock"]')).toBeVisible();
  }
  await choose(page, 'screen/settings-shortcuts');
  for (const [id, keys] of [['app.zoomIn', ['Ctrl', '+']], ['app.zoomOut', ['Ctrl', '-']],
    ['table.ref.extend', ['Shift+Стрелки']], ['table.ref.jump', ['Ctrl+Стрелки']]]) {
    await expect(stage(page).locator(`[data-caller="${id}"] .sb-settings-key`)).toHaveText(keys);
  }
  await page.setViewportSize({ width: 390, height: 844 }); await choose(page, 'screen/settings-guide');
  await expect(stage(page).locator('.sb-settings-guide-toc')).toBeVisible();
});
