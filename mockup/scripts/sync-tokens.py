#!/usr/bin/env python3
"""Токены системы дизайна: mockup/tokens/tokens.json <-> ресурсы AXAML программы.

Команды:
  build  собрать styles/tokens.css, js/tokens.js и js/icons.js из tokens.json;
  push   записать значения tokens.json в AXAML программы, затем build;
  pull   забрать значения из AXAML программы в tokens.json, затем build;
  adopt  принять пробные цвета: themes.light и themes.dark становятся значениями программы
         в tokens.json (все или только названные ресурсы). AXAML меняет следующий push;
  check  ничего не записывает: код 1, если tokens.json и AXAML расходятся
         или сгенерированные файлы устарели.

У цвета программы два значения: value — светлая тема (словарь Default в Colors.axaml), dark —
темная (словарь Dark). themes — проба: цвета, которые видны в макете поверх значений
программы, но push их не переносит, пока владелец не решил (adopt).
"""
import argparse
import hashlib
import json
import re
import sys
from pathlib import Path
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
DEST = ROOT / 'mockup'
TOKENS = DEST / 'tokens' / 'tokens.json'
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
# Типы ресурсов-значений. SolidColorBrush попадает сюда, только если цвет записан
# прямо в атрибуте (кисти полос прокрутки); кисть-ссылка на Color — не токен.
VALUE_TYPES = {'Color', 'Double', 'FontFamily', 'FontWeight', 'CornerRadius', 'Thickness'}
NUMBER = r'[-+]?(?:\d+(?:\.\d*)?|\.\d+)'
RESOURCE = re.compile(r'^\{(?:Static|Dynamic)Resource\s+(\w+)\}$')
COLOR = re.compile(r'^#(?:[\da-fA-F]{6}|[\da-fA-F]{8})$')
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
# Тени собираются из цветов: ссылку на цвет внутрь BoxShadows подставить нельзя.
SHADOWS = {
    'ShadowPane': '0 0 0 1 {ColorPaneEdge}, 0 2 5 0 {ColorPaneShadow}',
    'ShadowPopup': '0 4 16 0 {ColorPopupShadow}',
    'ShadowSmall': '0 1 3 0 {ColorShadow}',
}
DARK_DICTIONARY = '<ResourceDictionary x:Key="Dark">'
WEIGHTS = {'Thin': '100', 'ExtraLight': '200', 'UltraLight': '200', 'Light': '300',
           'Normal': '400', 'Regular': '400', 'Medium': '500', 'SemiBold': '600',
           'DemiBold': '600', 'Bold': '700', 'ExtraBold': '800', 'UltraBold': '800',
           'Black': '900', 'Heavy': '900'}


class TokenError(Exception):
    pass


def local(tag):
    return tag.rsplit('}', 1)[-1]


def css_name(name):
    # Сохраняем прежние имена, включая RadiusXS -> radius-x-s.
    return re.sub(r'(?<!^)(?=[A-Z])', '-', name).lower()


def numbers(value):
    if not re.fullmatch(rf'\s*{NUMBER}(?:\s*,\s*{NUMBER})*\s*', value):
        return None
    return [part.strip() for part in value.split(',')]


def css_color(value):
    # Avalonia: AARRGGBB; CSS: RRGGBBAA.
    return '#' + value[3:] + value[1:3] if len(value) == 9 else value


def css_value(kind, name, value):
    if kind == 'StreamGeometry':
        return None
    if kind == 'FontWeight':
        if value not in WEIGHTS and not value.isdigit():
            raise TokenError('Неизвестный вес шрифта: ' + value)
        return WEIGHTS.get(value, value)
    if kind in ('Color', 'SolidColorBrush'):
        return css_color(value)
    if kind in ('Double', 'Thickness', 'CornerRadius'):
        parts = numbers(value)
        if parts is None:
            raise TokenError('Нечисловой ресурс ' + name + ': ' + value)
        if kind == 'Thickness':
            if len(parts) == 2:
                parts = [parts[1], parts[0]]
            elif len(parts) == 4:
                parts = [parts[1], parts[2], parts[3], parts[0]]
        unitless = name.startswith('IconStroke') or name == 'CheckBoxGlyphThickness'
        return ' '.join(part + ('' if unitless else 'px') for part in parts)
    return value


def validate(kind, name, value):
    if kind in ('Color', 'SolidColorBrush') and not COLOR.match(value):
        raise TokenError(f'{name}: цвет пишется как #RRGGBB или #AARRGGBB, получено {value!r}')
    if kind in ('Double', 'Thickness', 'CornerRadius') and numbers(value) is None:
        raise TokenError(f'{name}: нужно число или числа через запятую, получено {value!r}')
    css_value(kind, name, value)


# ── AXAML ────────────────────────────────────────────────────────────────────

def read_axaml(root=ROOT):
    """Все ресурсы-значения и геометрии из исходных AXAML."""
    result = {'values': {}, 'dark': {}, 'shadows': {}, 'types': {}, 'locations': {}, 'paths': {}, 'rules': {}, 'documents': {},
              'hashes': {source: hashlib.sha256((root / source).read_bytes()).hexdigest() for source in SOURCES}}
    for source in SOURCES:
        document = result['documents'][source] = ET.parse(root / source).getroot()
        darks = {item for dictionary in document.iter() if local(dictionary.tag) == 'ResourceDictionary'
                 and dictionary.get(KEY) == 'Dark' for item in dictionary.iter()}
        for element in document.iter():
            name, kind = element.get(KEY), local(element.tag)
            if not name:
                continue
            if kind == 'BoxShadows':
                result['shadows'][name, 'dark' if element in darks else 'value'] = ' '.join((element.text or '').split())
                continue
            if element in darks and kind == 'Color':
                result['dark'][name] = ' '.join((element.text or '').split())
                continue
            if kind == 'SolidColorBrush' and COLOR.match(element.get('Color') or ''):
                value = element.get('Color')
            elif kind in VALUE_TYPES or kind == 'StreamGeometry':
                value = ' '.join((element.text or '').split())
            else:
                continue
            if not value:
                continue
            if name in result['values'] and (result['values'][name] != value or result['types'][name] != kind):
                raise TokenError('Неоднозначный ресурс: ' + name)
            result['values'][name], result['types'][name], result['locations'][name] = value, kind, source
            if kind == 'StreamGeometry':
                prefix = re.match(r'^F([01])\s*', value)
                result['rules'][name] = 'nonzero' if prefix and prefix[1] == '1' else 'evenodd'
                result['paths'][name] = re.sub(r'^F[01]\s*', '', value)
    # Шеврон ComboBox — геометрия прямо в шаблоне, а не ресурс: берем ее оттуда же.
    for element in result['documents']['Assets/Styles/ComboBoxTheme.axaml'].iter():
        if local(element.tag) == 'PathIcon' and element.get('Name', element.get('{http://schemas.microsoft.com/winfx/2006/xaml}Name')) == 'DropDownGlyph':
            result['paths']['ComboBoxDropDownGlyph'] = element.get('Data')
            result['rules']['ComboBoxDropDownGlyph'] = 'evenodd'
    if 'ComboBoxDropDownGlyph' not in result['paths']:
        raise TokenError('В ComboBoxTheme.axaml не найден PathIcon DropDownGlyph')
    return result


def write_axaml_value(text, kind, name, value, theme='value'):
    """Меняет одно значение в тексте AXAML, не трогая разметку и комментарии."""
    key = re.escape(name)
    if DARK_DICTIONARY in text:
        # Ключи двух тем совпадают: правим только словарь нужной темы.
        start = text.index(DARK_DICTIONARY)
        end = text.index('</ResourceDictionary>', start)
        if theme == 'dark':
            return text[:start] + write_axaml_value(text[start + len(DARK_DICTIONARY):end], kind, name, value).join((DARK_DICTIONARY, text[end:]))
        return (write_axaml_value(text[:start], kind, name, value) + text[start:] if f'x:Key="{name}"' in text[:start]
                else text[:end] + write_axaml_value(text[end:], kind, name, value))
    if kind == 'SolidColorBrush':
        pattern = re.compile(rf'(<SolidColorBrush\b[^>]*\bx:Key="{key}"[^>]*\bColor=")([^"]*)(")'
                             rf'|(<SolidColorBrush\b[^>]*\bColor=")([^"]*)("[^>]*\bx:Key="{key}")')
        def swap(match):
            return (match[1] + value + match[3]) if match[1] else (match[4] + value + match[6])
    else:
        pattern = re.compile(rf'(<(?:x:)?{kind}\b[^>]*\bx:Key="{key}"[^>]*>)([^<]*)(</(?:x:)?{kind}>)')
        def swap(match):
            return match[1] + value + match[3]
    result, count = pattern.subn(swap, text)
    if count != 1:
        raise TokenError(f'{name}: в AXAML найдено {count} мест вместо одного')
    return result


# ── tokens.json ──────────────────────────────────────────────────────────────

def load_tokens(path=TOKENS):
    if not path.exists():
        raise TokenError(f'Нет {path.relative_to(ROOT)}: создайте его командой pull')
    data = json.loads(path.read_text(encoding='utf-8'))
    for name, item in data['resources'].items():
        validate(item['type'], name, item['value'])
        if 'dark' in item:
            validate(item['type'], name, item['dark'])
    for theme, values in data.get('themes', {}).items():
        for name, value in values.items():
            item = data['resources'].get(name)
            if not item:
                raise TokenError(f'Тема {theme}: нет ресурса {name}')
            if item['type'] not in ('Color', 'SolidColorBrush'):
                raise TokenError(f'Тема {theme}: {name} не цвет — темы меняют только цвета')
            validate(item['type'], name, value)
    for theme, values in data.get('mockupOnly', {}).items():
        for name, value in values.items():
            if not COLOR.match(value):
                raise TokenError(f'mockupOnly.{theme}.{name}: нужен цвет #RRGGBB или #AARRGGBB')
    for alias, name in data.get('aliases', {}).items():
        if name not in data['resources'] and name not in data.get('mockupOnly', {}).get('light', {}):
            raise TokenError(f'Псевдоним {alias}: нет токена {name}')
    return data


def dump_tokens(data):
    return json.dumps(data, ensure_ascii=False, indent=2) + '\n'


def tokens_from_axaml(axaml, previous=None):
    previous = previous or {}
    old = previous.get('resources', {})
    resources = {}
    for name, value in axaml['values'].items():
        kind = axaml['types'][name]
        if kind == 'StreamGeometry':
            continue
        item = {'type': kind, 'value': value}
        if name in axaml['dark']:
            item['dark'] = axaml['dark'][name]
        item['source'] = axaml['locations'][name]
        if old.get(name, {}).get('label'):
            item['label'] = old[name]['label']
        resources[name] = item
    data = {key: value for key, value in previous.items() if key != 'resources'}
    data.setdefault('$comment', 'Источник значений системы дизайна. Правка: mockup/README.md, раздел «Токены».')
    data['resources'] = resources
    data.setdefault('themes', {'dark': {}})
    data.setdefault('mockupOnly', {'light': {}, 'dark': {}})
    data.setdefault('aliases', {})
    return data


def shadows(data):
    return {(name, theme): pattern.format(**{key: item.get(theme, item['value']) for key, item in data['resources'].items()})
            for name, pattern in SHADOWS.items() for theme in ('value', 'dark')}


def differences(data, axaml):
    """Расхождения tokens.json и AXAML: (ключ, в json, в AXAML, тема)."""
    result = []
    names = [name for name, kind in axaml['types'].items() if kind != 'StreamGeometry']
    for name in names:
        item = data['resources'].get(name)
        if item is None:
            result.append((name, None, axaml['values'][name], 'value'))
            continue
        if item['value'] != axaml['values'][name] or item['type'] != axaml['types'][name]:
            result.append((name, item['value'], axaml['values'][name], 'value'))
        if item.get('dark') != axaml['dark'].get(name):
            result.append((name, item.get('dark'), axaml['dark'].get(name), 'dark'))
    for name, item in data['resources'].items():
        if name not in axaml['values']:
            result.append((name, item['value'], None, 'value'))
    for (name, theme), wanted in shadows(data).items():
        if axaml['shadows'].get((name, theme)) != wanted:
            result.append((name, wanted, axaml['shadows'].get((name, theme)), theme))
    return result


def effective(data):
    """Цвета каждой темы, как их видно в макете: значения программы и поверх них проба."""
    trial = data.get('themes', {})
    program = {'light': {}, 'dark': {}}
    for name, item in data['resources'].items():
        if 'dark' in item:
            program['light'][name], program['dark'][name] = item['value'], item['dark']
    return {theme: {**values, **trial.get(theme, {})} for theme, values in program.items()}


# ── сборка макета ────────────────────────────────────────────────────────────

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


def scroll_arrows(paths, color):
    """Стрелки полосы прокрутки готовыми картинками: в url() переменная цвета не подставляется.
    Холст 16×8 (8×16) и обводка 2 — как в шаблоне ScrollBar (Controls.axaml)."""
    lines = ['', '  /* Стрелки полосы прокрутки: IconScroll* цветом ColorScrollbarArrow */']
    for side, key, box in (('up', 'IconScrollUp', '16 8'), ('down', 'IconScrollDown', '16 8'),
                           ('left', 'IconScrollLeft', '8 16'), ('right', 'IconScrollRight', '8 16')):
        if key not in paths:
            continue
        svg = (f"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 {box}'><path d='{paths[key]}' fill='none' "
               f"stroke='{color}' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/></svg>")
        lines.append(f'  --scroll-arrow-{side}: url("data:image/svg+xml,{svg.replace("#", "%23")}");')
    return lines


def render(data, axaml):
    resources = data['resources']
    values = {name: item['value'] for name, item in resources.items()}
    types = {name: item['type'] for name, item in resources.items()}
    locations = {name: item['source'] for name, item in resources.items()}
    paths, rules, documents = axaml['paths'], axaml['rules'], axaml['documents']
    extra = data.get('mockupOnly', {})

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
        return [{'key': name, 'value': values[name], 'label': resources[name].get('label', name),
                 'source': locations[name], 'cssValue': css_value(types[name], name, values[name]),
                 **({'programDark': css_color(resources[name]['dark'])} if 'dark' in resources[name] else {}),
                 **{theme: css_color(theme_values[name]) for theme, theme_values in effective(data).items() if name in theme_values}}
                for name in names if name in values]

    spacing = [{'key': 'space-' + value.replace('.', '-'), 'value': value, 'label': value + ' DIP', 'sources': sorted(sources)}
               for value, sources in sorted(spacing_sources.items(), key=lambda item: float(item[0]))]
    themes = {theme: {name: css_color(value) for name, value in theme_values.items()}
              for theme, theme_values in effective(data).items()}
    tokens = {
        'palette': items(name for name in values if types[name] == 'Color' and name.startswith('Color'))
                   + items(name for name in values if types[name] == 'SolidColorBrush'),
        'fontSizes': items(['FontSizeSmall', 'FontSizeBase', 'FontSizeMono', 'FontSizeH3', 'FontSizeMedium', 'FontSizeLarge']),
        'fontFamilies': items(name for name in values if types[name] == 'FontFamily'),
        'fontWeights': items(name for name in values if types[name] == 'FontWeight'),
        'radii': items(name for name in values if types[name] == 'CornerRadius'),
        'metrics': items(['ControlHeightStandard', 'RowHeightStandard', 'RowHeightTable', 'PopupContentWidth',
                          'DialogWidthCompact', 'DialogWidthBase', 'DialogWidthWide', 'DialogWidthData',
                          'DialogHeightWide', 'DialogHeightData', 'DialogPadding']),
        'widths': items(name for name in values if types[name] == 'Double' and 'Width' in name),
        'spacing': spacing, 'values': values, 'types': types, 'resourceSources': locations,
        'themes': themes, 'mockupOnly': extra, 'aliases': data.get('aliases', {}),
        'styleValues': style_values, 'sources': list(SOURCES), 'sourceHashes': axaml['hashes'],
        'metadata': {'schemaVersion': 3, 'units': 'Avalonia DIP; 1 DIP = 1 CSS px at scale 1',
                     'generator': 'mockup/scripts/sync-tokens.py',
                     'generatorSha256': hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
                     'tokensSha256': hashlib.sha256(dump_tokens(data).encode()).hexdigest(),
                     'sourceDigest': hashlib.sha256(json.dumps(axaml['hashes'], sort_keys=True).encode()).hexdigest()},
    }

    # Переменные темы объявлены на корне документа: псевдонимы (var(--…)) вычисляются там же
    # и подхватывают значения выбранной темы. Тему ставит атрибут <html data-theme="dark">.
    css = ['/* Создано mockup/scripts/sync-tokens.py из mockup/tokens/tokens.json. Не редактировать вручную. */',
           '/* tokens-sha256: ' + tokens['metadata']['tokensSha256'] + ' */',
           '', '/* Ресурсы программы */', ':root {']
    for name, value in values.items():
        rendered = css_value(types[name], name, value)
        css.append(f'  --{css_name(name)}: {rendered};')
        css.append(f'  --{name}: var(--{css_name(name)});')
        css.append(f'  --{name[0].lower() + name[1:]}: var(--{css_name(name)});')
    css.append('')
    css.append('  /* Токены только макета */')
    for name, value in extra.get('light', {}).items():
        css.append(f'  --{name}: {css_color(value)};')
    css.append('')
    css.append('  /* Смысловые псевдонимы: стили компонентов пишутся через них */')
    for alias, name in data.get('aliases', {}).items():
        target = css_name(name) if name in values else name
        if alias != target:
            css.append(f'  --{alias}: var(--{target});')
        css.append(f'  --sb-{alias}: var(--{target});')
    css.append('')
    css.append('  /* Шаг отступов, найденный в разметке */')
    for item in spacing:
        css.append(f'  --{item["key"]}: {item["value"]}px;')
        css.append(f'  --sb-{item["key"]}: var(--{item["key"]});')
    css.extend(scroll_arrows(paths, css_value('SolidColorBrush', '', values.get('ColorScrollbarArrow', '#7A7A80'))))
    css.extend(['}', ''])
    for theme, theme_values in themes.items():
        css.append(f'/* Тема «{theme}»: только цвета, остальное общее */')
        css.append(f':root[data-theme="{theme}"] {{')
        css.append(f'  color-scheme: {"dark" if theme == "dark" else "light"};')
        for name, value in theme_values.items():
            css.append(f'  --{css_name(name)}: {value};')
        for name, value in extra.get(theme, {}).items():
            css.append(f'  --{name}: {css_color(value)};')
        if 'ColorScrollbarArrow' in theme_values:
            css.extend(scroll_arrows(paths, theme_values['ColorScrollbarArrow']))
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
    for name, value in [('icons', paths), ('iconMetrics', metrics), ('iconAliases', icon_aliases),
                        ('iconSourceHashes', axaml['hashes']),
                        ('iconTokens', {name: value for name, value in values.items() if name.startswith(('IconSize', 'IconStroke'))})]:
        icon_js += 'export const ' + name + ' = ' + json.dumps(value, ensure_ascii=False, indent=2) + ';\n'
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


def write(outputs):
    for path, content in outputs.items():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding='utf-8')


def show(value):
    return '—' if value is None else value


# ── команды ──────────────────────────────────────────────────────────────────

def command_build():
    write(render(load_tokens(), read_axaml()))
    print('Макет собран из tokens.json.')
    return 0


def command_pull():
    axaml = read_axaml()
    previous = json.loads(TOKENS.read_text(encoding='utf-8')) if TOKENS.exists() else {}
    before = previous.get('resources', {})
    data = tokens_from_axaml(axaml, previous)
    changed = [name for name, item in data['resources'].items() if any(before.get(name, {}).get(key) != item.get(key) for key in ('value', 'dark'))]
    TOKENS.parent.mkdir(parents=True, exist_ok=True)
    TOKENS.write_text(dump_tokens(data), encoding='utf-8')
    data = load_tokens()
    write(render(data, axaml))
    print(f'Из AXAML забрано изменений: {len(changed)}.' + (' ' + ', '.join(changed[:20]) if changed else ''))
    return 0


def command_adopt(names):
    data = load_tokens()
    themes = data.get('themes', {})
    known = {name for values in themes.values() for name in values}
    unknown = [name for name in names if name not in known]
    if unknown:
        raise TokenError('В themes нет: ' + ', '.join(unknown))
    accepted = 0
    for theme, key in (('light', 'value'), ('dark', 'dark')):
        values = themes.get(theme, {})
        for name in [name for name in values if not names or name in names]:
            item = data['resources'][name]
            before, item[key] = item.get(key), values.pop(name)
            accepted += 1
            print(f'  {name} ({theme}): {show(before)} → {item[key]}')
    if not accepted:
        raise TokenError('Принимать нечего: в themes нет пробных цветов')
    TOKENS.write_text(dump_tokens(data), encoding='utf-8')
    write(render(load_tokens(), read_axaml()))
    print(f'Принято значений: {accepted}. Программа еще не менялась: перенести — push.')
    return 0


def command_push():
    data = load_tokens()
    axaml = read_axaml()
    diff = differences(data, axaml)
    missing = [name for name, _, actual, _ in diff if actual is None]
    if missing:
        raise TokenError('В AXAML нет ресурсов: ' + ', '.join(missing) + '. Новый ресурс сначала заводится в AXAML.')
    texts = {}
    for name, wanted, actual, theme in diff:
        if wanted is None:
            continue  # ресурс есть только в AXAML: его забирает pull
        kind = 'BoxShadows' if name in SHADOWS else axaml['types'][name]
        source = SOURCES[0] if name in SHADOWS else axaml['locations'][name]
        text = texts.get(source) or (ROOT / source).read_text(encoding='utf-8')
        texts[source] = write_axaml_value(text, kind, name, wanted, theme)
        print(f'  {name}{" (dark)" if theme == "dark" else ""}: {actual} → {wanted}  ({source})')
    for source, text in texts.items():
        (ROOT / source).write_text(text, encoding='utf-8')
    axaml = read_axaml()
    rest = differences(data, axaml)
    if rest:
        raise TokenError('После записи остались расхождения: ' + ', '.join(name for name, *_ in rest))
    write(render(data, axaml))
    print(f'В AXAML программы записано значений: {sum(1 for _, wanted, *_ in diff if wanted is not None)}.'
          ' Пробные цвета themes (до adopt) остаются только в макете.')
    return 0


def command_check():
    data = load_tokens()
    axaml = read_axaml()
    problems = 0
    diff = differences(data, axaml)
    if diff:
        problems += 1
        print('tokens.json и AXAML расходятся (push — перенести в программу, pull — забрать из нее):', file=sys.stderr)
        for name, wanted, actual, theme in diff:
            print(f'  {name}{" (dark)" if theme == "dark" else ""}: tokens.json {show(wanted)} | AXAML {show(actual)}', file=sys.stderr)
    stale = [str(path.relative_to(ROOT)) for path, content in render(data, axaml).items()
             if not path.exists() or path.read_text(encoding='utf-8') != content]
    if stale:
        problems += 1
        print('Нужно обновить экспорт (build): ' + ', '.join(stale), file=sys.stderr)
    if problems:
        return 1
    print('Ресурсы макета актуальны.')
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('command', nargs='?', choices=('build', 'push', 'pull', 'adopt', 'check'))
    parser.add_argument('names', nargs='*', metavar='ресурс', help='для adopt: только эти ресурсы')
    parser.add_argument('--check', action='store_true', help='то же, что команда check')
    args = parser.parse_args()
    command = 'check' if args.check else args.command
    if args.names and command != 'adopt':
        parser.error('Имена ресурсов принимает только adopt.')
    if not command:
        parser.print_help()
        return 2
    try:
        return {'build': command_build, 'push': command_push, 'pull': command_pull, 'check': command_check,
                'adopt': lambda: command_adopt(args.names)}[command]()
    except TokenError as error:
        print('Ошибка: ' + str(error), file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.exit(main())
