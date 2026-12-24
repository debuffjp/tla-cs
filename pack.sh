#!/usr/bin/env bash
# Packs TlaCs.Annotations and TlaCs.Tool into ./local-feed and smoke-tests the installed tool on one sample.
# Nothing is published anywhere.
set -euo pipefail
cd "$(dirname "$0")"
rm -rf local-feed && mkdir -p local-feed
dotnet pack src/TlaCs.Annotations -c Release -o local-feed -nologo -v q
dotnet pack src/TlaCs -c Release -o local-feed -nologo -v q
ls local-feed
TOOLS=$(mktemp -d); mkdir "$TOOLS/home"
dotnet tool install TlaCs.Tool --tool-path "$TOOLS" --add-source ./local-feed --version "$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Directory.Build.props)" > /dev/null
cp samples/GameShop/Shop.Model.cs "$TOOLS/"
cd "$TOOLS"
set +e
# No --jar and an empty home folder, so this also checks that the tool can still download the jar it pins.
HOME="$TOOLS/home" PATH="$TOOLS:$PATH" dotnet tla check Shop.Model.cs > smoke.log 2>&1
code=$?
set -e
cat smoke.log
[[ $code -eq 12 ]] && grep -q "Invariant NeverNegative is broken" smoke.log && echo "smoke test: ok (installed tool found the double-spend)" || { echo "smoke test failed (exit $code)"; exit 1; }
rm -rf "$TOOLS"
