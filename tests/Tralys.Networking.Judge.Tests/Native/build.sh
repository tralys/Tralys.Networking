#!/usr/bin/env bash
# Builds ngtcp2 and dwnx with their shims into one library for these tests. Nothing of it ships.
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
root=$(cd "$here/../../.." && pwd)
out=$root/artifacts/judge

# name, version, version as a number, commit
fetch() {
  local source=$root/artifacts/$1
  if [ ! -d "$source" ]; then
    local coming=$source.new
    rm -rf "$coming"
    git init -q "$coming"
    git -C "$coming" fetch -q --depth 1 "https://github.com/ngtcp2/$1" "$4"
    git -C "$coming" -c advice.detachedHead=false checkout -q FETCH_HEAD
    mv "$coming" "$source"
  fi
  [ "$(git -C "$source" rev-parse HEAD)" = "$4" ] || { echo "$source is not at $4" >&2; exit 1; }
  [ -z "$(git -C "$source" status --porcelain)" ] || { echo "$source has local edits" >&2; exit 1; }
  mkdir -p "$out/include/$1"
  sed -e "s/@PACKAGE_VERSION@/$2/" -e "s/@PACKAGE_VERSION_NUM@/$3/" \
    "$source/lib/includes/$1/version.h.in" > "$out/include/$1/version.h"
}

fetch ngtcp2 1.27.0 0x011b00 7e02290f4b90f7986eb7ff298e90e0cd30e10403
fetch dwnx 0.0.0 0x000000 a1424a6a3d9d90dcba8b319e117b5b717fd05335

compile() {
  gcc -std=c11 -O2 -g -fPIC -shared -Wall -Wextra -Wno-unused-parameter \
    -DHAVE_ARPA_INET_H -DHAVE_NETINET_IN_H -DHAVE_ENDIAN_H -I"$out/include" "$@"
}

for judge in "ngtcp2 judge" "dwnx qmux"; do
  read -r library shim <<< "$judge"
  source=$root/artifacts/$library
  compile -I"$source/lib" -I"$source/lib/includes" "$source"/lib/*.c "$here/$shim.c" -o "$out/lib$shim.so.new"
  mv "$out/lib$shim.so.new" "$out/lib$shim.so"
  echo "$out/lib$shim.so"
done
