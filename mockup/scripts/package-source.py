#!/usr/bin/env python3
"""Упаковать редактируемые HTML/CSS/JS-исходники макета вместе с локальной сборкой."""
import argparse
import json
import re
import subprocess
import sys
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED

MOCKUP = Path(__file__).resolve().parent.parent
REPOSITORY = MOCKUP.parent


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    subprocess.run([sys.executable, str(MOCKUP / 'scripts/package-preview.py'), '--bundle-only'], check=True)
    files = [MOCKUP / 'index.html', MOCKUP / 'README.md', MOCKUP / 'package.json', MOCKUP / 'package-lock.json', MOCKUP / 'playwright.config.mjs']
    for folder in ['js', 'styles', 'scripts', 'tests', 'build', 'tokens']:
        files.extend(path for path in (MOCKUP / folder).rglob('*')
                     if path.is_file() and path.suffix in {'.js', '.css', '.py', '.mjs', '.json'} and '__pycache__' not in path.parts)
    match = re.search(r'export const tokens = (\{.*\});\s*$', (MOCKUP / 'js/tokens.js').read_text(encoding='utf-8'), re.S)
    tokens = json.loads(match.group(1))
    # Эти AXAML — копии для проверки экспорта токенов, не исполняемый проект приложения.
    files.extend(REPOSITORY / source for source in tokens['sources'])
    output = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    with ZipFile(output, 'w', compression=ZIP_DEFLATED) as archive:
        for path in sorted(set(files)):
            archive.write(path, str(path.relative_to(REPOSITORY)))
        archive.writestr('README.txt', '''Редактируемый HTML/CSS-макет SmartBase

Откройте mockup/index.html для просмотра подготовленной локальной сборки.
Токены — mockup/tokens/tokens.json, компоненты — mockup/styles/components/,
разделы — mockup/styles/screens/, HTML-шаблоны — mockup/js/.
После правки tokens.json: python3 mockup/scripts/sync-tokens.py build
После правок JS из этой папки выполните:
python3 mockup/scripts/package-preview.py --bundle-only

Самостоятельный HTML без сервера:
python3 mockup/scripts/package-preview.py --output SmartBase.html

Для редактора и сохранения HTML при работе с отдельными файлами:
python3 -m http.server 3000 --bind 127.0.0.1 --directory mockup
Откройте http://127.0.0.1:3000/

Снимки и исполняемая программа в этот архив не включены.
AXAML-файлы — исходные ресурсы для проверки цветов, метрик и иконок.
Полные проверки мест вызова требуют основной репозиторий SmartBase.
''')
    print('Исходники HTML/CSS-макета сохранены: ' + str(output))
    return 0


if __name__ == '__main__':
    sys.exit(main())
