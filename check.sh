#!/usr/bin/env bash
# The only test entry point. It runs only what changed since the last passing run:
#   build       when anything under src/ changed
#   translate   a sample, when src/ or that sample changed (diffs against samples/<name>/expected/)
#   model check a sample, when its emitted TLA+, its expectation or the TLC jar changed
# Options: --all (ignore stamps), --accept (write new golden .tla files), or sample names to limit the run.
set -euo pipefail
cd "$(dirname "$0")"

ALL=0; ACCEPT=0; ONLY=()
for a in "$@"; do
  case "$a" in
    --all) ALL=1 ;;
    --accept) ACCEPT=1 ;;
    -h|--help) sed -n '2,6p' "$0"; exit 0 ;;
    *) ONLY+=("$a") ;;
  esac
done

CACHE=.check-cache
mkdir -p "$CACHE/stamps" "$CACHE/out"
JAR=tools/tla2tools.jar
DLL=src/TlaCs/bin/Release/net10.0/tla-cs.dll

hash_files() { # hash the contents and names of the given files/dirs
  find "$@" -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.tla' -o -name '*.cfg' -o -name '*.json' -o -name '*.txt' -o -name 'args' -o -name 'class' \) \
    -not -path '*/bin/*' -not -path '*/obj/*' -not -path '*/.tla/*' -print0 2>/dev/null | sort -z | xargs -0 sha256sum | sha256sum | cut -c1-16
}
lf() { tr -d '\r' < "$1"; } # a Windows checkout can give these files CRLF line endings
stamp_ok() { [[ $ALL -eq 0 && -f "$CACHE/stamps/$1" && "$(cat "$CACHE/stamps/$1")" == "$2" ]]; }
stamp_set() { echo "$2" > "$CACHE/stamps/$1"; }

ran=0; skipped=0; failed=0

# ---- build
SRC_HASH=$(hash_files src)
if stamp_ok build "$SRC_HASH" && [[ -f $DLL ]]; then
  skipped=$((skipped+1))
else
  echo "build: src changed, building"
  # A full build every time: incremental builds can miss edits on a synced folder, and a failed
  # build must not leave the old dll behind to be tested.
  rm -f src/TlaCs/bin/Release/net10.0/tla-cs.dll
  dotnet build src/TlaCs -c Release --no-incremental -nologo -v q 2>&1 | grep -E 'error|warning' | sort -u || true
  [[ -f $DLL ]] || { echo "build failed"; exit 1; }
  stamp_set build "$SRC_HASH"; ran=$((ran+1))
fi
JAR_HASH=$( [[ -f $JAR ]] && sha256sum "$JAR" | cut -c1-16 || echo none )

for dir in samples/*/; do
  name=$(basename "$dir")
  if [[ ${#ONLY[@]} -gt 0 && ! " ${ONLY[*]} " =~ " $name " ]]; then continue; fi
  model=$(ls "$dir"*.Model.cs 2>/dev/null | head -1 || true)
  # A real-class sample: plain C# plus a file named class holding the class name and any options.
  cls=()
  if [[ -z "$model" && -f "$dir/class" ]]; then
    model=$(ls "$dir"*.cs | head -1)
    read -r -a cls < <(lf "$dir/class")
    cls=(--class "${cls[@]}")
  fi
  [[ -n "$model" ]] || continue
  out="$CACHE/out/$name"
  extra=$( [[ -f "$dir/args" ]] && lf "$dir/args" || true )

  # ---- translate (golden files)
  emit_key="$SRC_HASH-$(hash_files "$dir")"
  if stamp_ok "$name.emit" "$emit_key"; then
    skipped=$((skipped+1))
  else
    ran=$((ran+1))
    rm -rf "$out"; mkdir -p "$out"
    if ! dotnet "$DLL" translate "$model" "${cls[@]}" --out "$out" > "$out/translate.log" 2>&1; then
      if [[ -f "$dir/expect.txt" ]] && grep -q '^exit 150' "$dir/expect.txt"; then
        if missing=$(lf "$dir/expect.txt" | grep -v '^exit ' | while IFS= read -r line; do grep -qF -- "$line" "$out/translate.log" || echo "$line"; done) && [[ -z "$missing" ]]; then
          echo "ok    $name: translation error as expected"; stamp_set "$name.emit" "$emit_key"; stamp_set "$name.check" "expected-error"; continue
        fi
      fi
      echo "FAIL  $name: translation failed"; cat "$out/translate.log"; failed=$((failed+1)); continue
    fi
    mkdir -p "$dir/expected"
    golden="$dir/expected/$(basename "$(ls "$out"/*.tla)")"
    if [[ $ACCEPT -eq 1 || ! -f "$golden" ]]; then
      cp "$out"/*.tla "$golden"; echo "wrote $golden"
    elif ! diff -u --strip-trailing-cr "$golden" "$out"/*.tla > "$out/diff.log"; then
      echo "FAIL  $name: emitted TLA+ differs from $golden (./check.sh --accept $name to take it)"; cat "$out/diff.log"; failed=$((failed+1)); continue
    fi
    emit_key="$SRC_HASH-$(hash_files "$dir")"   # the golden may have just been written
    stamp_set "$name.emit" "$emit_key"
  fi
  [[ "$(cat "$CACHE/stamps/$name.check" 2>/dev/null)" == "expected-error" ]] && stamp_ok "$name.emit" "$emit_key" && continue

  # ---- model check
  check_key="$(hash_files "$out" "$dir/expect.txt")-$JAR_HASH-$(echo "$extra" | sha256sum | cut -c1-8)"
  if stamp_ok "$name.check" "$check_key"; then
    skipped=$((skipped+1)); continue
  fi
  ran=$((ran+1))
  tla=$(ls "$out"/*.tla | head -1)
  set +e
  # shellcheck disable=SC2086
  dotnet "$DLL" run "$tla" --jar "$JAR" $extra > "$out/check.log" 2>&1
  code=$?
  set -e
  want_exit=$(lf "$dir/expect.txt" | grep '^exit ' | cut -d' ' -f2)
  ok=1
  [[ "$code" == "$want_exit" ]] || { echo "FAIL  $name: exit $code, expected $want_exit"; ok=0; }
  while IFS= read -r line; do
    [[ "$line" == exit* || -z "$line" ]] && continue
    grep -qF -- "$line" "$out/check.log" || { echo "FAIL  $name: missing \"$line\""; ok=0; }
  done < <(lf "$dir/expect.txt")
  if [[ $ok -eq 1 ]]; then echo "ok    $name: $(grep -m1 -E 'is broken|All checks passed|failed after|^Exception' "$out/check.log")"; stamp_set "$name.check" "$check_key"
  else cat "$out/check.log"; failed=$((failed+1)); fi
done

echo "---- $ran ran, $skipped skipped (unchanged), $failed failed"
[[ $failed -eq 0 ]]
