#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0

version=${1:?Supply the release version}
archive_dir=${2:?Supply the release archive directory}
build_dir=${3:?Supply a Linux build directory}
notices=${4:?Supply the Linux dependency notice directory}
archive_dir=$(realpath -m -- "$archive_dir")
build_dir=$(realpath -m -- "$build_dir")
notices=$(realpath -- "$notices")
root=$(cd "$(dirname "$0")/.." && pwd)
source_version=$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$root/Directory.Build.props")
[[ "$version" == "$source_version" ]]
dotnet=${WORKS_LINUX_DOTNET:-$(command -v dotnet)}
export DOTNET_ROOT=$(dirname "$(readlink -f "$dotnet")")
export NUGET_PACKAGES=${NUGET_PACKAGES:-$build_dir/packages}
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_UI_LANGUAGE=en
workspace="$build_dir/workspace"
mkdir -p "$workspace/artifacts/nuget" "$archive_dir"
archive="$archive_dir/Jalium.Works-Headless-$version-linux-x64-aot.tar.gz"
test ! -e "$archive"

tar -C "$root" --exclude=bin --exclude=obj -cf - global.json Directory.Build.props src samples docs/Package.md | tar -C "$workspace" -xf -
shopt -s nullglob nocaseglob
packages=("$root"/artifacts/nuget/*."$version".nupkg)
[[ ${#packages[@]} -eq 9 ]]
cp "${packages[@]}" "$workspace/artifacts/nuget/"
proof=$(mktemp -d "$build_dir/proof-$version.XXXXXXXX")
stage=$(mktemp -d "$build_dir/release-$version.XXXXXXXX")

cd "$workspace"
for project in src/Jalium.Works.Cli src/Jalium.Works.Server samples/Jalium.Works.Sdk.Headless; do
    name=${project##*/}
    if [[ "$name" != Jalium.Works.Server ]]; then
        "$dotnet" restore "$project" --force-evaluate > "$proof/$name.restore.log"
    fi
    "$dotnet" restore "$project" --force-evaluate -p:WorksNativeAot=true > "$proof/$name.aot-restore.log"
    "$dotnet" publish "$project" -c Release --no-restore -p:WorksNativeAot=true -o "$build_dir/publish/$name" > "$proof/$name.publish.log"
    file "$build_dir/publish/$name/$name" | tee "$proof/$name.file.txt"
    grep -q 'ELF 64-bit.*x86-64' "$proof/$name.file.txt"
    test ! -f "$build_dir/publish/$name/libcoreclr.so"
    test ! -f "$build_dir/publish/$name/$name.dll"
    for lock in "$project"/packages.linux*.lock.json; do cp "$lock" "$root/$project/"; done
done

for package in "${packages[@]}"; do
    id=$(basename "$package" ".${version}.nupkg" | tr '[:upper:]' '[:lower:]')
    cmp "$package" "$NUGET_PACKAGES/$id/$version/$id.$version.nupkg"
done

worker="$build_dir/publish/Jalium.Works.Cli/Jalium.Works.Cli"
server="$build_dir/publish/Jalium.Works.Server/Jalium.Works.Server"
sample="$build_dir/publish/Jalium.Works.Sdk.Headless/Jalium.Works.Sdk.Headless"
env -u DISPLAY -u WAYLAND_DISPLAY "$sample" "$proof/workbook.pdf" > "$proof/sdk-local.txt"
grep -Fq 'Reopened a DOCX link and its bookmark.' "$proof/sdk-local.txt"
grep -Fxq WORKS_WORD_SPEECH_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_WORD_INK_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_MAIL_RULES_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_MAIL_MIGRATION_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_MAIL_SMIME_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_CALENDAR_SCHEDULING_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_CALENDAR_ONLINE_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_PPT_CAPTIONS_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_PPT_VIDEO_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_PPT_DIAGRAM_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_PPT_EFFECTS_OK "$proof/sdk-local.txt"
grep -Fxq WORKS_PRESS_PDF_OK "$proof/sdk-local.txt"
grep -Fq 'Reopened native XLSX finance and statistics with guessed roots, regression, and small normal tails.' "$proof/sdk-local.txt"
env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --office-authoring-sample "$proof/office-authoring" > "$proof/office-authoring.txt"
grep -Fxq OFFICE_AUTHORING_OK "$proof/office-authoring.txt"
env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --drawing-roundtrip-sample "$proof/drawings" > "$proof/drawings.txt"
grep -Fxq NATIVE_DRAWING_ROUNDTRIP_OK "$proof/drawings.txt"
env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --notes-workspace-sample "$proof/notes" > "$proof/notes.txt"
grep -Fxq NOTES_WORKSPACE_OK "$proof/notes.txt"
grep -Fxq WORKS_NOTES_RECOVERY_OK "$proof/notes.txt"
grep -Fxq WORKS_NOTES_EXCHANGE_OK "$proof/notes.txt"
grep -Fxq WORKS_NOTES_SYNC_OK "$proof/notes.txt"
grep -Fxq WORKS_NOTES_AUDIO_OK "$proof/notes.txt"
grep -Fxq WORKS_NOTES_TEXT_OK "$proof/notes.txt"
env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --mail-workspace-sample "$proof/mail" > "$proof/mail.txt"
grep -Fq 'Reopened offline mail with byte-identical EML' "$proof/mail.txt"
if [[ $(printf '%s\n' 0.37.0 "$version" | sort -V | head -n 1) == 0.37.0 ]]; then
    env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --contacts-workspace-sample "$proof/contacts" > "$proof/contacts.txt"
    grep -Fxq CONTACTS_WORKSPACE_OK "$proof/contacts.txt"
    env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --word-chart-sample "$proof/word-charts" > "$proof/word-charts.txt"
    grep -Fxq WORD_CHART_OK "$proof/word-charts.txt"
    env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --excel-chart-format-sample "$proof/excel-charts" > "$proof/excel-charts.txt"
    grep -Fxq EXCEL_CHART_FORMAT_OK "$proof/excel-charts.txt"
fi
if [[ $(printf '%s\n' 0.38.0 "$version" | sort -V | head -n 1) == 0.38.0 ]]; then
    env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --tasks-workspace-sample "$proof/tasks" > "$proof/tasks.txt"
    grep -Fxq TASKS_WORKSPACE_OK "$proof/tasks.txt"
    env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --excel-external-link-sample "$proof/external-link" > "$proof/external-link.txt"
    grep -Fxq EXCEL_EXTERNAL_LINK_OK "$proof/external-link.txt"
fi
if [[ $(printf '%s\n' 0.39.0 "$version" | sort -V | head -n 1) == 0.39.0 ]]; then
    env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --verify-project-schedule | grep -Fxq WORKS_PROJECT_SCHEDULE_OK
    env -u DISPLAY -u WAYLAND_DISPLAY "$sample" --verify-diagram | grep -Fxq WORKS_VISIO_SDK_OK
fi
if [[ -n "${JALIUM_WORKS_VERAPDF_JAR:-}" ]]; then
    "$sample" --pdf-tagged-sample "$proof/pdf-tagged" > "$proof/pdf-tagged.txt"
    grep -Fxq PDF_TAGGED_OK "$proof/pdf-tagged.txt"
    "$worker" validate-pdf "$proof/pdf-tagged/Reading-order.pdf" ua1 --report "$proof/tagged-cli.json" > "$proof/tagged-cli.txt"
    grep -Fq '"isCompliant": true' "$proof/tagged-cli.txt"
fi

token=$(openssl rand -hex 32)
digest=$(printf '%s' "$token" | sha256sum | cut -d ' ' -f 1)
tenant=$(cat /proc/sys/kernel/random/uuid)
subject=$(cat /proc/sys/kernel/random/uuid)
printf '[{"tenantId":"%s","subjectId":"%s","tokenSha256":"%s"}]\n' "$tenant" "$subject" "$digest" > "$proof/keys.json"
JALIUM_WORKS_SERVICE_KEYS="$proof/keys.json" JALIUM_WORKS_SERVICE_DATA="$proof/service-data" JALIUM_WORKS_WORKER="$worker" \
    "$server" --urls http://127.0.0.1:0 > "$proof/service.log" 2>&1 &
server_pid=$!
trap 'kill "$server_pid" 2>/dev/null || true; wait "$server_pid" 2>/dev/null || true' EXIT
for ((attempt=0; attempt<80; attempt++)); do
    address=$(sed -n 's/.*Now listening on: \(http:\/\/127\.0\.0\.1:[0-9]\+\).*/\1/p' "$proof/service.log" | head -n 1)
    if [[ -n "$address" ]] && curl -fsS "$address/healthz" >/dev/null; then break; fi
    kill -0 "$server_pid"
    sleep .15
done
test -n "$address"
JALIUM_WORKS_SAMPLE_TOKEN="$token" "$sample" --remote "$address" > "$proof/sdk-remote.txt"
grep -Fxq 'Resolved a permission-filtered search anchor on the restored revision.' "$proof/sdk-remote.txt"
grep -Fq 'Committed a fixed Excel array' "$proof/sdk-remote.txt"
if [[ $(printf '%s\n' 0.37.0 "$version" | sort -V | head -n 1) == 0.37.0 ]]; then
    grep -Fxq 'Verified owner audit and redacted diagnostics through the typed remote SDK.' "$proof/sdk-remote.txt"
fi
unset token
if [[ $(printf '%s\n' 0.38.0 "$version" | sort -V | head -n 1) == 0.38.0 ]]; then
    kill "$server_pid"
    wait "$server_pid" || test "$?" = 143
    trap - EXIT
    "$server" backup --data "$proof/service-data" --output "$proof/service-checkpoint.zip" --keys "$proof/keys.json" > "$proof/service-backup.txt"
    "$server" restore --backup "$proof/service-checkpoint.zip" --data "$proof/service-restored" > "$proof/service-restore.txt"
    grep -Fq 'SERVICE_BACKUP_CREATED format=1' "$proof/service-backup.txt"
    grep -Fq 'SERVICE_RESTORE_VERIFIED format=1' "$proof/service-restore.txt"
    cmp "$proof/keys.json" "$proof/service-restored/configuration/principals.json"
fi

mkdir -p "$stage"/{headless,server,worker,ThirdParty,docs}
for pair in "headless:$sample" "server:$server" "worker:$worker"; do
    folder=${pair%%:*}
    binary=${pair#*:}
    install -m 755 "$binary" "$stage/$folder/"
    for library in "$(dirname "$binary")"/*.so; do install -m 644 "$library" "$stage/$folder/"; done
done
cp "$notices"/*.txt "$stage/ThirdParty/"
cp "$workspace"/src/Jalium.Works.Cli/packages.linux.aot.lock.json "$stage/ThirdParty/Jalium.Works.Cli.packages.linux.aot.lock.json"
cp "$workspace"/src/Jalium.Works.Server/packages.linux.aot.lock.json "$stage/ThirdParty/Jalium.Works.Server.packages.linux.aot.lock.json"
cp "$workspace"/samples/Jalium.Works.Sdk.Headless/packages.linux.aot.lock.json "$stage/ThirdParty/Jalium.Works.Sdk.Headless.packages.linux.aot.lock.json"
cp "$root"/docs/{Aot.md,DeliveryProfile.md,requirements.csv,SDK.md,Service.md,ThirdParty.md} "$stage/docs/"
cp "$root"/{README.md,LICENSE,NOTICE} "$stage/"
printf '%s\n' "$version" > "$stage/version.txt"
(
    cd "$stage"
    find headless server worker -type f -print0 | sort -z | xargs -0 sha256sum > ThirdParty/verified-native-outputs.sha256
    sha256sum -c ThirdParty/verified-native-outputs.sha256
    cp ThirdParty/verified-native-outputs.sha256 "$proof/native-outputs.sha256"
    pending="$archive.partial.$$"
    tar -czf "$pending" .
    mv -n "$pending" "$archive"
    test ! -e "$pending"
)
sha256sum "$archive"
printf 'LINUX_X64_NATIVE_VERIFIED=%s\n' "$proof"
