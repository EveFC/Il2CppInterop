#!/usr/bin/env bash
set -euo pipefail

# The minimal Ubuntu job containers omit ICU. Hosted runners usually have it.
if ldconfig -p | grep -F 'libicuuc.so.' >/dev/null; then
    exit 0
fi

apt=(apt-get)
if (( EUID != 0 )); then
    apt=(sudo apt-get)
fi

# libicu-dev depends on the matching versioned runtime for this Ubuntu release.
"${apt[@]}" update
"${apt[@]}" install -y --no-install-recommends libicu-dev
