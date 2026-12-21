#!/usr/bin/env bash
# Push the tested files, unchanged, to nuget.org.
# usage: push.sh <package-dir> <version> <sha256-of-SHA256SUMS> [--dry-run]
set -euo pipefail
cd "$1"; version=$2; manifest=$3; mode=${4:-}
echo "$manifest  SHA256SUMS" | sha256sum --check --strict
sha256sum --check --strict SHA256SUMS
expected=$(printf '%s\n' Zolab.EmailOtp{,.EntityFramework}."$version".{nupkg,snupkg} | sort)
[[ $(ls ./*nupkg | sed 's|^\./||' | sort) == "$expected" ]] || { echo "unexpected package files" >&2; exit 1; }
[[ $(awk '{print $2}' SHA256SUMS | tr -d '*' | sort) == "$expected" ]] || { echo "SHA256SUMS does not cover the packages" >&2; exit 1; }
# Core first: the EF package depends on it.
for id in Zolab.EmailOtp Zolab.EmailOtp.EntityFramework; do
  file=$id.$version.nupkg; lower=${id,,}; tmp=$(mktemp)
  code=$(curl -sS -o "$tmp" -w '%{http_code}' "https://api.nuget.org/v3-flatcontainer/$lower/${version,,}/$lower.${version,,}.nupkg")
  case $code in
    404) if [[ $mode == --dry-run ]]; then echo "DRY RUN: would push $file and its snupkg"
         else dotnet nuget push "$file" --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json; fi ;;
    200) # A retry after a partial push. nuget.org adds a signature, so compare everything else.
         python3 -I - "$file" "$tmp" <<'PY' || { echo "$file: this version is already published with different content" >&2; exit 1; }
import sys, zipfile
a, b = ({i.filename: z.read(i) for i in z.infolist() if i.filename != ".signature.p7s"} for z in map(zipfile.ZipFile, sys.argv[1:]))
sys.exit(a != b)
PY
         echo "$file is already published with the same content; skipped" ;;
    *) echo "nuget.org returned $code for $file" >&2; exit 1 ;;
  esac
done
