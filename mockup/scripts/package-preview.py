#!/usr/bin/env python3
"""Собрать редактируемый HTML/CSS-макет и автономный HTML без изображений интерфейса."""
import argparse
import hashlib
import json
import os
import re
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
IMPORT = re.compile(r'^import\s+(.*?)\s+from\s+[\'"](\./[^\'"]+)[\'"];?\s*$', re.M)
DECL = re.compile(r'\bexport\s+(?:(async)\s+)?(const|let|var|function|class)\s+([A-Za-z_$][\w$]*)')
EXPORTED = re.compile(r'^export\s*\{([^}]+)\};?\s*$', re.M)
SCRIPT = '<script id="prototype-script" src="./build/prototype.js" defer></script>'
STYLES = re.compile(r'<link rel="stylesheet" href="(\./[^\"]+)">')


def read(path):
    return path.read_text(encoding='utf-8')


def safe_script(text):
    return re.sub(r'</script', lambda match: '<\\/' + match.group()[2:], text, flags=re.I)


def safe_style(text):
    return re.sub(r'</style', lambda match: '<\\/' + match.group()[2:], text, flags=re.I)


def module_path(parent, dependency):
    result = (parent.parent / dependency).resolve()
    result.relative_to((ROOT / 'js').resolve())
    if result.suffix != '.js':
        raise ValueError('Допустимы только локальные JS-модули: ' + dependency)
    return result


def compile_bundle():
    chunks, seen, visiting = [], set(), set()
    hashes = {}

    def visit(path):
        if path in visiting:
            raise ValueError('Циклический импорт: ' + str(path))
        if path in seen:
            return
        visiting.add(path)
        content = read(path)
        imports = list(IMPORT.finditer(content))
        replacements = {}
        for match in imports:
            target = module_path(path, match.group(2))
            visit(target)
            name = target.stem
            binding = match.group(1).strip()
            if binding.startswith('{') and binding.endswith('}'):
                names = re.sub(r'\bas\b', ':', binding)
                replacements[match.group(0)] = f'const {names} = __modules[{json.dumps(name)}];'
            elif binding.startswith('* as '):
                replacements[match.group(0)] = f'const {binding[5:].strip()} = __modules[{json.dumps(name)}];'
            else:
                raise ValueError('Неподдерживаемый импорт в ' + str(path.relative_to(ROOT)))
        exports = {match.group(3): match.group(3) for match in DECL.finditer(content)}
        for match in EXPORTED.finditer(content):
            for item in match.group(1).split(','):
                fields = item.strip().split(' as ')
                if fields and fields[0]:
                    exports[fields[-1].strip()] = fields[0].strip()
        content = EXPORTED.sub('', content)
        content = DECL.sub(lambda match: (('async ' if match.group(1) else '') + match.group(2) + ' ' + match.group(3)), content)
        for original, replacement in replacements.items():
            content = content.replace(original, replacement)
        if re.search(r'^\s*(?:import|export)\s', content, re.M):
            raise ValueError('В модуле остался необработанный import/export: ' + str(path.relative_to(ROOT)))
        exported = ', '.join(json.dumps(key) + ': ' + value for key, value in exports.items())
        chunks.append(f'__modules[{json.dumps(path.stem)}] = (() => {{\n{content}\nreturn {{{exported}}};\n}})();')
        hashes[str(path.relative_to(ROOT))] = hashlib.sha256(path.read_bytes()).hexdigest()
        visiting.remove(path)
        seen.add(path)

    visit((ROOT / 'js' / 'app.js').resolve())
    digest = hashlib.sha256(json.dumps(hashes, sort_keys=True).encode()).hexdigest()
    return '// Создано scripts/package-preview.py; исходники: js/*.js.\n// sha256: ' + digest + '\n(() => {\n\'use strict\';\nconst __modules = {};\n' + '\n'.join(chunks) + '\n})();\n'


def atomic(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', newline='\n', dir=path.parent, delete=False) as stream:
            temporary = Path(stream.name)
            stream.write(content)
        os.replace(temporary, path)
    finally:
        if temporary and temporary.exists():
            temporary.unlink()


def standalone(bundle):
    html = read(ROOT / 'index.html')
    if html.count(SCRIPT) != 1:
        raise ValueError('Не найден единственный script#prototype-script.')

    def inline(match):
        path = (ROOT / match.group(1)).resolve()
        path.relative_to(ROOT.resolve())
        return '<style>\n' + safe_style(read(path)) + '\n</style>'

    html = STYLES.sub(inline, html)
    return html.replace(SCRIPT, '<script id="prototype-script" defer>\n' + safe_script(bundle) + '\n</script>')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, help='самостоятельный HTML-файл')
    parser.add_argument('--bundle-only', action='store_true', help='обновить build/prototype.js для локального просмотра')
    parser.add_argument('--check', action='store_true', help='проверить актуальность build/prototype.js')
    args = parser.parse_args()
    if not args.output and not args.bundle_only and not args.check:
        parser.error('Укажите --output PATH или --bundle-only.')
    try:
        bundle = compile_bundle()
        destination = ROOT / 'build' / 'prototype.js'
        if args.check:
            if not destination.exists() or read(destination) != bundle:
                raise ValueError('Нужно обновить сборку: python3 mockup/scripts/package-preview.py --bundle-only')
        else:
            atomic(destination, bundle)
        if args.output:
            atomic(args.output.resolve(), standalone(bundle))
            print('Редактируемый HTML/CSS-макет сохранен: ' + str(args.output.resolve()))
        elif not args.check:
            print('JS-макет собран: build/prototype.js')
        else:
            print('JS-макет актуален.')
    except (OSError, UnicodeError, ValueError) as error:
        print('Ошибка сборки макета: ' + str(error), file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
