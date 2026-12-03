#!/usr/bin/env python3
"""Экспорт ресурсов AXAML в HTML-макет; --check ничего не записывает и выявляет устаревший экспорт."""
import argparse
import hashlib
import json
import re
import sys
from pathlib import Path
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
DEST = ROOT / 'mockup'
KEY = '{http://schemas.microsoft.com/winfx/2006/xaml}Key'
SOURCES = tuple('Assets/Styles/' + name + '.axaml' for name in (
    'Colors', 'Typography', 'Controls', 'WindowMetrics', 'Icons',
    'SettingRows', 'ComboBoxTheme', 'ZoomPopupThemes',
)) + (
    'Controls/Widgets/AppCheckBox.axaml', 'Controls/Widgets/AppButton.axaml',
    'Controls/Widgets/DateField.axaml', 'Controls/Widgets/TimeField.axaml',
    'Controls/Widgets/SearchInput.axaml', 'Controls/Widgets/Selector.axaml',
    'Controls/Widgets/NoticeBanner.axaml', 'Controls/Components/ActivityBar.axaml',
    'Views/MainWindow.axaml',
)
RESOURCE_TYPES = {'Color', 'Double', 'FontFamily', 'FontWeight', 'CornerRadius', 'Thickness', 'StreamGeometry'}
NUMBER = r'[-+]?(?:\d+(?:\.\d*)?|\.\d+)'
RESOURCE = re.compile(r'^\{(?:Static|Dynamic)Resource\s+(\w+)\}$')
LABELS = {
    'ColorBg': 'Основной фон', 'ColorSecondaryBg': 'Фон полей',
    'ColorInactiveBg': 'Неактивная область', 'ColorActivityBar': 'Панель разделов',
    'ColorSeparator': 'Разделители', 'ColorLineStrong': 'Контрастная линия',
    'ColorPrimaryText': 'Основной текст', 'ColorSecondaryText': 'Вторичный текст',
    'ColorAccent': 'Акцент', 'ColorAccentLight': 'Акцентная подложка',
    'ColorRed': 'Ошибка и удаление', 'ColorGreen': 'Успех', 'ColorOrange': 'Предупреждение',
    'ColorRedLight': 'Подложка ошибки', 'ColorGreenLight': 'Подложка успеха',
    'ColorTextSelection': 'Выделение текста', 'ColorCode': 'Код в тексте',
    'ColorHighlight': 'Подсветка', 'ColorHover': 'Наведение',
    'FontSizeSmall': 'Подпись', 'FontSizeBase': 'Основной текст', 'FontSizeH3': 'Подзаголовок',
    'FontSizeMedium': 'Заголовок блока', 'FontSizeLarge': 'Заголовок окна', 'FontSizeMono': 'Код',
    'ControlHeightStandard': 'Высота поля и кнопки', 'RowHeightStandard': 'Высота строки',
    'PopupContentWidth': 'Ширина списка', 'DialogWidthCompact': 'Компактное окно',
    'DialogWidthBase': 'Обычное окно', 'DialogWidthWide': 'Широкое окно', 'DialogWidthData': 'Окно с данными',
}
ALIASES = {
    'bg': 'ColorBg', 'surface': 'ColorBg', 'surface-2': 'ColorSecondaryBg',
    'surface-3': 'ColorInactiveBg', 'page-bg': 'ColorInactiveBg',
    'text': 'ColorPrimaryText', 'muted': 'ColorSecondaryText',
    'accent': 'ColorAccent', 'accent-soft': 'ColorAccentLight', 'accent-ink': 'SystemAccentColorDark1',
    'border': 'ColorSeparator', 'border-strong': 'ColorLineStrong', 'hover': 'ColorHover',
    'danger': 'ColorRed', 'danger-soft': 'ColorRedLight', 'success': 'ColorGreen',
    'success-soft': 'ColorGreenLight', 'warning': 'ColorOrange', 'warning-soft': 'ColorHighlight',
    'font-base': 'FontFamilyBase', 'font-mono': 'FontFamilyMono',
    'font-weight-normal': 'FontWeightNormal', 'font-weight-bold': 'FontWeightBold',
    'radius-sm': 'RadiusXS', 'radius': 'RadiusBase', 'radius-md': 'RadiusMedium', 'radius-lg': 'RadiusLarge',
    'control-height': 'ControlHeightStandard', 'font-size': 'FontSizeBase',
}
ICON_ALIASES = {
    'calendar': 'IconCalendarDate', 'table': 'IconCollection', 'document': 'IconFileText',
    'file': 'IconFileText', 'columns': 'IconMoveHorizontal', 'import': 'IconDownload',
    'export': 'IconOpenExternal', 'warning': 'IconTriangleAlert', 'edit': 'IconPencil',
    'copy': 'IconCopy', 'link': 'IconFieldUrl', 'refresh': 'IconRotateCcw', 'help': 'IconBook',
    'zoomIn': 'IconPlus', 'zoomOut': 'IconMinus', 'paperclip': 'IconFieldFile',
    'stamp': 'IconType', 'gripVertical': 'IconMoveVertical', 'arrowUpRight': 'IconOpenExternal',
    'hash': 'IconFieldNumber', 'listChecks': 'IconFieldMultiSelect', 'layers': 'IconBlocks',
    'grid-2x2': 'IconCollection', 'settings-2': 'IconSliders', 'trash-2': 'IconTrash',
    'x': 'IconClose', 'upload': 'IconOpenExternal', 'circle-check': 'IconCheckCheck',
    'checkCircle': 'IconCheckCheck',
}


def local(tag):
    return tag.rsplit('}', 1)[-1]


def css_name(name):
    # Сохраняем прежние имена, включая RadiusXS -> radius-x-s.
    return re.sub(r'(?<!^)(?=[A-Z])', '-', name).lower()


def numbers(value):
    if not re.fullmatch(rf'\s*{NUMBER}(?:\s*,\s*{NUMBER})*\s*', value):
        return None
    return [part.strip() for part in value.split(',')]


def css_value(kind, name, value):
    if kind == 'StreamGeometry':
        return None
    if kind == 'FontWeight':
        weights = {'Thin': '100', 'ExtraLight': '200', 'UltraLight': '200', 'Light': '300',
                   'Normal': '400', 'Regular': '400', 'Medium': '500', 'SemiBold': '600',
                   'DemiBold': '600', 'Bold': '700', 'ExtraBold': '800', 'UltraBold': '800',
                   'Black': '900', 'Heavy': '900'}
        if value not in weights and not value.isdigit():
            raise ValueError('Неизвестный вес шрифта: ' + value)
        return weights.get(value, value)
    if kind == 'Color' and re.fullmatch(r'#[\da-fA-F]{8}', value):
        # Avalonia: AARRGGBB; CSS: RRGGBBAA.
        return '#' + value[3:] + value[1:3]
    if kind in ('Double', 'Thickness', 'CornerRadius'):
        parts = numbers(value)
        if parts is None:
            raise ValueError('Нечисловой ресурс ' + name + ': ' + value)
        if kind == 'Thickness':
            if len(parts) == 2:
                parts = [parts[1], parts[0]]
            elif len(parts) == 4:
                parts = [parts[1], parts[2], parts[3], parts[0]]
        unitless = name.startswith('IconStroke') or name == 'CheckBoxGlyphThickness'
        return ' '.join(part + ('' if unitless else 'px') for part in parts)
    return value


def icon_metadata(documents, values, paths, rules):
    result = {name: {'viewBox': '0 0 24 24', 'fillRule': rules[name], 'filled': False} for name in paths}
    for source, document in documents.items():
        parents = {child: parent for parent in document.iter() for child in parent}
        for element in document.iter():
            match = RESOURCE.match(element.get('Data', ''))
            if local(element.tag) != 'Path' or not match or match[1] not in result:
                continue
            name = match[1]
            parent = parents.get(element)
            if parent is not None and local(parent.tag) == 'Canvas':
                width, height = parent.get('Width', ''), parent.get('Height', '')
                if numbers(width) and numbers(height):
                    result[name]['viewBox'] = f'0 0 {width} {height}'
                    result[name]['aspectRatio'] = float(height) / float(width)
            if name == 'CheckBoxGlyphGeometry':
                result[name]['strokeWidth'] = values['CheckBoxGlyphThickness']
            if element.get('Classes') == 'arrow':
                for style in document.iter():
                    if style.get('Selector') == 'ScrollBar Path.arrow':
                        for setter in style:
                            if setter.get('Property') == 'StrokeThickness':
                                result[name]['strokeWidth'] = setter.get('Value')
            result[name].setdefault('usageSource', source)
        for style in document.iter():
            if 'PathIcon' not in style.get('Selector', ''):
                continue
            setters = {child.get('Property'): child.get('Value') for child in style if local(child.tag) == 'Setter'}
            match = RESOURCE.match(setters.get('Data', '') or '')
            if not match or match[1] not in result:
                continue
            name = match[1]
            # PathIcon заполняет геометрию и сам подбирает ее границы. Исключение в
            # исходном словаре — маленький заполненный шеврон ComboBox.
            if re.fullmatch(r'[MLZmlz\d\s.,+-]+', paths[name]):
                points = [float(value) for value in re.findall(NUMBER, paths[name])]
                xs, ys = points[::2], points[1::2]
                if xs and len(xs) == len(ys):
                    result[name]['viewBox'] = ' '.join(format(value, '.12g') for value in (
                        min(xs), min(ys), max(xs) - min(xs), max(ys) - min(ys)))
            result[name].update(filled=True, usageSource=source)
            if numbers(setters.get('Width', '') or '') and numbers(setters.get('Height', '') or ''):
                result[name]['aspectRatio'] = float(setters['Height']) / float(setters['Width'])
    return result


def render():
    values, types, locations, paths, rules, documents = {}, {}, {}, {}, {}, {}
    source_hashes = {source: hashlib.sha256((ROOT / source).read_bytes()).hexdigest() for source in SOURCES}
    for source in SOURCES:
        document = documents[source] = ET.parse(ROOT / source).getroot()
        for element in document.iter():
            name, kind = element.get(KEY), local(element.tag)
            value = ' '.join((element.text or '').split())
            if not name or not value or kind not in RESOURCE_TYPES:
                continue
            if name in values and (values[name] != value or types[name] != kind):
                raise ValueError('Неоднозначный ресурс: ' + name)
            values[name], types[name], locations[name] = value, kind, source
            if kind == 'StreamGeometry':
                prefix = re.match(r'^F([01])\s*', value)
                rules[name] = 'nonzero' if prefix and prefix[1] == '1' else 'evenodd'
                paths[name] = re.sub(r'^F[01]\s*', '', value)

    spacing_sources, style_values = {}, []
    for source, document in documents.items():
        for element in document.iter():
            candidates = [(prop, element.get(prop)) for prop in ('Padding', 'Margin', 'Spacing', 'RowSpacing', 'ColumnSpacing')]
            if local(element.tag) == 'Thickness' and element.get(KEY):
                candidates.append(('Thickness', ' '.join((element.text or '').split())))
            if local(element.tag) == 'Setter' and element.get('Property') in ('Padding', 'Margin', 'Spacing', 'RowSpacing', 'ColumnSpacing'):
                candidates.append((element.get('Property'), element.get('Value')))
            for prop, raw in candidates:
                if raw is None or numbers(raw) is None:
                    continue
                style_values.append({'source': source, 'property': prop, 'value': raw,
                                     'cssValue': css_value('Thickness' if prop in ('Padding', 'Margin', 'Thickness') else 'Double', prop, raw)})
                for part in numbers(raw):
                    if float(part) > 0:
                        spacing_sources.setdefault(format(float(part), 'g'), set()).add(source)

    def items(names):
        return [{'key': name, 'value': values[name], 'label': LABELS.get(name, name),
                 'source': locations[name], 'cssValue': css_value(types[name], name, values[name])}
                for name in names if name in values]

    spacing = [{'key': 'space-' + value.replace('.', '-'), 'value': value, 'label': value + ' DIP', 'sources': sorted(sources)}
               for value, sources in sorted(spacing_sources.items(), key=lambda item: float(item[0]))]
    tokens = {
        'palette': items(name for name in values if name.startswith('Color') and types[name] == 'Color'),
        'fontSizes': items(['FontSizeSmall', 'FontSizeBase', 'FontSizeMono', 'FontSizeH3', 'FontSizeMedium', 'FontSizeLarge']),
        'fontFamilies': items(name for name in values if types[name] == 'FontFamily'),
        'fontWeights': items(name for name in values if types[name] == 'FontWeight'),
        'radii': items(name for name in values if types[name] == 'CornerRadius'),
        'metrics': items(['ControlHeightStandard', 'RowHeightStandard', 'RowHeightTable', 'PopupContentWidth',
                          'DialogWidthCompact', 'DialogWidthBase', 'DialogWidthWide', 'DialogWidthData',
                          'DialogHeightWide', 'DialogHeightData', 'DialogPadding']),
        'widths': items(name for name in values if types[name] == 'Double' and 'Width' in name),
        'spacing': spacing, 'values': values, 'types': types, 'resourceSources': locations,
        'styleValues': style_values, 'sources': list(SOURCES), 'sourceHashes': source_hashes,
        'metadata': {'schemaVersion': 2, 'units': 'Avalonia DIP; 1 DIP = 1 CSS px at scale 1',
                     'generator': 'mockup/scripts/sync-tokens.py',
                     'generatorSha256': hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
                     'sourceDigest': hashlib.sha256(json.dumps(source_hashes, sort_keys=True).encode()).hexdigest()},
    }
    css = ['/* Создано mockup/scripts/sync-tokens.py из AXAML. Не редактировать вручную. */',
           '/* source-sha256: ' + tokens['metadata']['sourceDigest'] + ' */', ':root {']
    for name, value in values.items():
        rendered = css_value(types[name], name, value)
        if rendered is None:
            continue
        css.append(f'  --{css_name(name)}: {rendered};')
        css.append(f'  --{name}: var(--{css_name(name)});')
        css.append(f'  --{name[0].lower() + name[1:]}: var(--{css_name(name)});')
    for alias, name in ALIASES.items():
        if name not in values:
            raise ValueError('Нет исходного ресурса для alias: ' + name)
        if alias != css_name(name):
            css.append(f'  --{alias}: var(--{css_name(name)});')
        css.append(f'  --sb-{alias}: var(--{css_name(name)});')
    for item in spacing:
        css.append(f'  --{item["key"]}: {item["value"]}px;')
        css.append(f'  --sb-{item["key"]}: var(--{item["key"]});')
    css.extend(['}', ''])

    icon_aliases = {}
    for name in paths:
        short = name[4:] if name.startswith('Icon') else name
        for alias in (name, short, short[:1].lower() + short[1:], css_name(short)):
            icon_aliases[alias] = name
    for alias, name in ICON_ALIASES.items():
        if name in paths:
            icon_aliases[alias] = name
            icon_aliases[css_name(alias)] = name
    metrics = icon_metadata(documents, values, paths, rules)
    icon_js = '// Геометрии и метрики из AXAML. Создано mockup/scripts/sync-tokens.py.\n'
    for name, data in [('icons', paths), ('iconMetrics', metrics), ('iconAliases', icon_aliases),
                       ('iconSourceHashes', source_hashes), ('iconTokens', {name: value for name, value in values.items() if name.startswith(('IconSize', 'IconStroke'))})]:
        icon_js += 'export const ' + name + ' = ' + json.dumps(data, ensure_ascii=False, indent=2) + ';\n'
    icon_js += r'''
const escapeAttribute = value => String(value).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;');
export function icon(name, size = 18, extraClass = '') {
  const key = iconAliases[name];
  if (!key) return '';
  const width = Number.isFinite(Number(size)) && Number(size) > 0 ? Number(size) : Number(iconTokens.IconSizeMedium);
  const metric = iconMetrics[key];
  const height = width * (metric.aspectRatio || 1);
  const sizes = ['Small', 'Medium', 'Large', 'XLarge'];
  const tokenSize = sizes.reduce((best, item) => Math.abs(Number(iconTokens['IconSize' + item]) - width) < Math.abs(Number(iconTokens['IconSize' + best]) - width) ? item : best, 'Medium');
  const bold = /(?:^|\s)bold(?:\s|$)/.test(extraClass) || width === Number(iconTokens.IconSizeXLarge);
  const stroke = metric.strokeWidth || iconTokens['IconStroke' + tokenSize + (bold ? 'Bold' : '')];
  return `<svg class="icon${extraClass ? ' ' + escapeAttribute(extraClass) : ''}" width="${width}" height="${height}" viewBox="${metric.viewBox}" fill="${metric.filled ? 'currentColor' : 'none'}" stroke="${metric.filled ? 'none' : 'currentColor'}" stroke-width="${stroke}" stroke-linecap="round" stroke-linejoin="round" fill-rule="${metric.fillRule}" aria-hidden="true" focusable="false" data-icon-resource="${key}"><path d="${escapeAttribute(icons[key])}"/></svg>`;
}
'''
    return {
        DEST / 'styles/tokens.css': '\n'.join(css),
        DEST / 'js/tokens.js': '// Создано mockup/scripts/sync-tokens.py. Не редактировать вручную.\nexport const tokens = ' + json.dumps(tokens, ensure_ascii=False, indent=2) + ';\n',
        DEST / 'js/icons.js': icon_js,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    outputs = render()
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
