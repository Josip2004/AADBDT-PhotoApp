#!/usr/bin/env bash
# Manual browser check environment (not an automated test). Usage:
#   browser.sh start   fresh database + seed, test API, browser seed data, PRODUCTION frontend build served by
#                      "vite preview" on http://localhost:5173, and the download capture server on 127.0.0.1:5199
#   browser.sh stop    stops only those three processes (each command line is checked first)
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
FRONTEND_U="$REPO_U/frontend"

stop_checked() {   # $1 = pid file, $2 = label, $3 and $4 = text the command line must contain
  [[ -f "$1" ]] || { echo "no $2 running"; return 0; }
  local pid; pid=$(tr -d '\r\n ' < "$1")
  local cmd; cmd=$(powershell -NoProfile -Command "(Get-CimInstance Win32_Process -Filter 'ProcessId=$pid').CommandLine" | tr -d '\r')
  if [[ -n "$cmd" ]]; then
    [[ "$cmd" == *"$3"* && "$cmd" == *"$4"* ]] || die "PID $pid is not the $2 ($cmd); not stopping it"
    powershell -NoProfile -Command "Stop-Process -Id $pid"
    echo "stopped $2 (Windows PID $pid)"
  fi
  mv -- "$1" "$1.stopped-$pid"
}

start_node() {   # $1 = pid file, $2 = log, $3 = working folder, rest = node arguments (Windows paths)
  local pid_file="$1" log="$2" cwd="$3"; shift 3
  local args=""; for a in "$@"; do args+="'$a',"; done
  powershell -NoProfile -Command "\$p = Start-Process -FilePath node -ArgumentList @(${args%,}) -WorkingDirectory '$(win "$cwd")' -RedirectStandardOutput '$(win "$log")' -RedirectStandardError '$(win "$log").err' -WindowStyle Hidden -PassThru; Set-Content -LiteralPath '$(win "$pid_file")' -Value \$p.Id -Encoding ascii" \
    </dev/null >/dev/null 2>&1
  [[ -f "$pid_file" ]] || die "could not start $*"
}

case "${1:-}" in
  start)
    verify_target
    if port_listening 5173; then die "port 5173 is busy"; fi
    if port_listening 5199; then die "port 5199 is busy"; fi
    prepare browser
    start_api "$UPLOADS_U" "$SUITE_DIR_U/api.log"
    node_suite browser check-api-target.mjs
    node_suite browser seed-browser.mjs
    dist_u=$(inside_output "$SUITE_DIR_U/dist")
    # Production build into the run folder; the project's own frontend/dist is not touched.
    ( cd -- "$FRONTEND_U" && VITE_API_BASE_URL=http://localhost:$API_PORT node node_modules/vite/bin/vite.js build --outDir "$(win "$dist_u")" --emptyOutDir ) \
      > "$SUITE_DIR_U/vite-build.log" 2>&1 || { tail -20 "$SUITE_DIR_U/vite-build.log"; die "production build failed"; }
    start_node "$SUITE_DIR_U/preview.pid" "$SUITE_DIR_U/preview.log" "$FRONTEND_U" \
      'node_modules\vite\bin\vite.js' preview --outDir "$(win "$dist_u")" --port 5173 --strictPort
    start_node "$SUITE_DIR_U/capture.pid" "$SUITE_DIR_U/capture.log" "$SUITE_DIR_U" \
      "$(win "$REPO_U/tests/e2e/capture-server.mjs")" "$(win "$SUITE_DIR_U/downloads-browser")"
    for _ in $(seq 1 40); do
      if [[ "$(curl -s -o /dev/null -w '%{http_code}' http://localhost:5173/ || true)" == 200 ]] && port_listening 5199; then
        echo "production frontend on http://localhost:5173 (seed users: tests/e2e/seed-browser.mjs, password Test1234)"
        echo "downloads are captured into $(win "$SUITE_DIR_U/downloads-browser")"
        exit 0
      fi
      sleep 1
    done
    die "preview or capture server did not start; see $SUITE_DIR_U"
    ;;
  stop)
    load_run
    SUITE_DIR_U=$(inside_output "$RUN_DIR_U/suite-browser")
    stop_checked "$SUITE_DIR_U/preview.pid" "vite preview server" "vite.js" "preview"
    stop_checked "$SUITE_DIR_U/capture.pid" "capture server" "capture-server.mjs" "downloads-browser"
    stop_api
    ;;
  *) echo "usage: browser.sh start | stop" >&2; exit 1 ;;
esac
