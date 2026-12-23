#!/usr/bin/env bash
# Прогон автотестов SmartBase.
#   ./Tests/run-all.sh                   — Unit (быстрый гейт) + Integration (SQLite + PG, если поднят sb-pg)
#                                          + стенды главного окна, настроек копий и фонового UI
#   ./Tests/run-all.sh --with-extensions — плюс тесты расширений (Tests/Extensions/*)
#   ./Tests/run-all.sh --with-bench      — плюс быстрый прогон бенчмарков (маленькие объемы, смоук)
#
# По умолчанию здесь только ЯДРО: тесты расширений — отдельные сборки и отдельный прогон
# (./Tests/run-extensions.sh), см. docs/developer/testing/extension-tests.md.
set -euo pipefail
cd "$(dirname "$0")/.."   # корень репозитория

echo "== Unit (быстрый гейт) =="
dotnet test Tests/Unit

echo
echo "== Integration (SQLite + PostgreSQL, если поднят sb-pg) =="
dotnet test Tests/Integration

echo "== Размещение окон и динамические формы =="
dotnet run --project Tests/WindowPlacement -f net10.0

echo
echo "== Главное окно и панель записи после удаления разделов =="
dotnet run --project Tests/Sections -f net10.0 -- --only mainwindow

echo
echo "== Светлая и темная тема: смена на лету =="
dotnet run --project Tests/Sections -f net10.0 -- --only theme

echo
echo "== Полоса заголовка и поиск по данным =="
dotnet run --project Tests/Sections -f net10.0 -- --only titlebar

echo
echo "== Фильтр баз в календаре и задачах =="
dotnet run --project Tests/Sections -f net10.0 -- --only sidebarfilter

echo
echo "== Профиль и история старой базы без экранов доступа =="
dotnet run --project Tests/RecordPage -f net10.0 -- --only profile

echo
echo "== Свойство «Дата период времени»: окно и открытые виды =="
dotnet run --project Tests/RecordPage -f net10.0 -- --only dateperiod

echo
echo "== Быстрое добавление задач: фокус и назначивший =="
dotnet run --project Tests/TasksQuickAdd -f net10.0

echo
echo "== Резервные копии: настройки и фоновые работы без экрана =="
dotnet run --project Tests/BackupUi -f net10.0

echo
echo "== Фоновые задачи и уведомления: 1000 событий при работающем UI =="
dotnet run --project Tests/ConcurrentUi -f net10.0

if [[ "${1:-}" == "--with-extensions" ]]; then
  echo
  echo "== Расширения (по проекту на расширение) =="
  ./Tests/run-extensions.sh
  echo
  echo "== Размещение окон расширений =="
  shopt -s nullglob
  for project in Tests/Extensions/*/WindowPlacement/*.csproj; do
    dotnet run --project "$project" -f net10.0
  done
fi

if [[ "${1:-}" == "--with-bench" ]]; then
  echo
  echo "== Бенчмарки (быстрый прогон, 50k строк) =="
  dotnet run -c Release --project Tests/Benchmarks -- import --rows 50000
  dotnet run -c Release --project Tests/Benchmarks -- export --rows 50000
  echo
  echo "Полные перф-замеры, сайдбар-стенд и нагрузка PG — см. Tests/README.md."
fi
