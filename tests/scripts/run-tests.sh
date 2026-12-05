#!/usr/bin/env bash
# Runs the automated tests against the disposable environment created by "test-env.sh setup".
#   run-tests.sh                      all: safety, 8a, 8b, 8c, 8e, 9a, harness, auth-harness, login-harness, storage-harness, storage-config-harness,
#                                     s3-config-harness, s3-contract-harness (the last two need no S3 service), upload-validation-harness, subscription-strategy-harness
#   run-tests.sh 8b harness           only the named ones
#   run-tests.sh registration-harness  Step 10B: local registration atomicity (fresh database); not part of "all"
#   run-tests.sh photo-delete-harness  owner photo deletion and the shared delete rules (fresh database); not part of "all"
#   run-tests.sh session-harness       the browser session cookie: login, logout, CSRF, session validation (fresh database); not part of "all"
#   run-tests.sh s3-harness s3-api-harness
#                                     Step 9B.4: need the disposable S3 test service (s3-env.sh setup); never part of "all"
# Every API suite gets a fresh database (migrations + tests/fixtures/seed.sql), its own uploads folder
# and its own test API process. Results are written to tests/output/<run>/results-<suite>.txt.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

declare -A SUITE_FILE=([8a]=admin.test.mjs [8b]=activity.test.mjs [8c]=statistics.test.mjs [8e]=integration.test.mjs [9a]=auth-infrastructure.test.mjs)
OTHER_SUITES=" safety harness auth-harness login-harness storage-harness storage-config-harness s3-config-harness s3-contract-harness s3-harness s3-api-harness upload-validation-harness subscription-strategy-harness registration-harness photo-delete-harness session-harness "
suites=("$@"); [[ ${#suites[@]} -gt 0 ]] || suites=(safety 8a 8b 8c 8e 9a harness auth-harness login-harness storage-harness storage-config-harness s3-config-harness s3-contract-harness upload-validation-harness subscription-strategy-harness)
for s in "${suites[@]}"; do [[ "$OTHER_SUITES" == *" $s "* || -n "${SUITE_FILE[$s]:-}" ]] || die "unknown suite $s"; done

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
    login-harness)
      # ExternalLoginService against a fresh disposable database (same preparation and guard as "harness").
      prepare "$key"
      HARNESS_FILE=external-login-tests.cs run_harness "$UPLOADS_U" > "$RUN_DIR_U/results-login-harness.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-login-harness.txt" ;;
    registration-harness)
      # Step 10B: local registration is atomic (fresh disposable database; test-only failure injection). Not in "all".
      prepare "$key"
      HARNESS_FILE=registration-tests.cs run_harness "$UPLOADS_U" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-$s.txt" ;;
    session-harness)
      # The browser session cookie with the real controllers and Identity (fresh disposable database). Not in "all".
      prepare "$key"
      HARNESS_FILE=session-cookie-tests.cs run_harness "$UPLOADS_U" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-$s.txt" ;;
    photo-delete-harness)
      # Owner deletion (DELETE /api/photos/{id}) and the admin delete, local storage and S3 with an in-memory fake
      # client (no MinIO), against a fresh disposable database. Not in "all".
      prepare "$key"
      HARNESS_FILE=photo-delete-tests.cs run_harness "$UPLOADS_U" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-$s.txt" ;;
    storage-harness)
      # Step 9B.2: the local storage contract and upload failure cleanup, against a fresh disposable database.
      prepare "$key"
      HARNESS_FILE=storage-tests.cs run_harness "$UPLOADS_U" > "$RUN_DIR_U/results-storage-harness.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-storage-harness.txt" ;;
    storage-config-harness)
      # Step 9B.3: Storage:Provider and the Factory Method. No database; only its own new folder in this run.
      SUITE_DIR_U=$(inside_output "$RUN_DIR_U/suite-$key"); mkdir -- "$SUITE_DIR_U" "$SUITE_DIR_U/work"
      run_storage_config_harness "$SUITE_DIR_U/work" > "$RUN_DIR_U/results-storage-config-harness.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-storage-config-harness.txt" ;;
    s3-config-harness|s3-contract-harness)
      # Step 9B.4: no database and no S3 service. s3-config-harness also starts tests/output/api-build with S3 settings
      # against listeners it owns on 127.0.0.1; s3-contract-harness uses an in-memory fake S3 client.
      SUITE_DIR_U=$(inside_output "$RUN_DIR_U/suite-$key"); mkdir -- "$SUITE_DIR_U" "$SUITE_DIR_U/work"
      if [[ "$s" == s3-config-harness ]]; then run_s3_offline s3-config-tests.cs "$SUITE_DIR_U/work" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      else run_s3_offline s3-storage-tests.cs "$SUITE_DIR_U/work" --contract-only > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?; fi
      cat "$RUN_DIR_U/results-$s.txt" ;;
    s3-harness)
      # Step 9B.4: the storage contract against the disposable S3 test service (identity checked first).
      verify_s3
      SUITE_DIR_U=$(inside_output "$RUN_DIR_U/suite-$key"); mkdir -- "$SUITE_DIR_U" "$SUITE_DIR_U/work"
      run_s3_tool s3-storage-tests.cs "$SUITE_DIR_U/work" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-$s.txt" ;;
    s3-api-harness)
      # Step 9B.4: the real application with S3, a fresh disposable database and the disposable S3 test service.
      verify_s3
      prepare "$key"
      mkdir -- "$SUITE_DIR_U/work"
      run_s3_api_harness "$SUITE_DIR_U/work" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-$s.txt" ;;
    auth-harness)
      # In-process only: no database, no files, no network (see harness/auth-infrastructure-tests.cs).
      run_auth_harness > "$RUN_DIR_U/results-auth-harness.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-auth-harness.txt" ;;
    upload-validation-harness)
      # Step 9C.3, offline: no database (connections are refused), no storage, no files (see harness/upload-validation-tests.cs).
      ( cd -- "$REPO_U/tests/harness" && POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real dotnet run --file upload-validation-tests.cs ) > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-$s.txt" ;;
    subscription-strategy-harness)
      # Step 10A.2, offline: the package strategies only; no database, no files (see harness/subscription-strategy-tests.cs).
      ( cd -- "$REPO_U/tests/harness" && POSTGRES_DB=guard_not_real POSTGRES_USER=guard_not_real POSTGRES_PASSWORD=guard_not_real dotnet run --file subscription-strategy-tests.cs ) > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      cat "$RUN_DIR_U/results-$s.txt" ;;
    *)
      prepare "$key"
      start_api "$UPLOADS_U" "$SUITE_DIR_U/api.log"
      if node_suite "$key" check-api-target.mjs; then
        node_suite "$key" "${SUITE_FILE[$s]}" > "$RUN_DIR_U/results-$s.txt" 2>&1 || rc=$?
      else
        rc=2; echo "API target check failed; suite not run" > "$RUN_DIR_U/results-$s.txt"
      fi
      stop_api
      # Step 9B.2: every temporary upload file must have been deleted again (after success, failure and cancellation).
      if [[ -n "$(ls -A -- "$UPLOAD_TEMP_U")" ]]; then
        echo "FAIL  temporary upload files were left in $(win "$UPLOAD_TEMP_U")" >> "$RUN_DIR_U/results-$s.txt"; rc=1
      fi
      # Step 9B.3: the test API must have logged that it uses local storage.
      if ! grep -q "Photo storage provider: Local" -- "$SUITE_DIR_U/api.log"; then
        echo "FAIL  the test API did not log 'Photo storage provider: Local'" >> "$RUN_DIR_U/results-$s.txt"; rc=1
      fi
      cat "$RUN_DIR_U/results-$s.txt" ;;
  esac
  RESULT[$s]="exit $rc, $(grep -Eo '[0-9]+ passed, [0-9]+ failed' "$RUN_DIR_U/results-$s.txt" | tail -1 || echo 'no summary')"
  [[ $rc -eq 0 ]] || overall=1
done

echo; echo "======== summary ($RUN_DIR) ========"
for s in "${suites[@]}"; do echo "$s: ${RESULT[$s]}"; done
exit $overall
