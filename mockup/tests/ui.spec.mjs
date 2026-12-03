import { test, expect } from '@playwright/test';
import { readFileSync, mkdtempSync, rmSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// В тестах используются только PNG настоящего экспортера, собственных изображений-заглушек нет.
const mockup = fileURLToPath(new URL('../', import.meta.url));
const manifest = JSON.parse(readFileSync(path.join(mockup, 'native/manifest.json'), 'utf8'));
if (manifest.schemaVersion !== 1 || !manifest.items?.length) throw new Error('Перед проверкой просмотрщика создайте native/manifest.json и PNG экспортером Tests/UiCatalog.');
const categories = ['screens', 'windows', 'components', 'states'];
const first = manifest.items[0];
const repository = path.resolve(mockup, '..');
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const groupItems = group => manifest.items.filter(item => item.group === group);
const go = (page, route = 'screens') => page.goto(`/index.html#/${route}`);
const card = (page, item) => page.locator(`.frame-card[data-frame-id="${item.id}"]`);
const frameImage = (page, item) => card(page, item).locator('img');
const loaded = async image => {
  await image.scrollIntoViewIfNeeded();
  await expect.poll(() => image.evaluate(element => element.complete && element.naturalWidth > 0)).toBe(true);
};

test('манифест связан с настоящими исходниками и PNG через размеры и SHA-256', () => {
  expect(manifest.sharedSources?.length).toBeGreaterThanOrEqual(8);
  const sharedPaths = manifest.sharedSources.map(item => item.source);
  for (const source of ['App.axaml', 'Assets/Styles/Colors.axaml', 'Assets/Styles/Controls.axaml', 'Assets/Styles/Typography.axaml', 'Assets/Styles/WindowMetrics.axaml', 'Assets/Styles/Icons.axaml']) expect(sharedPaths).toContain(source);
  for (const item of manifest.sharedSources) {
    expect(item.sha256).toMatch(/^[0-9a-f]{64}$/);
    expect(sha256(readFileSync(path.join(repository, item.source)))).toBe(item.sha256);
  }
  for (const item of manifest.items) {
    expect(item.sourceSha256).toMatch(/^[0-9a-f]{64}$/);
    expect(sha256(readFileSync(path.join(repository, item.source)))).toBe(item.sourceSha256);
    expect(item.className).toBeTruthy();
    const png = readFileSync(path.resolve(mockup, 'native', item.image));
    expect([...png.subarray(0, 8)]).toEqual([137, 80, 78, 71, 13, 10, 26, 10]);
    expect([png.readUInt32BE(16), png.readUInt32BE(20)]).toEqual([item.width, item.height]);
  }
});

test('браузер декодирует все реальные PNG с указанными naturalWidth и naturalHeight', async ({ page }) => {
  await go(page, 'all');
  await expect(page.locator('.frame-card')).toHaveCount(manifest.items.length);
  const actual = await page.locator('img[data-native-frame]').evaluateAll(async images => {
    for (const image of images) image.loading = 'eager';
    await Promise.all(images.map(image => image.decode()));
    return images.map(image => ({ id: image.dataset.nativeFrame, width: image.naturalWidth, height: image.naturalHeight }));
  });
  expect(actual).toEqual(manifest.items.map(({ id, width, height }) => ({ id, width, height })));
});

for (const group of categories) {
  test(`категория ${group}: настоящие файлы, размеры и источники`, async ({ page }) => {
    const items = groupItems(group);
    expect(items.length).toBeGreaterThan(0);
    await go(page, group);
    await expect(page.locator(`[data-category="${group}"]`)).toHaveAttribute('aria-current', 'page');
    await expect(page.locator('.frame-card')).toHaveCount(items.length);
    const item = items[0];
    const image = frameImage(page, item);
    await loaded(image);
    expect(await image.evaluate(element => [element.naturalWidth, element.naturalHeight])).toEqual([item.width, item.height]);
    const ratio = await image.evaluate(element => {
      const rect = element.getBoundingClientRect();
      return Math.abs(rect.width / element.naturalWidth - rect.height / element.naturalHeight);
    });
    expect(ratio).toBeLessThan(.002);
    await card(page, item).getByText('Исходник', { exact: true }).click();
    await expect(card(page, item).locator('.source-path')).toContainText(item.source);
    await expect(page.locator('#capture-context')).toContainText(manifest.platform);
    await expect(page.locator('.sb-demo')).toHaveCount(0);
  });
}

test('все категории открываются без ошибок и внешних запросов', async ({ page }) => {
  const errors = [];
  const external = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('response', response => { if (response.status() >= 400) errors.push(`${response.status()} ${response.url()}`); });
  page.on('request', request => {
    const url = new URL(request.url());
    if (url.protocol !== 'data:' && url.origin !== 'http://127.0.0.1:3017') external.push(request.url());
  });
  for (const group of ['all', ...categories]) {
    await go(page, group);
    await expect(page.locator('main h1')).toBeVisible();
    await expect(page.locator('#load-error')).toBeHidden();
    await expect(page.locator('.frame-card')).toHaveCount(group === 'all' ? manifest.items.length : groupItems(group).length);
  }
  expect(errors).toEqual([]);
  expect(external).toEqual([]);
});

test('поиск по кадрам, пустой результат и клавиатурное открытие', async ({ page }) => {
  await go(page, 'all');
  await page.keyboard.press('Control+k');
  const search = page.getByRole('searchbox', { name: 'Поиск кадров' });
  await expect(search).toBeFocused();
  await search.fill('ТакогоКадраНет123456789');
  await expect(page.locator('.frame-card')).toHaveCount(0);
  await expect(page.locator('#empty-result')).toBeVisible();
  await page.getByRole('button', { name: 'Очистить поиск' }).click();
  await expect(page.locator('.frame-card')).toHaveCount(manifest.items.length);
  await search.fill(first.id);
  await expect(card(page, first)).toBeVisible();
  await page.keyboard.press('Enter');
  await expect(page.getByRole('dialog')).toBeVisible();
  await expect(page.locator('#image-title')).toHaveText(first.title);
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog')).toBeHidden();
});

test('режим 100% сохраняет исходный размер PNG и внутреннюю прокрутку', async ({ page }) => {
  await page.setViewportSize({ width: 900, height: 900 });
  const largest = [...manifest.items].sort((a, b) => b.width - a.width)[0];
  await go(page, largest.group);
  const image = frameImage(page, largest);
  await loaded(image);
  await page.getByRole('button', { name: '100%', exact: true }).click();
  await expect(page.locator('body')).toHaveAttribute('data-zoom', 'actual');
  const actual = await image.evaluate(element => ({ width: element.getBoundingClientRect().width, natural: element.naturalWidth }));
  expect(Math.abs(actual.width - actual.natural)).toBeLessThan(1);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true);
  await page.getByRole('button', { name: 'По размеру', exact: true }).click();
  const fitted = await image.evaluate(element => ({ width: element.getBoundingClientRect().width, available: element.parentElement.clientWidth }));
  expect(fitted.width).toBeLessThanOrEqual(fitted.available);
});

test('прямая ссылка на кадр, источник, стрелки, Escape и возврат фокуса', async ({ page }) => {
  const group = categories.find(value => groupItems(value).length > 1);
  const items = groupItems(group);
  const item = items[0];
  await go(page, `item/${encodeURIComponent(item.id)}`);
  const dialog = page.getByRole('dialog');
  await expect(dialog).toBeVisible();
  await loaded(page.locator('#large-image'));
  await expect(page.locator('#image-title')).toHaveText(item.title);
  await expect(page.locator('#image-source')).toContainText(item.source);
  const source = page.locator('#image-source a');
  if (/^[0-9a-f]{40}$/i.test(manifest.commit)) await expect(source).toHaveAttribute('href', new RegExp(`/blob/${manifest.commit}/`));
  await page.keyboard.press('ArrowRight');
  await expect(page.locator('#image-title')).toHaveText(items[1].title);
  await page.keyboard.press('ArrowLeft');
  await expect(page.locator('#image-title')).toHaveText(item.title);
  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  const trigger = card(page, item).getByRole('button', { name: `Открыть кадр: ${item.title}`, exact: true });
  await trigger.click();
  for (const key of ['Tab', 'Shift+Tab']) {
    for (let index = 0; index < 12; index++) {
      await page.keyboard.press(key);
      expect(await dialog.evaluate(element => element.contains(document.activeElement))).toBe(true);
    }
  }
  await page.keyboard.press('Escape');
  await expect(trigger).toBeFocused();
});

test('на узком экране исходные изображения не растягивают страницу', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  for (const group of categories) {
    await go(page, group);
    await expect(page.locator('main h1')).toBeVisible();
    await loaded(page.locator('.frame-card img').first());
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true);
  }
});

test('при отсутствии манифеста нет подмены кадров HTML-имитацией', async ({ page }) => {
  await page.route('**/native/manifest.json', route => route.fulfill({ status: 404, body: 'Not found' }));
  await go(page);
  await expect(page.locator('#load-error')).toBeVisible();
  await expect(page.locator('#load-error')).toContainText('настоящие кадры');
  await expect(page.locator('[data-native-frame]')).toHaveCount(0);
  await expect(page.locator('.sb-demo')).toHaveCount(0);
});

test('автономный HTML работает без HTTP и внешних ресурсов', async ({ page, context }) => {
  const directory = mkdtempSync(path.join(tmpdir(), 'smartbase-native-preview-'));
  const output = path.join(directory, 'SmartBase-UI.html');
  try {
    const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
    execFileSync(python, [path.join(mockup, 'scripts/package-preview.py'), '--output', output], { encoding: 'utf8' });
    const requests = [];
    page.on('request', request => { if (/^https?:/.test(request.url())) requests.push(request.url()); });
    await context.setOffline(true);
    await page.goto('about:blank#/all');
    await page.setContent(readFileSync(output, 'utf8'));
    await expect(page.locator('#load-error')).toBeHidden();
    await expect(page.locator('.frame-card')).toHaveCount(manifest.items.length);
    const image = frameImage(page, first);
    await loaded(image);
    await expect(image).toHaveAttribute('src', /^data:image\/png;base64,/);
    expect(await image.evaluate(element => [element.naturalWidth, element.naturalHeight])).toEqual([first.width, first.height]);
    expect(requests).toEqual([]);
  } finally {
    await context.setOffline(false);
    rmSync(directory, { recursive: true, force: true });
  }
});
