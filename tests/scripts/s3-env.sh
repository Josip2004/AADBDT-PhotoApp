#!/usr/bin/env bash
# Step 9B.4: creates, checks and removes the disposable S3-compatible test service. Usage:
#   s3-env.sh setup     new container photoapp-regression-s3 on 127.0.0.1:5436 for the ACTIVE run (test-env.sh setup
#                       first), synthetic credentials made for this run, bucket photoapp-regression-test with a marker
#   s3-env.sh verify    read-only identity check: container id, name, image, port binding, and the bucket's marker
#   s3-env.sh teardown  stops the recorded container (started with --rm, so Docker removes it and its anonymous volume),
#                       removes the run's test network, and archives the record WITHOUT the synthetic credentials
# Isolation: the container is attached only to a new bridge network with IP masquerading disabled and uses DNS
# 127.0.0.1 (no external names); it runs with all capabilities dropped and no-new-privileges, has the MinIO console
# switched off, and is published only on 127.0.0.1:5436. Setup checks these settings directly; it requires that
# external DNS fails and records outbound TCP as information. The container is NOT fully network-isolated: Docker
# Desktop on this machine allows outbound TCP despite disabled masquerading (accepted for disposable local testing). Setup proves that the host can reach it AND that it cannot reach the outside;
# if either fails, setup removes what it created and stops (there is no automatic fallback).
# The image is fixed in lib.sh (S3_IMAGE, pinned by digest); while it is empty, setup refuses to run.
# No real AWS account, endpoint, bucket or credential is ever used; nothing is published beyond 127.0.0.1.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

random_hex() { od -An -tx1 -N"$1" /dev/urandom | tr -d ' \n'; }

case "${1:-}" in
  setup)
    [[ -n "$S3_IMAGE" && "$S3_IMAGE" == *@sha256:* ]] || die "no approved S3 image (S3_IMAGE in lib.sh must be pinned by digest)"
    verify_target                                   # the active run with its disposable database
    [[ ! -e "$S3_FILE_U" ]] || die "an S3 record already exists ($S3_FILE_U); run s3-env.sh teardown first"
    if port_listening "$S3_PORT"; then die "port $S3_PORT is already in use"; fi
    if docker inspect "$S3_CONTAINER" >/dev/null 2>&1; then die "a container named $S3_CONTAINER already exists"; fi
    if docker network inspect "$S3_NETWORK" >/dev/null 2>&1; then die "a network named $S3_NETWORK already exists"; fi
    # From here on every failure goes through fail_setup (defined below), never through die or set -e, so whatever
    # this attempt created is removed. The variables it uses exist before anything is created.
    s3net=""; s3cid=""; last_http="(not checked)"; last_curl="(not checked)"
    access_key="photoapp-test-$(random_hex 8)"
    secret_key="$(random_hex 20)"
    # Setup failed: record sanitized diagnostics, remove exactly what this attempt created, archive the record
    # without credentials, and stop. $1 = the reason.
    fail_setup() {
      # Diagnostics BEFORE the rollback, so the cause can be determined rather than guessed. Only selected fields
      # are recorded (never the container environment), and the synthetic credentials are replaced.
      attempt=$(date -u +%H%M%S)
      diag="$RUN_DIR_U/s3-setup-diagnostics-$attempt.txt"
      redact() { sed -e "s/$access_key/[SYNTHETIC-ACCESS-KEY]/g" -e "s/$secret_key/[SYNTHETIC-SECRET]/g"; }
      {
        set +e   # collect everything that can be collected; a failing diagnostic command must not end the collection
        echo "== host readiness: last HTTP code '$last_http', last curl exit code $last_curl, waited ${SECONDS}s since script start"
        echo "== host port $S3_PORT listening: $(port_listening "$S3_PORT" && echo yes || echo no)"
        echo "== container state"
        docker inspect -f 'status={{.State.Status}} running={{.State.Running}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}} error={{.State.Error}} started={{.State.StartedAt}} finished={{.State.FinishedAt}} restarts={{.RestartCount}}' "$s3cid" 2>&1
        echo "== user, security, port bindings, mounts"
        docker inspect -f 'user={{.Config.User}} privileged={{.HostConfig.Privileged}} capdrop={{json .HostConfig.CapDrop}} securityopt={{json .HostConfig.SecurityOpt}} bindings={{json .HostConfig.PortBindings}} mounts={{range .Mounts}}{{.Type}}:{{.Destination}}:rw={{.RW}} {{end}}' "$s3cid" 2>&1
        echo "== docker port"; docker port "$s3cid" 2>&1
        echo "== container networks"
        docker inspect -f '{{range $n, $c := .NetworkSettings.Networks}}{{$n}} ip={{$c.IPAddress}} gateway={{$c.Gateway}} {{end}} published={{json .NetworkSettings.Ports}} dns={{json .HostConfig.Dns}}' "$s3cid" 2>&1
        echo "== network"; docker network inspect -f 'name={{.Name}} internal={{.Internal}} driver={{.Driver}} labels={{json .Labels}} ipam={{json .IPAM.Config}} options={{json .Options}}' "$s3net" 2>&1
        echo "== /data inside the container"; timeout 10 docker exec "$s3cid" ls -ldn /data 2>&1 || echo "(no ls available, or the container is not running)"
        echo "== port 9000 from inside the test network (postgres:17 probe, no volumes mounted by us, no database credentials)"
        timeout 30 docker run --rm --network "$S3_NETWORK" --dns 127.0.0.1 --cap-drop ALL --security-opt no-new-privileges --entrypoint bash postgres:17 -c           'timeout 5 bash -c "</dev/tcp/'"$S3_CONTAINER"'/9000" 2>/dev/null && echo "inside: port 9000 open" || echo "inside: port 9000 NOT reachable"' 2>&1
        echo "== container logs (last 200 lines)"; timeout 20 docker logs --tail 200 "$s3cid" 2>&1
      } | redact > "$diag" || true   # a failed diagnostic command must not skip the rollback below
      ! grep -q -E "$access_key|$secret_key" -- "$diag" || { : > "$diag"; echo "diagnostics discarded: a credential remained" >&2; }
      # Guarded rollback: only the exact container and network this attempt created.
      if [[ "$(docker inspect -f '{{.Id}}|{{.Name}}' "$s3cid" 2>/dev/null || true)" == "$s3cid|/$S3_CONTAINER" ]]; then
        docker stop "$s3cid" >/dev/null 2>&1 || echo "WARNING: container ${s3cid:0:12} could not be stopped" >&2
      else
        echo "WARNING: container ${s3cid:0:12} not found with the expected identity; not touched" >&2
      fi
      if [[ "$(docker network inspect -f '{{.Id}}|{{.Name}}|{{index .Labels "photoapp.test-run"}}' "$s3net" 2>/dev/null || true)" == "$s3net|$S3_NETWORK|$RUN_DIR" ]]; then
        docker network rm "$s3net" >/dev/null 2>&1 || echo "WARNING: network $S3_NETWORK could not be removed" >&2
      else
        echo "WARNING: network $S3_NETWORK not found with the expected identity; not touched" >&2
      fi
      if [[ -f "$S3_FILE_U" ]]; then
        failed_record="$RUN_DIR_U/s3-setup-failed-$attempt.env"
        grep -v -E "^S3_(ACCESS_KEY|SECRET_KEY)=" -- "$S3_FILE_U" > "$failed_record" || true
        rm -f -- "$S3_FILE_U"
      fi
      die "$1; diagnostics in $diag; guarded rollback done (any warnings above name what was not removed)"
    }
    # A dedicated bridge network without IP masquerading: Docker can publish the port to the host, but traffic from
    # the container is not translated to the host's address. (Docker Desktop does not publish ports of a container
    # whose only network is --internal: verified on this machine in Step 9B.4.)
    s3net=$(docker network create --driver bridge -o com.docker.network.bridge.enable_ip_masquerade=false --label "photoapp.test-run=$RUN_DIR" "$S3_NETWORK") \
      || fail_setup "the S3 test network could not be created"
    # --rm and an anonymous volume: stopping the container removes both. Only 127.0.0.1:5436 is published.
    s3cid=$(docker run -d --rm --name "$S3_CONTAINER" --network "$S3_NETWORK" -p "$S3_HOST:$S3_PORT:9000" -v /data \
            --dns 127.0.0.1 --cap-drop ALL --security-opt no-new-privileges -e MINIO_BROWSER=off \
            -e MINIO_ROOT_USER="$access_key" -e MINIO_ROOT_PASSWORD="$secret_key" "$S3_IMAGE" server /data) \
      || fail_setup "the S3 test container could not be started"
    {
      echo "RUN_DIR='$RUN_DIR'"; echo "S3_CONTAINER='$S3_CONTAINER'"; echo "S3_CONTAINER_ID='$s3cid'"; echo "S3_IMAGE='$S3_IMAGE'"
      echo "S3_ENDPOINT='$S3_ENDPOINT'"; echo "S3_BUCKET='$S3_BUCKET'"; echo "S3_ACCESS_KEY='$access_key'"; echo "S3_SECRET_KEY='$secret_key'"
      echo "S3_VOLUME='$(docker inspect -f '{{range .Mounts}}{{.Name}}{{end}}' "$s3cid")'"; echo "S3_NETWORK_ID='$s3net'"
    } > "$S3_FILE_U" || fail_setup "the S3 record could not be written"
    # Readiness: at most 60 s in total; each attempt connects within 2 s and finishes within 3 s.
    ready=no; last_http=""; last_curl=""
    deadline=$((SECONDS + 60))
    while (( SECONDS < deadline )); do
      last_curl=0
      last_http=$(curl -s --noproxy '*' --connect-timeout 2 --max-time 3 -o /dev/null -w '%{http_code}' "$S3_ENDPOINT/minio/health/live") || last_curl=$?
      if [[ "$last_http" == 200 ]]; then ready=yes; break; fi
      sleep 1
    done
    if [[ "$ready" != yes ]]; then fail_setup "the S3 test service did not answer on $S3_ENDPOINT within 60 s"; fi
    # The record is loaded in THIS shell (the credential variables are needed for the bucket tool below); it is first
    # checked in a subshell, because load_s3 and verify_s3 stop with die, which would bypass fail_setup.
    ( load_s3 ) || fail_setup "the S3 record just written could not be loaded"
    load_s3
    ( verify_s3 ) || fail_setup "the S3 container or network does not match the approved configuration"
    # Exposure: Docker publishes the service only on 127.0.0.1:5436, and nothing listens on 5436 on another interface.
    published=$(docker port "$s3cid" 2>&1 | tr -d '\r' || true)
    listeners=$(netstat -ano | grep -E "[:.]$S3_PORT +[^ ]+ +LISTENING" | awk '{print $2}' | sort -u | tr '\n' ' ' || true)
    echo "published: $published; host listeners on $S3_PORT: $listeners"
    [[ "$published" == "9000/tcp -> $S3_HOST:$S3_PORT" && "$listeners" == "$S3_HOST:$S3_PORT " ]] || fail_setup "the S3 service is exposed other than only on $S3_HOST:$S3_PORT ($published; $listeners)"
    # Network probe with the already used postgres:17 test image (no new image, no volumes of ours, no database
    # credentials, no database address), on the same network with the same DNS setting. MANDATORY: the S3 container is
    # reachable and an external name does NOT resolve. INFORMATION ONLY (accepted limitation, Step 9B.4): Docker Desktop
    # on this machine allows outbound TCP to public addresses even with IP masquerading disabled, so the container is
    # NOT fully network-isolated; the result is recorded, not required.
    probe=$(timeout 60 docker run --rm --network "$S3_NETWORK" --dns 127.0.0.1 --cap-drop ALL --security-opt no-new-privileges --entrypoint bash postgres:17 -c '
      inside=no; outside1=no; outside2=no; dns=no
      timeout 5 bash -c "</dev/tcp/'"$S3_CONTAINER"'/9000" 2>/dev/null && inside=yes
      timeout 5 bash -c "</dev/tcp/1.1.1.1/443" 2>/dev/null && outside1=yes
      timeout 5 bash -c "</dev/tcp/8.8.8.8/53" 2>/dev/null && outside2=yes
      timeout 5 getent hosts example.com >/dev/null 2>&1 && dns=yes
      echo "inside=$inside outside1=$outside1 outside2=$outside2 dns=$dns"' 2>&1 || true)
    echo "network probe: $probe"
    [[ "$probe" =~ ^inside=yes\ outside1=(yes|no)\ outside2=(yes|no)\ dns=no$ ]] || fail_setup "S3 network check failed: the S3 container must be reachable and external DNS must fail ($probe)"
    [[ "$probe" == *"outside1=no outside2=no"* ]] || echo "INFO: outbound TCP to public addresses is possible from the test network (accepted limitation; not network isolation)"
    { tool_u=$(inside_output "$RUN_DIR_U/s3-setup-$(date -u +%H%M%S)") && mkdir -- "$tool_u"; } || fail_setup "the bucket tool folder could not be created"
    # Creates the bucket and writes this run's marker object (one tool call); its output is the tool's own text only.
    run_s3_tool s3-bucket-tool.cs "$tool_u" create || fail_setup "the test bucket or its marker could not be created"
    echo "S3 test container ${s3cid:0:12} on $S3_ENDPOINT, bucket $S3_BUCKET, synthetic credentials of $RUN_DIR"
    ;;
  verify)
    verify_s3
    tool_u=$(inside_output "$RUN_DIR_U/s3-verify-$(date -u +%H%M%S)"); mkdir -- "$tool_u"
    run_s3_tool s3-bucket-tool.cs "$tool_u" verify || die "the test bucket does not belong to this run"
    echo "OK: recorded S3 container ${S3_CONTAINER_ID:0:12}, $S3_ENDPOINT, bucket $S3_BUCKET"
    ;;
  teardown)
    verify_s3
    api_is_stopped || die "the test API is still running; it must be stopped first"
    volume=$(s3_value S3_VOLUME)
    docker stop "$S3_CONTAINER_ID" >/dev/null
    echo "S3 test container ${S3_CONTAINER_ID:0:12} stopped and removed"
    if [[ -n "$volume" ]] && docker volume inspect "$volume" >/dev/null 2>&1; then echo "WARNING: volume $volume still exists (not removed automatically)"; fi
    # The network is removed only if it is still exactly the recorded one and nothing else is attached to it.
    verify_s3_network
    [[ "$(docker network inspect -f '{{len .Containers}}' "$S3_NETWORK_ID")" == 0 ]] || die "containers are still attached to $S3_NETWORK; not removing it"
    docker network rm "$S3_NETWORK_ID" >/dev/null
    echo "S3 test network $S3_NETWORK removed"
    # The archived record keeps everything needed for audit (run, container, image, endpoint, bucket, volume, network),
    # but not the synthetic credentials: they were only needed while the service ran.
    grep -v -E "^S3_(ACCESS_KEY|SECRET_KEY)=" -- "$S3_FILE_U" > "$RUN_DIR_U/s3.env"
    echo "S3_CREDENTIALS='removed at teardown'" >> "$RUN_DIR_U/s3.env"
    rm -- "$S3_FILE_U"
    ! grep -q -E "$S3_ACCESS_KEY|$S3_SECRET_KEY" -- "$RUN_DIR_U/s3.env" || die "the archived S3 record still contains a credential"
    ;;
  *) echo "usage: s3-env.sh setup | verify | teardown" >&2; exit 1 ;;
esac
