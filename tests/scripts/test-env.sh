#!/usr/bin/env bash
# Creates, checks and removes the disposable test database container. Usage:
#   test-env.sh setup     new container photoapp-regression-pg on 127.0.0.1:5435, new run folder, API build
#   test-env.sh verify    read-only identity check of the recorded container (also used by the safety tests)
#   test-env.sh teardown  stops the recorded container (started with --rm, so Docker then removes it)
# Requires PHOTOAPP_REAL_SYSID, the system identifier of the real cluster, so it can never be mistaken for it.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

case "${1:-}" in
  setup)
    require_real_sysid
    [[ ! -e "$OUTPUT_U/current-run.env" ]] || die "a run already exists ($OUTPUT_U/current-run.env); run teardown first"
    if port_listening "$DB_PORT"; then die "port $DB_PORT is already in use"; fi
    if docker inspect "$DB_CONTAINER" >/dev/null 2>&1; then die "a container named $DB_CONTAINER already exists"; fi
    run_dir="run-$(date -u +%Y%m%dT%H%M%SZ)"
    run_dir_u=$(inside_output "$OUTPUT_U/$run_dir")
    mkdir -- "$run_dir_u"                      # new folder; fails if it exists
    cid=$(docker run -d --rm --name "$DB_CONTAINER" -p "$DB_HOST:$DB_PORT:5432" \
          -e POSTGRES_DB="$DB_NAME" -e POSTGRES_USER="$DB_USER" -e POSTGRES_PASSWORD="$DB_PASSWORD" postgres:17)
    for _ in $(seq 1 60); do
      if docker exec "$cid" pg_isready -h 127.0.0.1 -U "$DB_USER" -d "$DB_NAME" >/dev/null 2>&1; then break; fi
      sleep 1
    done
    sleep 2   # the image restarts PostgreSQL once after the first initialisation
    docker exec "$cid" pg_isready -h 127.0.0.1 -U "$DB_USER" -d "$DB_NAME" >/dev/null || die "the disposable PostgreSQL did not start"
    sysid=$(docker exec "$cid" psql -X -U "$DB_USER" -d postgres -tAc 'SELECT system_identifier FROM pg_control_system()')
    [[ "$sysid" != "$PHOTOAPP_REAL_SYSID" ]] || die "the new container has the real cluster identifier"
    {
      echo "RUN_DIR='$run_dir'"
      echo "DB_HOST='$DB_HOST'"; echo "DB_PORT='$DB_PORT'"; echo "DB_NAME='$DB_NAME'"; echo "DB_CONTAINER='$DB_CONTAINER'"
      echo "DB_USER='$DB_USER'"; echo "DB_PASSWORD='$DB_PASSWORD'"
      echo "CONTAINER_ID='$cid'"; echo "DB_SYSID='$sysid'"
    } > "$OUTPUT_U/current-run.env"
    verify_target
    echo "container $DB_CONTAINER ${cid:0:12} on $DB_HOST:$DB_PORT, database $DB_NAME, system identifier $sysid"
    echo "building the API into tests/output/api-build ..."
    dotnet build "$(win "$REPO_U/backend/PhotoApp.Api/PhotoApp.Api.csproj")" -o "$(win "$OUTPUT_U/api-build")" -v quiet -nologo > "$run_dir_u/api-build.log" 2>&1 \
      || { tail -20 "$run_dir_u/api-build.log"; die "API build failed"; }
    echo "run folder tests/output/$run_dir"
    ;;
  verify)
    verify_target
    echo "OK: recorded container ${CONTAINER_ID:0:12}, cluster $DB_SYSID, database $DB_NAME"
    ;;
  teardown)
    verify_target
    api_is_stopped || die "the test API is still running; it must be stopped first"
    [[ ! -e "$S3_FILE_U" ]] || die "the S3 test service of this run is still recorded; run s3-env.sh teardown first"
    docker stop "$CONTAINER_ID" >/dev/null
    echo "disposable container ${CONTAINER_ID:0:12} stopped and removed"
    mv -- "$RUN_FILE_U" "$RUN_DIR_U/run.env"
    ;;
  *) echo "usage: test-env.sh setup | verify | teardown" >&2; exit 1 ;;
esac
