#!/usr/bin/env bash
# Запускать из корня проекта, в Windows через Git Bash.
# Данные только одноразовые. Существующий набор этим скриптом не открывается.
set -euo pipefail
umask 077
rows=645000
wait=150
view=100
before=
driver=
out=
test_pg=0
pg_cpu=
profile=0
auto_links=0
fresh=0
while (($#)); do
    case "$1" in
        --help)
            echo 'bash Tests/run-desktop.sh --out НОВАЯ_ПАПКА [--test-pg] [--before SmartBase.dll] [--profile] [--auto-links] [--fresh-files]'
            echo 'Дополнительно --records N --idle СЕК --view-idle СЕК --driver ПАПКА_СБОРКИ_SECTIONS --pg-cpu-stat ПУТЬ_К_cpu.stat'
            exit 0 ;;
        --test-pg) test_pg=1; shift; continue ;;
        --profile) profile=1; shift; continue ;;
        --auto-links) auto_links=1; shift; continue ;;
        --fresh-files) fresh=1; shift; continue ;;
        --records) rows=${2:?} ;;
        --idle) wait=${2:?} ;;
        --view-idle) view=${2:?} ;;
        --out) out=${2:?} ;;
        --before) before=${2:?} ;;
        --driver) driver=${2:?} ;;
        --pg-cpu-stat) pg_cpu=${2:?} ;;
        *) echo "Неизвестный параметр $1" >&2; exit 2 ;;
    esac
    shift 2
done
for n in "$rows" "$wait" "$view"; do
    if [[ ! "$n" =~ ^[1-9][0-9]{0,7}$ ]]; then echo 'Нужно целое число больше нуля' >&2; exit 2; fi
done
if [[ -z "$out" || -e "$out" || -L "$out" ]] || ((rows < 100 || rows > 10000000)); then
    echo 'Укажите --out с новым каталогом и число записей от 100 до 10000000' >&2
    exit 2
fi
if ((fresh)) && [[ -z "$before" || "$test_pg" == 1 ]]; then
    echo 'Для --fresh-files нужны --before и набор из девяти SQLite без --test-pg' >&2
    exit 2
fi
if [[ -n "$before" && ! -f "$before" ]]; then echo 'Не найдена исходная сборка SmartBase' >&2; exit 2; fi
if ((test_pg)) && [[ -z "${SMARTBASE_BENCH_PG:-}" ]]; then
    echo 'Для двух пустых локальных баз стенда нужна переменная SMARTBASE_BENCH_PG' >&2
    exit 2
fi
if [[ -n "$pg_cpu" ]] && [[ "$test_pg" != 1 || ! -r "$pg_cpu" || "${pg_cpu##*/}" != cpu.stat ]]; then
    echo 'Укажите --test-pg и путь к cpu.stat отдельной группы процессов тестового PostgreSQL' >&2
    exit 2
fi
if [[ -z "$driver" ]]; then
    dotnet build Tests/Sections -c Release -m:1
    driver=artifacts/bin/Sections/release
fi
runner=SmartBase.Tests.Sections.dll
if [[ ! -f "$driver/$runner" || ! -f "$driver/SmartBase.dll" ]]; then echo 'Не найден стенд Sections' >&2; exit 2; fi
mkdir -p -- "$(dirname -- "$out")"
mkdir -- "$out"
log="$out/logs"
mkdir -- "$log"
# У обычного SmartBase в проекте TieredPGO=false, а у Sections по умолчанию
# нет этой настройки. Используем одинаковый режим для обоих окон, только
# в дочерних процессах измерения. Сборка самого стенда от этого не зависит.
tiered_pgo=${DOTNET_TieredPGO:-0}
# Один и тот же стенд для двух совместимых с ним сборок. Исходники и основную сборку не заменяем.
seed="$driver"
if [[ -n "$before" ]]; then
    seed="$out/before"
    mkdir -- "$seed"
    cp -R "$driver/." "$seed/"
    cp "$before" "$seed/SmartBase.dll"
    if [[ -f "${before%.dll}.pdb" ]]; then cp "${before%.dll}.pdb" "$seed/SmartBase.pdb"; fi
fi
args=(--data "$out/data" --records "$rows")
if ((test_pg)); then args+=(--test-pg); fi
# Для автоматического правила ручное изменение ссылки не подходит.
# В том числе под bash 3.2 с set -u каждый массив содержит хотя бы один аргумент.
scenario=(desktop)
screen=(--snapshots)
if ((auto_links)); then
    args+=(--auto-links)
else
    scenario+=(--exercise)
    screen+=(--inspect-ui --exercise)
fi
if [[ -n "$pg_cpu" ]]; then args+=(--pg-cpu-stat "$pg_cpu"); fi
{
    uname -sm
    case "$tiered_pgo" in
        0|1) echo "DOTNET_TieredPGO=$tiered_pgo" ;;
        *) echo 'DOTNET_TieredPGO=custom' ;;
    esac
    dotnet --list-runtimes | awk '{print $1,$2}'
    echo "records=$rows idle=$wait view_idle=$view postgres=$test_pg profile=$profile auto_links=$auto_links fresh_files=$fresh"
    cksum "$seed/SmartBase.dll" "$driver/SmartBase.dll" "$driver/$runner" | awk '{print $1,$2}'
} > "$log/system.txt"
run_check(){
    local folder=$1 label=$2 mode=$3
    shift 3
    echo "Этап $label"
    DOTNET_TieredPGO="$tiered_pgo" dotnet "$folder/$runner" --only "$mode" "${args[@]}" "$@" 2>&1 | tee "$log/$label.log"
}
run_check "$seed" seed desktopseed
# Процесс заполнения уже завершен. Копируем только созданный выше набор.
# Реестр содержит пути к файлам, поэтому вторую копию откроем по исходному пути.
if ((fresh)); then cp -R "$out/data" "$out/data-fresh"; fi
printf 'run\tphase\tend\tms\tcpu_ms\tcpu_pct\trss_mib\tmanaged_mib\tsqlite_mib\tdisk_read_mib\tdisk_write_mib\tread_calls_mib\tloopback_mib\tpg_cpu_ms\tpeak_rss_mib\n' > "$log/results.tsv"
printf 'run\tphase\telapsed_ms\tstarted\trunning\tmean_ms\tmax_ms\tservice\n' > "$log/services.tsv"
compare_build(){
    local folder=$1 tag=$2 pass
    for pass in first repeat; do
        run_check "$folder" "$tag-$pass" "${scenario[@]}" --views --idle "$wait" --view-idle "$view"
        awk -v name="$tag-$pass" 'BEGIN {OFS="\t"} /^desktop phase=/ {
            for (v in value) delete value[v]
            for (i=2;i<=NF;i++) { split($i,col,"="); value[col[1]]=col[2] }
            print name,value["phase"],value["end"],value["ms"],value["cpu_ms"],value["cpu_pct"],value["rss_mib"],value["managed_mib"],value["sqlite_mib"],value["disk_read_mib"],value["disk_write_mib"],value["read_calls_mib"],value["loopback_mib"],value["pg_cpu_ms"],value["peak_rss_mib"]
        }' "$log/$tag-$pass.log" >> "$log/results.tsv"
        awk -F '\t' -v name="$tag-$pass" 'BEGIN {OFS="\t"} $1 == "service_time" {
            sub(/\r$/, "", $8)
            print name,$2,$3,$4,$5,$6,$7,$8
        }' "$log/$tag-$pass.log" >> "$log/services.tsv"
    done
    # Профилирование и снимки не входят в итоговое сравнение.
    if ((profile)); then run_check "$folder" "$tag-trace" "${scenario[@]}" --profile --idle 20; fi
}
if [[ -n "$before" ]]; then compare_build "$seed" before; fi
if ((fresh)); then
    mv "$out/data" "$out/data-before"
    mv "$out/data-fresh" "$out/data"
fi
compare_build "$driver" after
run_check "$driver" screen desktop "${screen[@]}" --idle 10
echo "Итог $log/results.tsv"
