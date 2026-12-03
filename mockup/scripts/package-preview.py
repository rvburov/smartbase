#!/usr/bin/env python3
"""Собрать автономный HTML-каталог из снимков интерфейса Avalonia."""

import argparse
import base64
import json
import os
import re
import sys
import tempfile
from pathlib import Path


MOCKUP = Path(__file__).resolve().parent.parent
PNG_SIGNATURE = b'\x89PNG\r\n\x1a\n'
CSS_PLACEHOLDER = '<link rel="stylesheet" href="./styles/base.css">'
JS_PLACEHOLDER = '<script src="./js/app.js" defer></script>'
PNG_DATA_URL = re.compile(r'data:image/png;base64,[A-Za-z0-9+/]+={0,2}', re.IGNORECASE)


class PackageError(Exception):
    """Понятная ошибка входных файлов каталога."""


def read_text(path):
    try:
        return path.read_text(encoding='utf-8')
    except OSError as error:
        raise PackageError(f'Не удалось прочитать {path}: {error.strerror}') from error
    except UnicodeError as error:
        raise PackageError(f'Файл должен быть в UTF-8: {path}') from error


def inline_image(value, manifest_dir, item_name):
    if not isinstance(value, str) or not value:
        raise PackageError(f'У снимка {item_name} не задано поле image.')
    if value.lower().startswith('data:'):
        if not PNG_DATA_URL.fullmatch(value):
            raise PackageError(f'У снимка {item_name} допустим только data:image/png;base64,... .')
        # Готовые data URL сохраняем без декодирования и без вывода их содержимого.
        return value
    image_path = Path(value)
    if image_path.is_absolute() or re.match(r'^[A-Za-z][A-Za-z0-9+.-]*:', value):
        raise PackageError(f'У снимка {item_name} путь image должен быть относительным.')
    image_path = (manifest_dir / image_path).resolve()
    try:
        image_path.relative_to(manifest_dir)
    except ValueError as error:
        raise PackageError(f'Путь снимка {item_name} выходит за каталог манифеста.') from error
    if image_path.suffix.lower() != '.png':
        raise PackageError(f'У снимка {item_name} допустим только файл PNG.')
    if not image_path.is_file():
        raise PackageError(f'Не найден файл снимка {item_name}: {image_path}')
    try:
        image_bytes = image_path.read_bytes()
    except OSError as error:
        raise PackageError(f'Не удалось прочитать снимок {item_name}: {error.strerror}') from error
    if not image_bytes.startswith(PNG_SIGNATURE):
        raise PackageError(f'У снимка {item_name} нет сигнатуры PNG: {image_path}')
    return 'data:image/png;base64,' + base64.b64encode(image_bytes).decode('ascii')


def read_manifest(path):
    if not path.is_file():
        raise PackageError(
            f'Не найден манифест снимков: {path}. '
            'Сначала создайте снимки настоящего интерфейса Avalonia и native/manifest.json '
            'или укажите существующий файл через --manifest.'
        )
    try:
        manifest = json.loads(read_text(path))
    except json.JSONDecodeError as error:
        raise PackageError(f'Некорректный JSON манифеста {path}: строка {error.lineno}.') from error
    if not isinstance(manifest, dict) or manifest.get('schemaVersion') != 1:
        raise PackageError('Манифест должен быть объектом со schemaVersion: 1.')
    if not isinstance(manifest.get('items'), list):
        raise PackageError('В манифесте должен быть массив items.')
    for index, item in enumerate(manifest['items'], start=1):
        if not isinstance(item, dict):
            raise PackageError(f'Элемент items номер {index} должен быть объектом.')
        item_name = str(item.get('id', index))
        item['image'] = inline_image(item.get('image'), path.parent, item_name)
    return manifest


def script_safe(source):
    # HTML-парсер закрывает script даже внутри строк JavaScript и комментариев.
    return re.sub(r'</script', lambda match: '<\\/' + match.group()[2:], source, flags=re.IGNORECASE)


def make_html(manifest):
    index = read_text(MOCKUP / 'index.html')
    css = read_text(MOCKUP / 'styles' / 'base.css')
    javascript = read_text(MOCKUP / 'js' / 'app.js')
    for placeholder in (CSS_PLACEHOLDER, JS_PLACEHOLDER):
        if index.count(placeholder) != 1:
            raise PackageError(f'В index.html должен быть один плейсхолдер: {placeholder}')
    embedded_manifest = json.dumps(manifest, ensure_ascii=False, separators=(',', ':'), allow_nan=False)
    embedded_manifest = embedded_manifest.replace('<', '\\u003c').replace('\u2028', '\\u2028').replace('\u2029', '\\u2029')
    css = re.sub(r'</style', lambda match: '<\\/' + match.group()[2:], css, flags=re.IGNORECASE)
    index = index.replace(CSS_PLACEHOLDER, '<style>\n' + css + '\n</style>')
    scripts = (
        '<script>\nwindow.__SMARTBASE_NATIVE__=' + embedded_manifest + ';\n</script>\n'
        '<script>\n' + script_safe(javascript) + '\n</script>'
    )
    return index.replace(JS_PLACEHOLDER, scripts)


def write_atomic(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary_path = None
    try:
        with tempfile.NamedTemporaryFile(
            mode='w', encoding='utf-8', newline='\n', dir=path.parent,
            prefix='.' + path.name + '.', suffix='.tmp', delete=False,
        ) as temporary:
            temporary_path = Path(temporary.name)
            temporary.write(content)
        os.replace(temporary_path, path)
    finally:
        if temporary_path is not None and temporary_path.exists():
            temporary_path.unlink()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True, metavar='PATH', help='путь к автономному HTML-файлу')
    parser.add_argument(
        '--manifest', type=Path, default=MOCKUP / 'native' / 'manifest.json', metavar='PATH',
        help='манифест снимков (по умолчанию mockup/native/manifest.json)',
    )
    args = parser.parse_args()
    try:
        manifest = read_manifest(args.manifest.resolve())
        html = make_html(manifest)
        write_atomic(args.output.resolve(), html)
    except (PackageError, OSError, ValueError) as error:
        print(f'Ошибка упаковки: {error}', file=sys.stderr)
        return 1
    print(f'Каталог сохранен: {args.output.resolve()} (снимков: {len(manifest["items"])})')
    return 0


if __name__ == '__main__':
    sys.exit(main())
