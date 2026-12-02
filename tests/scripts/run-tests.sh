#!/usr/bin/env bash
# Runs the automated tests against the disposable environment created by "test-env.sh setup".
#   run-tests.sh                      all: safety, 8a, 8b, 8c, 8e, harness
#   run-tests.sh 8b harness           only the named ones
# Every API suite gets a fresh database (migrations + tests/fixtures/seed.sql), its own uploads folder
# and its own test API process. Results are written to tests/output/<run>/results-<suite>.txt.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

declare -A SUITE_FILE=([8a]=admin.test.mjs [8b]=activity.test.mjs [8c]=statistics.test.mjs [8e]=integration.test.mjs)
suites=("$@"); [[ ${#suites[@]} -gt 0 ]] || suites=(safety 8a 8b 8c 8e harness)
for s in "${suites[@]}"; do [[ "$s" == safety || "$s" == harness || -n "${SUITE_FILE[$s]:-}" ]] || die "unknown suite $s"; done

verify_target
declare -A RESULT
overall=0
for s in "${suites[@]}"; do
  echo; echo "======== $s ========"
  rc=0
  # Each attempt gets its own folders (nothing is ever deleted), for example suite-8a-142233 and uploads-8a-142233.
  key="$s-$(date -u +%H%M%S)"
  case "$s" in
    safety)
      SUITE_DIR_U=$(inside_output "$RUN_DIR_U/suite-$key"); mkdir -- "$SUITE_DIR_U"
      SAFETY_DIR="$(win "$SUITE_DIR_U")" node_suite safety safety.test.mjs > "$RUN_DIR_U/results-safety.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-safety.txt" ;;
    harness)
      prepare "$key"
      run_harness "$UPLOADS_U" > "$RUN_DIR_U/results-harness.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-harness.txt" ;;
    *)
      prepare "$key"
      start_api "$UPLOADS_U" "$SUITE_DIR_U/api.log"
      if node_suite "$key" check-api-target.mjs; then
        node_suite "$key" "${SUITE_FILE[$s]}" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      else
        rc=2; echo "API target check failed; suite not run" > "$RUN_DIR_U/results-$s.txt"
      fi
      stop_api
      cat "$RUN_DIR_U/results-$s.txt" ;;
  esac
  RESULT[$s]="exit $rc, $(grep -Eo '[0-9]+ passed, [0-9]+ failed' "$RUN_DIR_U/results-$s.txt" | tail -1 || echo 'no summary')"
  [[ $rc -eq 0 ]] || overall=1
done

echo; echo "======== summary ($RUN_DIR) ========"
for s in "${suites[@]}"; do echo "$s: ${RESULT[$s]}"; done
exit $overall
