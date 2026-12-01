import { test, expect } from '@playwright/test';

const routes = ['overview', 'foundations', 'components', 'states', 'windows', 'screens/constructor', 'screens/calendar', 'screens/tasks', 'screens/settings', 'screens/profile', 'screens/extensions'];
const windows = ['collection', 'record', 'property', 'delete', 'filter', 'files', 'import', 'progress', 'database', 'task', 'password', 'display', 'watermark'];
const go = (page, route) => page.goto(`/index.html#/${route}`);

// Проверяем пользовательские сценарии, загрузку страниц и границы раскладки.
test('все прямые ссылки открываются без ошибок и внешних запросов', async ({ page }) => {
  const errors = [];
  const external = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('response', response => { if (response.status() >= 400) errors.push(`${response.status()} ${response.url()}`); });
  page.on('request', request => { if (new URL(request.url()).host !== '127.0.0.1:3017') external.push(request.url()); });
  for (const route of routes) {
    await go(page, route);
    await expect(page.locator('main h1')).toBeVisible();
    await expect(page.locator(`.catalog-nav [data-route="${route}"]`)).toHaveAttribute('aria-current', 'page');
    await expect(page.locator('main')).not.toContainText('undefined');
  }
  expect(errors).toEqual([]);
  expect(external).toEqual([]);
});

test('поиск каталога и переход с клавиатуры', async ({ page }) => {
  await go(page, 'overview');
  await page.keyboard.press('Control+k');
  const search = page.getByRole('searchbox', { name: 'Поиск по каталогу' });
  await expect(search).toBeFocused();
  await search.fill('окна');
  await search.fill('');
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/#\/overview$/);
  await search.fill('окна');
  await page.keyboard.press('Escape');
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/#\/overview$/);
  await search.fill('окна');
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/#\/windows$/);
  await search.fill('несуществующийраздел');
  await expect(page.locator('#search-results')).toContainText('Ничего не найдено');
  await page.keyboard.press('Escape');
  await expect(page.locator('#search-results')).toBeHidden();
});

test('выбор строк на обзорной странице и состояние общего флажка', async ({ page }) => {
  await go(page, 'overview');
  const all = page.getByRole('checkbox', { name: 'Выбрать все строки примера' });
  await all.check();
  const rows = page.locator('[data-catalog-check-row]');
  expect(await rows.count()).toBeGreaterThan(1);
  for (const row of await rows.all()) await expect(row).toBeChecked();
  await rows.first().uncheck();
  await expect(all).not.toBeChecked();
  expect(await all.evaluate(element => element.indeterminate)).toBe(true);
  await expect(page.locator('[data-catalog-selection-count]')).toContainText(String(await rows.count() - 1));
});

test('конструктор: поиск, выбор записи и живое описание с просмотром', async ({ page }) => {
  await go(page, 'screens/constructor');
  const search = page.locator('[data-screen-input="records"]');
  await search.fill('Плата управления');
  await expect(page.locator('[data-record-row]:visible')).toHaveCount(1);
  await page.locator('[data-screen-action="record-select"]').filter({ hasText: 'Плата управления' }).click();
  await expect(page.locator('.sb-record-pane h2')).toHaveText('Плата управления');
  const description = page.getByRole('textbox', { name: 'Описание записи', exact: true });
  await description.fill('# Проверка\n\n**Измененное** описание.');
  await page.getByRole('button', { name: 'Просмотр описания', exact: true }).click();
  await expect(page.locator('[data-description-preview]')).toContainText('Измененное');
  await page.getByRole('button', { name: 'Редактировать описание', exact: true }).click();
  await expect(description).toHaveValue('# Проверка\n\n**Измененное** описание.');
  await page.getByRole('button', { name: 'Боковая панель', exact: true }).click();
  await expect(page.locator('.sb-demo')).toHaveClass(/is-sidebar-collapsed/);
});

test('календарь: переход месяца, возврат к сегодня и смена вида', async ({ page }) => {
  await go(page, 'screens/calendar');
  const title = page.locator('.sb-month-title');
  const initial = await title.textContent();
  await page.locator('[data-screen-action="calendar-next"]').click();
  await expect(title).not.toHaveText(initial);
  await page.locator('[data-screen-action="calendar-today"]').click();
  await expect(title).toHaveText(initial);
  await page.locator('[data-screen-change="calendar-view"]').selectOption('week');
  await expect(page.locator('.sb-week-view')).toBeVisible();
});

test('задачи: завершение меняет состав активного списка', async ({ page }) => {
  await go(page, 'screens/tasks');
  const boxes = page.locator('[data-screen-change="task-done"]');
  const before = await boxes.count();
  expect(before).toBeGreaterThan(0);
  await boxes.first().click();
  await expect(boxes).toHaveCount(before - 1);
  await page.locator('[data-screen-action="task-filter"][data-filter="done"]').click();
  expect(await boxes.count()).toBeGreaterThan(0);
  await expect(boxes.first()).toBeChecked();
});

test('расширения: поиск и открытие формы водяного знака', async ({ page }) => {
  await go(page, 'screens/extensions');
  await page.getByRole('searchbox', { name: 'Поиск расширений' }).fill('Водяной');
  await expect(page.locator('[data-extension-card]')).toHaveCount(1);
  await page.locator('[data-screen-action="extension-open"]').click();
  await expect(page.getByRole('dialog')).toContainText('Водяной знак на PDF');
});

for (const kind of windows) {
  test(`окно ${kind}: открытие, ширина, Escape и возврат фокуса`, async ({ page }) => {
    await go(page, 'windows');
    const trigger = page.locator(`[data-dialog="${kind}"]`).first();
    await trigger.click();
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible();
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true);
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
    await expect(trigger).toBeFocused();
  });
}

test('форма: обязательное поле, сохранение и фокус в пределах окна', async ({ page }) => {
  await go(page, 'windows');
  await page.locator('[data-dialog="collection"]').first().click();
  const dialog = page.getByRole('dialog');
  const name = dialog.getByRole('textbox', { name: 'Название коллекции', exact: true });
  await name.focus();
  await page.keyboard.press('Control+k');
  expect(await dialog.evaluate(element => element.contains(document.activeElement))).toBe(true);
  await page.keyboard.press('Meta+k');
  expect(await dialog.evaluate(element => element.contains(document.activeElement))).toBe(true);
  await name.fill('');
  await dialog.locator('[data-demo-save]').click();
  await expect(dialog.locator('[data-demo-error]')).toBeVisible();
  await expect(name).toHaveAttribute('aria-invalid', 'true');
  for (let index = 0; index < 15; index++) {
    await page.keyboard.press('Tab');
    expect(await dialog.evaluate(element => element.contains(document.activeElement))).toBe(true);
  }
  await name.fill('Новая тестовая коллекция');
  await dialog.locator('[data-demo-save]').click();
  await expect(dialog).toBeHidden();
  await expect(page.locator('#toast-root')).toContainText('коллекц');
});

test('фильтр: пустой поиск и выбор значений', async ({ page }) => {
  await go(page, 'windows');
  await page.locator('[data-dialog="filter"]').first().click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('searchbox', { name: 'Поиск значений' }).fill('такогозначениянет');
  await expect(dialog.locator('[data-demo-filter-values]')).toContainText('Совпадений нет');
  await dialog.locator('[data-demo-filter-reset]').click();
  await dialog.locator('[data-demo-filter-all]').uncheck();
  await expect(dialog.locator('[data-demo-filter-count]')).toHaveText('Выбрано 0');
});

test('водяной знак: допустимый ноль, 50/100%, горизонтальный и отрицательный угол', async ({ page }) => {
  await go(page, 'windows');
  await page.locator('[data-dialog="watermark"]').first().click();
  const dialog = page.getByRole('dialog');
  const transparency = dialog.getByRole('spinbutton', { name: 'Прозрачность, %', exact: true });
  const angle = dialog.getByRole('spinbutton', { name: 'Наклон, °', exact: true });
  for (const [value, opacity] of [[0, 1], [50, .5], [100, 0]]) {
    await transparency.fill(String(value));
    await angle.fill('0');
    await expect(dialog.locator('.demo-watermark-block').first()).toHaveCSS('opacity', String(opacity));
  }
  await angle.fill('-25');
  await expect(dialog.locator('[data-demo-watermark-summary]')).toContainText('-25°');
  const first = await transparency.boundingBox(), second = await angle.boundingBox();
  expect(Math.abs(first.y - second.y)).toBeLessThan(2);
  await dialog.locator('[data-demo-save]').click();
  await expect(dialog).toBeHidden();
});

test('разделы и окна помещаются в узкий экран', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  for (const route of routes) {
    await go(page, route);
    await expect(page.locator('main h1')).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), route).toBe(true);
  }
  await go(page, 'windows');
  for (const kind of windows) {
    await page.locator(`[data-dialog="${kind}"]`).first().click();
    const dialog = page.getByRole('dialog');
    expect(await dialog.evaluate(element => element.getBoundingClientRect().right <= innerWidth && element.getBoundingClientRect().left >= 0), kind).toBe(true);
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth + 1), kind).toBe(true);
    await page.keyboard.press('Escape');
  }
});

test('снимки каталога и основных макетов', async ({ page }, testInfo) => {
  for (const route of ['overview', 'components', 'windows', 'screens/constructor', 'screens/calendar', 'screens/settings']) {
    await go(page, route);
    await expect(page.locator('main h1')).toBeVisible();
    await page.screenshot({ path: testInfo.outputPath(`${route.replace('/', '-')}.png`), fullPage: true });
  }
});

test('импорт: выбор источника сохраняется при переходах между шагами', async ({ page }) => {
  await go(page, 'windows');
  await page.locator('[data-dialog="import"]').first().click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('combobox', { name: 'Формат', exact: true }).selectOption('csv');
  await dialog.getByRole('textbox', { name: 'Название коллекции' }).fill('Проверка импорта');
  await dialog.locator('[data-demo-import-next]').click();
  await expect(dialog).toContainText('Сопоставление свойств');
  await dialog.locator('[data-demo-import-back]').click();
  await expect(dialog.getByRole('combobox', { name: 'Формат', exact: true })).toHaveValue('csv');
  await expect(dialog.getByRole('textbox', { name: 'Название коллекции' })).toHaveValue('Проверка импорта');
  await dialog.locator('[data-demo-import-next]').click();
  await dialog.locator('[data-demo-import-next]').click();
  await expect(dialog).toContainText('Данные готовы к импорту');
  await expect(dialog).toContainText('Проверка импорта');
  await dialog.locator('[data-demo-import-next]').click();
  await expect(dialog).toBeHidden();
});

test('выбор файлов: подтверждение доступно только после выбора', async ({ page }) => {
  await go(page, 'windows');
  await page.locator('[data-dialog="files"]').first().click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.locator('[data-demo-save]')).toBeDisabled();
  await dialog.locator('[data-demo-file]').first().check();
  await expect(dialog.locator('[data-demo-file-count]')).toHaveText('Выбрано файлов: 1');
  await expect(dialog.locator('[data-demo-save]')).toBeEnabled();
  await dialog.locator('[data-demo-save]').click();
  await expect(dialog).toBeHidden();
});

test('настройка размера шрифта влияет на макет и не меняет каталог', async ({ page }) => {
  await go(page, 'screens/constructor');
  const sample = '.sb-record-link';
  const initial = await page.locator(sample).first().evaluate(element => parseFloat(getComputedStyle(element).fontSize));
  const catalogSize = await page.locator('.catalog-nav').evaluate(element => getComputedStyle(element).fontSize);
  await page.locator('.catalog-nav [data-route="screens/settings"]').click();
  const slider = page.locator('[data-screen-input="font"]');
  await slider.focus();
  await page.keyboard.press('End');
  await page.locator('.catalog-nav [data-route="screens/constructor"]').click();
  const changed = await page.locator(sample).first().evaluate(element => parseFloat(getComputedStyle(element).fontSize));
  expect(changed).toBeGreaterThan(initial);
  await expect(page.locator('.catalog-nav')).toHaveCSS('font-size', catalogSize);
});

test('закрытие окна останавливает обновление его прогресса', async ({ page }) => {
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await go(page, 'windows');
  await page.locator('[data-dialog="progress"]').first().click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await page.keyboard.press('Escape');
  await page.waitForTimeout(900);
  expect(errors).toEqual([]);
  await expect(page.getByRole('dialog')).toBeHidden();
});
