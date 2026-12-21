#!/usr/bin/env bash
# The README inside each candidate package must be the repository's README and name the real package ids.
# usage: check-readme.sh <package-dir> <version> <README.md>
set -euo pipefail
dir=$1; version=$2; readme=$3; status=0
for id in Zolab.EmailOtp Zolab.EmailOtp.EntityFramework; do
  package=$dir/$id.$version.nupkg
  packed=$(mktemp); unzip -p "$package" README.md > "$packed"
  cmp -s "$packed" "$readme" || { echo "$package: README.md differs from $readme" >&2; status=1; }
  # The ids that the install commands really use, e.g. "dotnet add package <id>".
  installs=$(grep -oE '(dotnet add( [^ ]+)? package|dotnet package add|Install-Package) +[^ ]+' "$packed" | awk '{print $NF}' | sort -u) || true
  for wanted in Zolab.EmailOtp Zolab.EmailOtp.EntityFramework; do
    grep -qxF "$wanted" <<< "$installs" || { echo "$package: README.md has no install command for $wanted" >&2; status=1; }
  done
  if wrong=$(grep -iE '^(EmailOtp|z0rimo\.EmailOtp)(\.|$)' <<< "$installs"); then
    echo "$package: README.md installs a package that is not ours:" $wrong >&2; status=1
  fi
  rm -f "$packed"
done
[[ $status == 0 ]] && echo "README.md in both packages matches $readme and uses the published ids"
exit $status
