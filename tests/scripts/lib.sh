#!/usr/bin/env bash
# Shared settings and safety checks for test-env.sh, run-tests.sh and browser.sh (Git Bash on Windows).
# The tests may only touch the disposable container created by "test-env.sh setup" and files in tests/output.
# Every check fails closed: anything missing or unexpected stops the script with exit code 2.
set -Eeuo pipefail
export MSYS_NO_PATHCONV=1

SCRIPT_DIR=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
REPO_U=$(cd "$SCRIPT_DIR/../.." && pwd)
OUTPUT_U="$REPO_U/tests/output"
REAL_UPLOADS_U="$REPO_U/backend/PhotoApp.Api/uploads"

# The only allowed target. Fixed on purpose, not configurable. The same values are in tests/e2e/lib/safety.mjs.
readonly DB_HOST=127.0.0.1
readonly DB_PORT=5435
readonly DB_NAME=photoapp_regression_test
readonly DB_CONTAINER=photoapp-regression-pg
readonly DB_USER=photoapp_test                        # dedicated test login; the real database has no such role
readonly DB_PASSWORD=photoapp_test_only_not_real
readonly API_PORT=5021

die() { echo "REFUSED: $*" >&2; exit 2; }
pass() { echo "PASS  $*"; }
win() { cygpath -w "$1"; }

require_real_sysid() {
  [[ "${PHOTOAPP_REAL_SYSID:-}" =~ ^[0-9]{10,20}$ ]] || die "PHOTOAPP_REAL_SYSID (system identifier of the real cluster) is missing or invalid; see tests/README.md"
}

# Prints the absolute path of $1 only if it is inside tests/output and no existing part of it is a link or junction.
inside_output() {
  local target="$1"
  [[ -n "$target" ]] || die "empty path"
  mkdir -p -- "$OUTPUT_U"
  [[ ! -L "$OUTPUT_U" ]] || die "tests/output is a link or junction"
  local base; base=$(realpath -- "$OUTPUT_U")
  local full; full=$(realpath -m -- "$target")
  [[ "$full" == "$base/"* ]] || die "path is outside tests/output: $target"
  local rel="${full#"$base"/}" current="$base" part
  IFS='/' read -r -a parts <<<"$rel"
  for part in "${parts[@]}"; do
    current="$current/$part"
    [[ -e "$current" || -L "$current" ]] || break
    [[ ! -L "$current" ]] || die "path contains a symbolic link or junction: $current"
    [[ "$(realpath -- "$current")" == "$base/"* ]] || die "path resolves outside tests/output: $current"
  done
  printf '%s\n' "$full"
}

port_listening() {   # $1 = port
  local listing; listing=$(netstat -ano)
  grep -Eq ":$1 +[^ ]+ +LISTENING" <<<"$listing"
}

# ---------------- run file (written by "test-env.sh setup") ----------------
RUN_FILE_U=$(cygpath -u "${TEST_RUN_FILE:-$OUTPUT_U/current-run.env}")   # TEST_RUN_FILE is only used by the negative safety tests

run_value() {   # $1 = key. Reads KEY='value' lines; the file is never executed.
  local line; line=$(grep -E "^$1='[^']*'\$" -- "$RUN_FILE_U" | tail -1 || true)
  [[ -n "$line" ]] || die "run file has no valid $1"
  line="${line#*=\'}"; printf '%s\n' "${line%\'}"
}

load_run() {
  require_real_sysid
  RUN_FILE_U=$(inside_output "$RUN_FILE_U")
  [[ -f "$RUN_FILE_U" ]] || die "no run file; run tests/scripts/test-env.sh setup first"
  [[ "$(run_value DB_HOST)" == "$DB_HOST" ]] || die "host must be exactly $DB_HOST"
  [[ "$(run_value DB_PORT)" == "$DB_PORT" ]] || die "port must be exactly $DB_PORT"
  [[ "$(run_value DB_NAME)" == "$DB_NAME" ]] || die "database must be exactly $DB_NAME"
  [[ "$(run_value DB_CONTAINER)" == "$DB_CONTAINER" ]] || die "container must be exactly $DB_CONTAINER"
  [[ "$(run_value DB_USER)" == "$DB_USER" && "$(run_value DB_PASSWORD)" == "$DB_PASSWORD" ]] || die "only the dedicated synthetic test login is allowed"
  CONTAINER_ID=$(run_value CONTAINER_ID); [[ "$CONTAINER_ID" =~ ^[0-9a-f]{64}$ ]] || die "invalid recorded container id"
  DB_SYSID=$(run_value DB_SYSID); [[ "$DB_SYSID" =~ ^[0-9]{10,20}$ ]] || die "invalid recorded system identifier"
  [[ "$DB_SYSID" != "$PHOTOAPP_REAL_SYSID" ]] || die "the recorded system identifier is the real cluster"
  RUN_DIR=$(run_value RUN_DIR); [[ "$RUN_DIR" =~ ^run-[0-9]{8}T[0-9]{6}Z$ ]] || die "invalid run folder name"
  RUN_DIR_U=$(inside_output "$OUTPUT_U/$RUN_DIR"); [[ -d "$RUN_DIR_U" ]] || die "run folder does not exist"
  TEST_CS="Host=$DB_HOST;Port=$DB_PORT;Database=$DB_NAME;Username=$DB_USER;Password=$DB_PASSWORD"
}

# psql in the recorded container (by id). The query runs only if, in the same transaction, the cluster
# identity and database name match the recorded run. $1 = database, $2 = SQL.
psql_guarded() {
  docker exec "$CONTAINER_ID" psql -X -U "$DB_USER" -d "$1" -v ON_ERROR_STOP=1 -tAc \
    "DO \$g\$ BEGIN IF current_database() <> '$1' OR (SELECT system_identifier FROM pg_control_system())::text <> '$DB_SYSID' THEN RAISE EXCEPTION 'REFUSED: not the recorded disposable cluster'; END IF; END \$g\$; $2" \
    | sed '1{/^DO\r\?$/d}'   # psql prints the guard's own "DO" status line first
}

# Live checks: container id, name and port binding, then cluster identity. Run before every destructive step.
verify_target() {
  load_run
  local info; info=$(docker inspect -f '{{.Id}}|{{.Name}}|{{(index (index .NetworkSettings.Ports "5432/tcp") 0).HostIp}}:{{(index (index .NetworkSettings.Ports "5432/tcp") 0).HostPort}}' "$DB_CONTAINER" 2>/dev/null) \
    || die "container $DB_CONTAINER not found"
  local id name binding; IFS='|' read -r id name binding <<<"$info"
  [[ "$id" == "$CONTAINER_ID" ]] || die "container id differs from the container recorded for this run"
  [[ "$name" == "/$DB_CONTAINER" ]] || die "container name mismatch: $name"
  [[ "$binding" == "$DB_HOST:$DB_PORT" ]] || die "container port binding is $binding, expected $DB_HOST:$DB_PORT"
  [[ "$(psql_guarded postgres "SELECT (SELECT system_identifier FROM pg_control_system())::text")" == "$DB_SYSID" ]] || die "cluster identity mismatch"
}

# ---------------- test API process (only the process started here) ----------------
api_pid_file() { printf '%s\n' "$RUN_DIR_U/api.pid"; }
api_is_stopped() { [[ ! -f "$(api_pid_file)" ]] && ! port_listening "$API_PORT"; }

# $1 = uploads folder, $2 = log file (both inside the run folder)
start_api() {
  local uploads_u log_u temp_u
  uploads_u=$(inside_output "$1"); log_u=$(inside_output "$2")
  # Step 9B.2: temporary files of uploads go to the suite's own "-temp" folder next to its uploads folder (created by
  # prepare), never to the uploads folder itself and never to the system temp folder.
  temp_u=$(inside_output "${uploads_u}-temp"); [[ -d "$temp_u" ]] || die "upload temp folder $temp_u does not exist"
  api_is_stopped || die "port $API_PORT is busy or an API pid file exists"
  verify_target
  # The connection string is the disposable database. POSTGRES_* are set to values that cannot work, so the
  # API's .env fallback (it only fills variables that are not set yet) can never reach the real database.
  # Storage__Provider=Local (Step 9B.3): the test API always selects local storage explicitly; run-tests.sh checks its log.
  # ExternalAuth__Enabled=false: Google and GitHub are never registered in tests, even if user secrets exist
  # on this machine, so no request can ever go to a real provider. check-api-target.mjs verifies it.
  ConnectionStrings__PhotoApp="$TEST_CS" PhotoStorage__RootPath="$(win "$uploads_u")" PhotoUpload__TempPath="$(win "$temp_u")" Storage__Provider=Local ASPNETCORE_ENVIRONMENT=Development     ExternalAuth__Enabled=false \
    POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real \
    powershell -NoProfile -Command "\$p = Start-Process -FilePath dotnet -ArgumentList @('$(win "$OUTPUT_U/api-build/PhotoApp.Api.dll")','--urls','http://localhost:$API_PORT') -WorkingDirectory '$(win "$(dirname "$log_u")")' -RedirectStandardOutput '$(win "$log_u")' -RedirectStandardError '$(win "$log_u").err' -WindowStyle Hidden -PassThru; Set-Content -LiteralPath '$(win "$(api_pid_file)")' -Value \$p.Id -Encoding ascii" \
    </dev/null >/dev/null 2>&1
  [[ -f "$(api_pid_file)" ]] || die "could not start the test API"
  local pid; pid=$(tr -d '\r\n ' < "$(api_pid_file)")
  for _ in $(seq 1 60); do
    if [[ "$(curl -s -o /dev/null -w '%{http_code}' "http://localhost:$API_PORT/openapi/v1.json" || true)" == 200 ]]; then
      echo "test API started (Windows PID $pid)"; return 0
    fi
    sleep 1
  done
  die "the test API did not start; see $log_u"
}

stop_api() {
  [[ -f "$(api_pid_file)" ]] || return 0
  local pid; pid=$(tr -d '\r\n ' < "$(api_pid_file)")
  local cmd; cmd=$(powershell -NoProfile -Command "(Get-CimInstance Win32_Process -Filter 'ProcessId=$pid').CommandLine" | tr -d '\r')
  if [[ -n "$cmd" ]]; then
    [[ "$cmd" == *"tests\\output\\api-build\\PhotoApp.Api.dll"* && "$cmd" == *"$API_PORT"* ]] || die "PID $pid is not the test API ($cmd); not stopping it"
    powershell -NoProfile -Command "Stop-Process -Id $pid"
    echo "stopped the test API (Windows PID $pid)"
  fi
  mv -- "$(api_pid_file)" "$(api_pid_file).stopped-$pid"
  for _ in $(seq 1 20); do api_is_stopped && return 0; sleep 0.5; done
  die "port $API_PORT is still in use after stopping the test API"
}

# ---------------- fresh database for one suite ----------------
IMAGES_U="$REPO_U/tests/fixtures/images"

# HARNESS_FILE selects the harness (default activation-tests.cs; external-login-tests.cs for Step 9A.3).
# Both files contain the same guard, so both refuse anything but the recorded disposable database.
run_harness() {   # $1 = uploads folder; other arguments go to the harness
  local uploads_u="$1"; shift
  ( cd -- "$REPO_U/tests/harness" && \
    HARNESS_CS="$TEST_CS" HARNESS_UPLOADS="$(win "$uploads_u")" HARNESS_IMAGE="$(win "$IMAGES_U/patches.png")" \
    TEST_EXPECTED_SYSID="$DB_SYSID" TEST_OUTPUT_DIR="$(win "$OUTPUT_U")" PHOTOAPP_REAL_SYSID="$PHOTOAPP_REAL_SYSID" \
    POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real \
    dotnet run --file "${HARNESS_FILE:-activation-tests.cs}" -- "$@" )
}

# Step 9A authentication setup checks. They build the API's real authentication configuration in memory with
# fake provider credentials and a blocking HTTP handler; they use no database, no files and no network.
# Step 9B.3: storage configuration and Factory Method checks. No database; files only inside $1 (a new, empty folder
# inside tests/output). It also starts tests/output/api-build with wrong storage settings (see the harness header).
run_storage_config_harness() {   # $1 = work folder
  local work_u; work_u=$(inside_output "$1")
  ( cd -- "$REPO_U/tests/harness" &&     TEST_OUTPUT_DIR="$(win "$OUTPUT_U")" HARNESS_WORK="$(win "$work_u")"     POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real     dotnet run --file storage-config-tests.cs )
}
run_auth_harness() {
  ( cd -- "$REPO_U/tests/harness" &&     POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real     dotnet run --file auth-infrastructure-tests.cs )
}

# Fresh database: drop and recreate photoapp_regression_test in the recorded container, apply the migrations
# with the guarded harness, then load the synthetic seed. $1 = suite name (its folders must not exist yet).
prepare() {
  local name="$1"
  SUITE_DIR_U=$(inside_output "$RUN_DIR_U/suite-$name"); UPLOADS_U=$(inside_output "$RUN_DIR_U/uploads-$name")
  UPLOAD_TEMP_U=$(inside_output "$RUN_DIR_U/uploads-$name-temp")   # temporary files of uploads (Step 9B.2)
  [[ ! -e "$SUITE_DIR_U" && ! -e "$UPLOADS_U" && ! -e "$UPLOAD_TEMP_U" ]] || die "folders for suite $name already exist in this run; start a new run"
  mkdir -- "$SUITE_DIR_U" "$UPLOADS_U" "$UPLOAD_TEMP_U"
  verify_target
  api_is_stopped || die "a test API is still running"
  local conns; conns=$(psql_guarded postgres "SELECT count(*) FROM pg_stat_activity WHERE datname='$DB_NAME'")
  [[ "$conns" == 0 ]] || die "$conns open connections to $DB_NAME; not dropping it"
  # DROP DATABASE cannot run inside a transaction, so the identity check is a separate -c in the same psql call:
  # with ON_ERROR_STOP, psql runs the -c commands in order and stops at the first failure.
  local guard="DO \$g\$ BEGIN IF (SELECT system_identifier FROM pg_control_system())::text <> '$DB_SYSID' THEN RAISE EXCEPTION 'REFUSED: not the recorded disposable cluster'; END IF; END \$g\$"
  docker exec "$CONTAINER_ID" psql -X -q -U "$DB_USER" -d postgres -v ON_ERROR_STOP=1 -c "$guard" -c "DROP DATABASE IF EXISTS $DB_NAME" -c "CREATE DATABASE $DB_NAME"
  run_harness "$UPLOADS_U" --migrate-only > "$SUITE_DIR_U/migrate.log" 2>&1 || { cat "$SUITE_DIR_U/migrate.log"; die "migrations failed"; }
  verify_target
  # The seed runs in one transaction behind the same identity check, so it cannot load anywhere else.
  { echo "DO \$g\$ BEGIN IF current_database() <> '$DB_NAME' OR (SELECT system_identifier FROM pg_control_system())::text <> '$DB_SYSID' THEN RAISE EXCEPTION 'REFUSED: not the recorded disposable cluster'; END IF; END \$g\$;"
    cat -- "$REPO_U/tests/fixtures/seed.sql"; } \
    | docker exec -i "$CONTAINER_ID" psql -X -q -U "$DB_USER" -d "$DB_NAME" -v ON_ERROR_STOP=1 -1 >/dev/null
  # Files for the seeded photos 2-6 (5 and 6 deliberately have no thumbnail).
  local i ext
  for i in 2 3 4 5 6; do
    case $i in 2|5) ext=png ;; 3|6) ext=jpg ;; 4) ext=bmp ;; esac
    cp -n -- "$IMAGES_U/patches.$ext" "$UPLOADS_U/seed-$i.$ext"
    if [[ $i -le 4 ]]; then cp -n -- "$IMAGES_U/patches.jpg" "$UPLOADS_U/seed-${i}_thumb.jpg"; fi
  done
  pass "suite $name: fresh database (migrations + synthetic seed) and uploads folder"
}

node_suite() {   # $1 = suite name, $2 = script
  TEST_SUITE="$1" PHOTOAPP_REAL_SYSID="$PHOTOAPP_REAL_SYSID" node "$(win "$REPO_U/tests/e2e/$2")"
}

# ---------------- Step 9B.4: the disposable S3-compatible test service (s3-env.sh) ----------------
# Fixed on purpose, not configurable. The harnesses check the same values again.
readonly S3_HOST=127.0.0.1
readonly S3_PORT=5436
readonly S3_CONTAINER=photoapp-regression-s3
readonly S3_BUCKET=photoapp-regression-test
readonly S3_ENDPOINT="http://$S3_HOST:$S3_PORT"
readonly S3_NETWORK=photoapp-regression-s3-net       # created per run: bridge, IP masquerading disabled
# The exact image, pinned by digest. Empty until a specific image is approved: s3-env.sh setup refuses to run without it.
readonly S3_IMAGE="cgr.dev/chainguard/minio@sha256:33c0bd052ced5ed23feb802e08c43dc241129ceeccec4182be87fdfb7cccfcf7"
S3_FILE_U="$OUTPUT_U/current-s3.env"

s3_value() {   # $1 = key. Reads KEY='value' lines of the S3 record; the file is never executed.
  local line; line=$(grep -E "^$1='[^']*'\$" -- "$S3_FILE_U" | tail -1 || true)
  [[ -n "$line" ]] || die "S3 record has no valid $1"
  line="${line#*=\'}"; printf '%s\n' "${line%\'}"
}

# The S3 record belongs to the active run (current-run.env) and names only the fixed test values.
load_s3() {
  load_run
  S3_FILE_U=$(inside_output "$S3_FILE_U")
  [[ -f "$S3_FILE_U" ]] || die "no S3 record; run tests/scripts/s3-env.sh setup first"
  [[ "$(s3_value RUN_DIR)" == "$RUN_DIR" ]] || die "the S3 record belongs to another run"
  [[ "$(s3_value S3_ENDPOINT)" == "$S3_ENDPOINT" && "$(s3_value S3_BUCKET)" == "$S3_BUCKET" && "$(s3_value S3_CONTAINER)" == "$S3_CONTAINER" ]] || die "the S3 record names another endpoint, bucket or container"
  S3_CONTAINER_ID=$(s3_value S3_CONTAINER_ID); [[ "$S3_CONTAINER_ID" =~ ^[0-9a-f]{64}$ ]] || die "invalid recorded S3 container id"
  S3_IMAGE_RECORDED=$(s3_value S3_IMAGE); [[ -n "$S3_IMAGE" && "$S3_IMAGE_RECORDED" == "$S3_IMAGE" ]] || die "the recorded S3 image is not the approved image"
  S3_ACCESS_KEY=$(s3_value S3_ACCESS_KEY); [[ "$S3_ACCESS_KEY" =~ ^photoapp-test-[0-9a-f]{16}$ ]] || die "invalid synthetic S3 access key"
  S3_SECRET_KEY=$(s3_value S3_SECRET_KEY); [[ "$S3_SECRET_KEY" =~ ^[0-9a-f]{40}$ ]] || die "invalid synthetic S3 secret"
  S3_NETWORK_ID=$(s3_value S3_NETWORK_ID); [[ "$S3_NETWORK_ID" =~ ^[0-9a-f]{64}$ ]] || die "invalid recorded S3 network id"
}

# The recorded network: exact id, name, bridge driver, IP masquerading disabled, and labelled with this run.
verify_s3_network() {
  local info; info=$(docker network inspect -f '{{.Id}}|{{.Name}}|{{.Driver}}|{{index .Options "com.docker.network.bridge.enable_ip_masquerade"}}|{{index .Labels "photoapp.test-run"}}' "$S3_NETWORK" 2>/dev/null) || die "network $S3_NETWORK not found"
  local id name driver masquerade run; IFS='|' read -r id name driver masquerade run <<<"$info"
  [[ "$id" == "$S3_NETWORK_ID" && "$name" == "$S3_NETWORK" && "$driver" == bridge && "$masquerade" == false && "$run" == "$RUN_DIR" ]] \
    || die "S3 network id, name, driver, masquerading or run label mismatch"
}

# Live checks of the S3 container: full id, name, image, and exactly one port binding, to 127.0.0.1:5436.
verify_s3() {
  load_s3
  local info; info=$(docker inspect -f '{{.Id}}|{{.Name}}|{{.Config.Image}}|{{.State.Running}}' "$S3_CONTAINER" 2>/dev/null) || die "container $S3_CONTAINER not found"
  local id name image running; IFS='|' read -r id name image running <<<"$info"
  [[ "$id" == "$S3_CONTAINER_ID" ]] || die "S3 container id differs from the container recorded for this run"
  [[ "$name" == "/$S3_CONTAINER" && "$image" == "$S3_IMAGE" && "$running" == true ]] || die "S3 container name, image or state mismatch"
  local bindings; bindings=$(docker inspect -f '{{range $p, $c := .NetworkSettings.Ports}}{{range $c}}{{$p}}={{.HostIp}}:{{.HostPort}} {{end}}{{end}}' "$S3_CONTAINER_ID")
  [[ "$(echo $bindings)" == "9000/tcp=$S3_HOST:$S3_PORT" ]] || die "S3 container port bindings are '$bindings', expected only 9000/tcp=$S3_HOST:$S3_PORT"
  # Isolation: only the recorded network, DNS 127.0.0.1, user 65532, not privileged, all capabilities dropped, no new privileges, no host
  # directory mounts (only the anonymous volume), console switched off.
  verify_s3_network
  local hc; hc=$(docker inspect -f '{{.HostConfig.NetworkMode}}|{{.HostConfig.Privileged}}|{{json .HostConfig.CapDrop}}|{{json .HostConfig.SecurityOpt}}|{{json .HostConfig.Binds}}|{{range .Mounts}}{{.Type}}:{{.Destination}} {{end}}|{{len .NetworkSettings.Networks}}|{{json .HostConfig.Dns}}|{{.Config.User}}' "$S3_CONTAINER_ID")
  [[ "$hc" == "$S3_NETWORK|false|[\"ALL\"]|[\"no-new-privileges\"]|null|volume:/data |1|[\"127.0.0.1\"]|65532"      || "$hc" == "$S3_NETWORK|false|[\"ALL\"]|[\"no-new-privileges\"]|[]|volume:/data |1|[\"127.0.0.1\"]|65532" ]] || die "S3 container isolation settings differ from the expected ones: $hc"
  local envs; envs=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$S3_CONTAINER_ID")   # checked, never printed
  grep -qx 'MINIO_BROWSER=off' <<<"$envs" || die "the S3 console is not switched off"
}

# Runs a .NET harness with the S3 test target and no AWS configuration of this computer. $1 = harness file, $2 = work folder.
run_s3_tool() {
  local file="$1" work_u; work_u=$(inside_output "$2"); shift 2
  ( for v in $(compgen -e | grep -iE '^(AWS_|HTTP_PROXY$|HTTPS_PROXY$|ALL_PROXY$|NO_PROXY$)' || true); do unset "$v"; done   # no AWS settings, no proxy
    cd -- "$REPO_U/tests/harness" && \
    S3_TEST_ENDPOINT="$S3_ENDPOINT" S3_TEST_BUCKET="$S3_BUCKET" S3_TEST_ACCESS_KEY="$S3_ACCESS_KEY" S3_TEST_SECRET_KEY="$S3_SECRET_KEY" S3_TEST_RUN_ID="$RUN_DIR" \
    HARNESS_WORK="$(win "$work_u")" TEST_OUTPUT_DIR="$(win "$OUTPUT_U")" AWS_EC2_METADATA_DISABLED=true \
    POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real \
    dotnet run --file "$file" -- "$@" )
}

# S3 suites without any service: configuration (s3-config-tests.cs) and the contract with a fake client.
run_s3_offline() {   # $1 = harness file, $2 = work folder (new and empty), other arguments go to the harness
  local file="$1" work_u; work_u=$(inside_output "$2"); shift 2
  ( for v in $(compgen -e | grep -iE '^(AWS_|HTTP_PROXY$|HTTPS_PROXY$|ALL_PROXY$|NO_PROXY$)' || true); do unset "$v"; done   # no AWS settings, no proxy
    cd -- "$REPO_U/tests/harness" && \
    HARNESS_WORK="$(win "$work_u")" TEST_OUTPUT_DIR="$(win "$OUTPUT_U")" AWS_EC2_METADATA_DISABLED=true \
    POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real \
    dotnet run --file "$file" -- "$@" )
}

# The S3-backed API suite: the disposable database (fresh, from prepare) AND the S3 test service.
run_s3_api_harness() {   # $1 = work folder
  local work_u; work_u=$(inside_output "$1")
  ( for v in $(compgen -e | grep -iE '^(AWS_|HTTP_PROXY$|HTTPS_PROXY$|ALL_PROXY$|NO_PROXY$)' || true); do unset "$v"; done   # no AWS settings, no proxy
    cd -- "$REPO_U/tests/harness" && \
    HARNESS_CS="$TEST_CS" TEST_EXPECTED_SYSID="$DB_SYSID" PHOTOAPP_REAL_SYSID="$PHOTOAPP_REAL_SYSID" HARNESS_IMAGES="$(win "$IMAGES_U")" \
    S3_TEST_ENDPOINT="$S3_ENDPOINT" S3_TEST_BUCKET="$S3_BUCKET" S3_TEST_ACCESS_KEY="$S3_ACCESS_KEY" S3_TEST_SECRET_KEY="$S3_SECRET_KEY" S3_TEST_RUN_ID="$RUN_DIR" \
    HARNESS_WORK="$(win "$work_u")" TEST_OUTPUT_DIR="$(win "$OUTPUT_U")" AWS_EC2_METADATA_DISABLED=true \
    POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real \
    dotnet run --file s3-api-tests.cs )
}
