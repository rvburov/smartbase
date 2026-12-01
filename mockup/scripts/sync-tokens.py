#!/usr/bin/env python3
"""Экспорт ресурсов SmartBase в макет; --check проверяет актуальность без записи."""
import argparse
import json
import re
import sys
from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
DEST = ROOT / 'mockup'
KEY = '{http://schemas.microsoft.com/winfx/2006/xaml}Key'
SOURCES = ('Colors', 'Typography', 'Controls', 'WindowMetrics', 'Icons')
LABELS = {
    'ColorBg': 'Основной фон', 'ColorSecondaryBg': 'Фон полей и карточек',
    'ColorInactiveBg': 'Неактивная область', 'ColorActivityBar': 'Панель разделов',
    'ColorSeparator': 'Разделители', 'ColorLineStrong': 'Контрастная линия',
    'ColorPrimaryText': 'Основной текст', 'ColorSecondaryText': 'Вторичный текст',
    'ColorAccent': 'Акцент', 'ColorAccentLight': 'Акцентная подложка',
    'ColorRed': 'Ошибка и удаление', 'ColorGreen': 'Успех', 'ColorOrange': 'Предупреждение',
    'ColorRedLight': 'Подложка ошибки', 'ColorGreenLight': 'Подложка успеха',
    'ColorTextSelection': 'Выделение текста', 'ColorCode': 'Код в тексте',
    'ColorHighlight': 'Подсветка', 'ColorHover': 'Наведение',
    'FontSizeSmall': 'Подпись', 'FontSizeBase': 'Основной текст', 'FontSizeH3': 'Подзаголовок',
    'FontSizeMedium': 'Заголовок блока', 'FontSizeLarge': 'Заголовок окна',
    'FontSizeMono': 'Код', 'ControlHeightStandard': 'Высота поля и кнопки',
    'RowHeightStandard': 'Высота строки', 'PopupContentWidth': 'Ширина списка',
    'DialogWidthCompact': 'Компактное окно', 'DialogWidthBase': 'Обычное окно',
    'DialogWidthWide': 'Широкое окно', 'DialogWidthData': 'Окно с данными',
}

def css_name(name):
    return re.sub(r'(?<!^)(?=[A-Z])', '-', name).lower()

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    values, types, paths = {}, {}, {}
    for source in SOURCES:
        for element in ET.parse(ROOT / 'Assets' / 'Styles' / (source + '.axaml')).iter():
            name = element.get(KEY)
            if not name or not element.text or not element.text.strip():
                continue
            kind = element.tag.split('}')[-1]
            if kind not in ('Color', 'Double', 'FontFamily', 'CornerRadius', 'Thickness', 'StreamGeometry'):
                continue
            value = ' '.join(element.text.split())
            values[name], types[name] = value, kind
            if kind == 'StreamGeometry':
                paths[name] = re.sub(r'^F[01]\s*', '', value)
    def items(names):
        return [dict(key=name, value=values[name], label=LABELS.get(name, name)) for name in names if name in values]
    palette_names = [name for name in values if name.startswith('Color') and types[name] == 'Color']
    tokens = {
        'palette': items(palette_names),
        'fontSizes': items(['FontSizeSmall', 'FontSizeBase', 'FontSizeMono', 'FontSizeH3', 'FontSizeMedium', 'FontSizeLarge']),
        'radii': items(['RadiusXS', 'RadiusSmall', 'RadiusBase', 'RadiusMedium', 'RadiusLarge', 'RadiusPill']),
        'metrics': items(['ControlHeightStandard', 'RowHeightStandard', 'PopupContentWidth', 'DialogWidthCompact', 'DialogWidthBase', 'DialogWidthWide', 'DialogWidthData']),
        'spacing': [dict(key='space-' + str(v), value=str(v), label=str(v) + ' px') for v in [4, 8, 12, 16, 20, 24, 32]],
        'values': values,
        'sources': ['Assets/Styles/' + name + '.axaml' for name in SOURCES],
    }
    css = ['/* Создано scripts/sync-tokens.py из ресурсов приложения. */', ':root {']
    for name, value in values.items():
        if types[name] == 'StreamGeometry' or ',' in value and types[name] in ('CornerRadius', 'Thickness'):
            continue
        unit = 'px' if types[name] in ('Double', 'CornerRadius', 'Thickness') and not name.startswith('IconStroke') else ''
        css.append(f'  --{css_name(name)}: {value}{unit};')
    aliases = {
        'bg': 'ColorBg', 'surface': 'ColorBg', 'surface-2': 'ColorSecondaryBg', 'surface-3': 'ColorInactiveBg',
        'page-bg': 'ColorInactiveBg', 'text': 'ColorPrimaryText', 'muted': 'ColorSecondaryText',
        'accent': 'ColorAccent', 'accent-soft': 'ColorAccentLight', 'accent-ink': 'SystemAccentColorDark1',
        'border': 'ColorSeparator', 'border-strong': 'ColorLineStrong', 'hover': 'ColorHover',
        'danger': 'ColorRed', 'danger-soft': 'ColorRedLight', 'success': 'ColorGreen',
        'success-soft': 'ColorGreenLight', 'warning': 'ColorOrange', 'warning-soft': 'ColorHighlight',
        'font-base': 'FontFamilyBase', 'font-mono': 'FontFamilyMono', 'radius-sm': 'RadiusXS',
        'radius': 'RadiusBase', 'radius-md': 'RadiusMedium', 'radius-lg': 'RadiusLarge',
        'control-height': 'ControlHeightStandard',
    }
    for alias, name in aliases.items():
        css.append(f'  --{alias}: var(--{css_name(name)});')
    css += ['}', '']
    outputs = {
        DEST / 'styles/tokens.css': '\n'.join(css),
        DEST / 'js/tokens.js': '// Создано scripts/sync-tokens.py.\nexport const tokens = ' + json.dumps(tokens, ensure_ascii=False, indent=2) + ';\n',
        DEST / 'js/icons.js': '// Геометрии из Assets/Styles/Icons.axaml. Создано scripts/sync-tokens.py.\nexport const icons = ' + json.dumps(paths, ensure_ascii=False, indent=2) + ';\n',
    }
    stale = []
    for path, content in outputs.items():
        if args.check:
            if not path.exists() or path.read_text(encoding='utf-8') != content:
                stale.append(str(path.relative_to(ROOT)))
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content, encoding='utf-8')
    if stale:
        print('Нужно обновить экспорт: ' + ', '.join(stale), file=sys.stderr)
        return 1
    print('Ресурсы макета актуальны.' if args.check else 'Ресурсы макета обновлены.')
    return 0

if __name__ == '__main__':
    sys.exit(main())
