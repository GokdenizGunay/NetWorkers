#!/bin/sh
# NetWorkers başlatıcı. Uygulama kendi .NET çalışma zamanıyla /usr/lib/networkers içinde gelir.
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="${XDG_CACHE_HOME:-$HOME/.cache}/networkers"
exec /usr/lib/networkers/NetWorkers.Pardus "$@"
