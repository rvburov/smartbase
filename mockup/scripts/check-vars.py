#!/usr/bin/env python3
"""Проверка стилей макета: каждая var(--имя) объявлена в tokens.css или в самих стилях.

Необъявленная переменная в CSS молча дает пустое значение — элемент теряет цвет или
размер без ошибки. Код 1 и список, если такие есть.
"""
import re
import sys
from pathlib import Path

MOCKUP = Path(__file__).resolve().parents[1]
FILES = sorted((MOCKUP / 'styles').rglob('*.css')) + sorted((MOCKUP / 'js').rglob('*.js'))
SKIP = {'tokens.js', 'icons.js'}


def main():
    declared, used = set(), {}
    for path in FILES:
        if path.name in SKIP:
            continue
        text = path.read_text(encoding='utf-8')
        declared.update(re.findall(r'(--[\w-]+)\s*:', text))
        # Переменные, которые шаблоны задают атрибутом style или через setProperty.
        declared.update(re.findall(r"setProperty\(\s*'(--[\w-]+)'", text))
        declared.update(re.findall(r'style="[^"]*?(--[\w-]+):', text))
        declared.update(re.findall(r"style=\\?'[^']*?(--[\w-]+):", text))
        declared.update(re.findall(r'[;{"`\s](--[\w-]+):\$\{', text))
        for name in re.findall(r'var\(\s*(--[\w-]+)\s*\)', text):
            used.setdefault(name, set()).add(str(path.relative_to(MOCKUP)))
    missing = {name: files for name, files in used.items() if name not in declared}
    if missing:
        print('Необъявленные переменные CSS (var без запасного значения):', file=sys.stderr)
        for name, files in sorted(missing.items()):
            print(f'  {name}: {", ".join(sorted(files))}', file=sys.stderr)
        return 1
    print(f'Переменные CSS объявлены: {len(used)}.')
    return 0


if __name__ == '__main__':
    sys.exit(main())
