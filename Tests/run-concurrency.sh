#!/usr/bin/env bash
# Последовательная матрица независимых сессий. Только новые тестовые БД и папки.
# ./Tests/run-concurrency.sh --ramp --clients 1000 --out /tmp/sb-load
set -euo pipefail
cd "$(dirname "$0")/.."

clients=
ramp=0
rounds=1
timeout_seconds=180
provider=all
scenario=
output=
p95=
spread=
usage() {
  echo "Tests/run-concurrency.sh [--clients N] [--rounds N] [--timeout-seconds N]"
  echo "  [--provider all|sqlite|postgres] [--scenario all|lifecycle|hotcell|rollback|planning|mixed|same-record|access|structure]"
  echo "  same-record запускается отдельно от all и считает затирание правок ошибкой."
  echo "  [--ramp]  mixed от малой группы до --clients (по умолчанию 1000). При ошибке рост по профилю прекращается."
  echo "  До 1000 сессий SQLite, до 2000 в mixed PostgreSQL. Без --ramp по умолчанию 8 сессий."
  echo "  [--spread-seconds N]  В mixed распределить начало работы уже подключенных участников по интервалу"
  echo "  [--p95-ms N] [--out НОВАЯ_ПАПКА]"
}
while (($#)); do
  if [[ "$1" == --help ]]; then usage; exit 0; fi
  if [[ "$1" == --ramp ]]; then ramp=1; shift; continue; fi
  if (($# < 2)); then usage >&2; exit 2; fi
  case "$1" in
    --clients) clients=$2 ;;
    --rounds) rounds=$2 ;;
    --timeout-seconds) timeout_seconds=$2 ;;
    --provider) provider=$2 ;;
    --scenario) scenario=$2 ;;
    --out) output=$2 ;;
    --p95-ms) p95=$2 ;;
    --spread-seconds) spread=$2 ;;
    *) usage >&2; exit 2 ;;
  esac
  shift 2
done
if ((ramp)); then
  scenario=${scenario:-mixed}
  clients=${clients:-1000}
  if [[ "$scenario" != mixed ]]; then usage >&2; exit 2; fi
else
  scenario=${scenario:-all}
  clients=${clients:-8}
fi
for number in "$clients" "$rounds" "$timeout_seconds"; do
  if [[ ! "$number" =~ ^[1-9][0-9]{0,4}$ ]]; then usage >&2; exit 2; fi
done
if ((clients > 2000 || rounds > 10000 || timeout_seconds > 3600)); then usage >&2; exit 2; fi
if [[ -n "$spread" ]]; then
  if [[ "$scenario" != mixed || ! "$spread" =~ ^[1-9][0-9]{0,3}$ ]] || ((spread >= timeout_seconds)); then
    usage >&2; exit 2
  fi
fi
if ((clients > 1000)) && [[ "$scenario" != mixed || "$provider" == sqlite || ( "$provider" == all && "$ramp" == 0 ) ]]; then
  usage >&2; exit 2
fi
case "$provider" in all|sqlite|postgres) ;; *) usage >&2; exit 2 ;; esac
case "$scenario" in all|lifecycle|hotcell|rollback|planning|mixed|same-record|access|structure) ;; *) usage >&2; exit 2 ;; esac
if [[ -n "$p95" && ! "$p95" =~ ^[0-9]+([.][0-9]+)?$ ]]; then usage >&2; exit 2; fi
if [[ -n "$p95" && ! "$p95" =~ [1-9] ]]; then usage >&2; exit 2; fi
if [[ -z "$output" ]]; then
  output=$(mktemp -d "${TMPDIR:-/tmp}/sb-concurrency.XXXXXXXX")
else
  # mkdir отказывает и для существующей папки: предыдущие отчеты не перезаписываются.
  mkdir -- "$output"
fi
output=$(cd "$output" && pwd)
dotnet build Tests/Benchmarks --configuration Release > "$output/build.log" 2>&1 || {
  cat "$output/build.log" >&2
  exit 1
}
scenarios=(lifecycle hotcell rollback planning mixed access structure)
if [[ "$scenario" != all ]]; then scenarios=("$scenario"); fi
providers=(sqlite postgres)
if [[ "$provider" != all ]]; then providers=("$provider"); fi
printf 'scenario\tprovider\tprofile\texit_code\treport\tclients\n' > "$output/matrix.tsv"
failed=0
for selected_scenario in "${scenarios[@]}"; do
  for selected_provider in "${providers[@]}"; do
    profiles=(server)
    if [[ "$selected_provider" == sqlite ]]; then profiles=(wal shared); fi
    for selected_profile in "${profiles[@]}"; do
      target=$clients
      levels=()
      if ((ramp)); then
        if [[ "$selected_provider" == sqlite ]] && ((target > 1000)); then target=1000; fi
        for n in 8 50 100 250 500 750 1000 1250 1500 1750; do
          if ((n < target)); then levels+=("$n"); fi
        done
      fi
      levels+=("$target")
      passed=0
      for count in "${levels[@]}"; do
        name="$selected_scenario-$selected_provider-$selected_profile"
        if ((ramp)); then name="$name-$count"; fi
        args=(multiuser --provider "$selected_provider" --profile "$selected_profile"
          --scenario "$selected_scenario" --clients "$count" --rounds "$rounds"
          --timeout-seconds "$timeout_seconds" --out "$output/$name")
        if [[ -n "$p95" ]]; then args+=(--p95-ms "$p95"); fi
        if [[ -n "$spread" ]]; then args+=(--spread-seconds "$spread"); fi
        status=0
        dotnet run --project Tests/Benchmarks --configuration Release --no-build -- "${args[@]}" \
          > "$output/$name.log" 2>&1 || status=$?
        result="$output/$name.log"
        for file in report.json incomplete.json setup-error.json; do
          if [[ -f "$output/$name/$file" ]]; then result="$output/$name/$file"; break; fi
        done
        printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$selected_scenario" "$selected_provider" \
          "$selected_profile" "$status" "$result" "$count" >> "$output/matrix.tsv"
        printf '%s: exit=%s; %s\n' "$name" "$status" "$result"
        if [[ "$selected_scenario" == mixed || "$selected_scenario" == same-record ]]; then
          grep -E '^(Итог:|Общая запись:|ОШИБКА |Прогон не выполнен:)' "$output/$name.log" || true
        fi
        if ((status != 0)); then failed=1; break; fi
        passed=$count
      done
      if ((ramp)); then echo "$selected_provider/$selected_profile — последняя успешная ступень $passed из $target"; fi
    done
  done
done
echo "Матрица: $output/matrix.tsv"
exit "$failed"
