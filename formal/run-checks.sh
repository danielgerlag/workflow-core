#!/usr/bin/env bash
# Runs the TLC checks listed in checks.txt for one suite (fast or slow).
#
#   TLA2TOOLS=/path/to/tla2tools.jar ./run-checks.sh fast
#   TLA2TOOLS=/path/to/tla2tools.jar ./run-checks.sh slow [config-name-filter]
#   ./run-checks.sh --list <suite>     print the suite's config names as a JSON array
#
# Optional environment: WORKERS (default: auto), HEAP (default: 6g).
# Exit status is non-zero if any check does not match its expectation.
set -uo pipefail

if [[ "${1:-}" == "--list" ]]; then
  suite=${2:?usage: run-checks.sh --list <fast|slow>}
  awk -F'|' -v s="$suite" '$1 == s { printf "%s\"%s\"", (n++ ? "," : "["), $4 } END { print "]" }' \
    "$(dirname "$0")/checks.txt"
  exit 0
fi

suite=${1:?usage: run-checks.sh <fast|slow> [config-name-filter]}
filter=${2:-}
jar=${TLA2TOOLS:?set TLA2TOOLS to the path of tla2tools.jar}
root=$(cd "$(dirname "$0")" && pwd)
metadir=$(mktemp -d)
trap 'rm -rf "$metadir"' EXIT

failed=0
total=0
summary=()

while IFS='|' read -r s dir spec cfg expect extra; do
  [[ -z "${s// }" || "$s" == \#* ]] && continue
  [[ "$s" != "$suite" ]] && continue
  [[ -n "$filter" && "$cfg" != *"$filter"* ]] && continue
  total=$((total + 1))
  out="$metadir/$dir-$cfg.out"
  start=$SECONDS
  # shellcheck disable=SC2086
  (cd "$root/$dir" && java -XX:+UseParallelGC "-Xmx${HEAP:-6g}" -cp "$jar" tlc2.TLC \
      -workers "${WORKERS:-auto}" -nowarning -metadir "$metadir/$dir-$cfg" \
      -config "$cfg" $extra "$spec") >"$out" 2>&1
  code=$?
  secs=$((SECONDS - start))

  ok=1
  why=""
  if [[ "$expect" == pass ]]; then
    if [[ $code -ne 0 ]]; then
      ok=0; why="expected no error, TLC exited with $code"
    elif grep -q '^Error:' "$out"; then
      # With -continue TLC reports violations but still exits 0.
      ok=0; why="expected no error, but TLC reported one"
    fi
  elif [[ "$expect" == violation:* ]]; then
    # Without -continue TLC stops at the first violation (exit 12 or 13). With
    # -continue it reports every violation and exits 0, so the output decides.
    if [[ $code -ne 0 && $code -ne 12 && $code -ne 13 ]]; then
      ok=0; why="expected a property violation, TLC exited with $code"
    else
      IFS=',' read -ra props <<<"${expect#violation:}"
      for p in "${props[@]}"; do
        if grep -q "Invariant $p is violated" "$out"; then
          continue
        elif grep -Eq "^PROPERTY.*\\b$p\\b" "$root/$dir/$cfg" && grep -q "Temporal properties were violated" "$out"; then
          continue
        fi
        ok=0; why="expected $p to be violated, but TLC did not report it"
      done
    fi
  else
    ok=0; why="unknown expectation '$expect' in checks.txt"
  fi

  if [[ $ok -eq 1 ]]; then
    summary+=("ok    ${secs}s  $dir/$cfg ($expect)")
  else
    failed=$((failed + 1))
    summary+=("FAIL  ${secs}s  $dir/$cfg: $why")
    echo "::group::TLC output for $dir/$cfg"
    cat "$out"
    echo "::endgroup::"
    echo "::error title=TLC check failed::$dir/$cfg: $why"
  fi
done <"$root/checks.txt"

echo
echo "TLC results for suite '$suite':"
printf '  %s\n' "${summary[@]}"

if [[ $total -eq 0 ]]; then
  echo "No checks matched suite '$suite' and filter '$filter'." >&2
  exit 2
fi
[[ $failed -eq 0 ]]
