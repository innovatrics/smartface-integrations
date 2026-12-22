#!/usr/bin/env bash
# Run AEOS Dashboards locally against a real AEOS server, READ-ONLY by default.
#
# Usage:
#   ./run-local.sh [aeos-host-or-ip] [aeos-port]
#
#   ./run-local.sh 192.0.2.10          -> https://192.0.2.10:8443/aeosws?wsdl
#   ./run-local.sh localhost           -> through an SSH tunnel (-L 8443:<aeos-ip>:8443)
#   ./run-local.sh 192.0.2.10 9443     -> custom port
#   ./run-local.sh                     -> uses AEOS_WSDL from .env.local
#
# Credentials (AEOS_USER, AEOS_PASS) come from .env.local next to this script.
# That file is gitignored. See README.md, section "Run locally against a real AEOS".
#
# Safety defaults (override by exporting before running, only if you really mean it):
#   ALLOW_CHANGES=false            -> assign / release / unlock endpoints return 403
#   ANALYTICS_REPORTING=false      -> no snapshots sent to the external analytics host
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ENV_FILE="$SCRIPT_DIR/.env.local"

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//'
    exit 0
fi

if [[ ! -f "$ENV_FILE" ]]; then
    cat >&2 <<EOF
Missing $ENV_FILE. Create it with:

    AEOS_USER='<aeos-ws-user>'
    AEOS_PASS='<aeos-ws-password>'
    # optional, used when no host/IP argument is given:
    AEOS_WSDL='https://<aeos-host>:8443/aeosws?wsdl'

then: chmod 600 "$ENV_FILE"
EOF
    exit 1
fi

# shellcheck disable=SC1090
source "$ENV_FILE"

: "${AEOS_USER:?AEOS_USER is not set in $ENV_FILE}"
: "${AEOS_PASS:?AEOS_PASS is not set in $ENV_FILE}"

AEOS_HOST="${1:-}"
AEOS_PORT="${2:-8443}"

if [[ -n "$AEOS_HOST" ]]; then
    AEOS_WSDL="https://${AEOS_HOST}:${AEOS_PORT}/aeosws?wsdl"
elif [[ -z "${AEOS_WSDL:-}" ]]; then
    echo "No AEOS host/IP given and AEOS_WSDL is not set in $ENV_FILE." >&2
    echo "Usage: $0 <aeos-host-or-ip> [aeos-port]" >&2
    exit 1
fi

ALLOW_CHANGES="${ALLOW_CHANGES:-false}"
ANALYTICS_REPORTING="${ANALYTICS_REPORTING:-false}"

# Quick reachability check, so a blocked network does not look like an app error.
WSDL_HOSTPORT="$(echo "$AEOS_WSDL" | sed -E 's#^https?://([^/]+)/.*#\1#')"
CHECK_HOST="${WSDL_HOSTPORT%:*}"
CHECK_PORT="${WSDL_HOSTPORT##*:}"
[[ "$CHECK_PORT" == "$WSDL_HOSTPORT" ]] && CHECK_PORT=443
if ! nc -z -G 3 "$CHECK_HOST" "$CHECK_PORT" 2>/dev/null; then
    echo "WARNING: cannot reach $CHECK_HOST:$CHECK_PORT from this machine." >&2
    echo "         If AEOS is behind a jump host, open a tunnel first, e.g.:" >&2
    echo "         ssh -N -L 8443:<aeos-ip>:8443 <user>@<jump-host>   and run: $0 localhost" >&2
fi

echo "AEOS WSDL        : $AEOS_WSDL"
echo "AEOS user        : $AEOS_USER"
echo "AllowChanges     : $ALLOW_CHANGES"
echo "AnalyticsReport. : $ANALYTICS_REPORTING"
echo "Logs             : $SCRIPT_DIR/logs"
echo "Dashboards URL   : http://localhost/  (port 80 is hard-coded in Program.cs)"
echo

if [[ "$ALLOW_CHANGES" == "true" ]]; then
    echo "!!! ALLOW_CHANGES=true: assign / release / unlock WILL change the real AEOS. !!!" >&2
    read -r -p "Type YES to continue: " confirm
    [[ "$confirm" == "YES" ]] || { echo "Aborted."; exit 1; }
fi

# Find dotnet: PATH first, then the usual macOS install locations.
DOTNET="$(command -v dotnet || true)"
for candidate in "$HOME/.dotnet/dotnet" /usr/local/share/dotnet/dotnet; do
    [[ -n "$DOTNET" ]] && break
    [[ -x "$candidate" ]] && DOTNET="$candidate"
done
if [[ -z "$DOTNET" ]] || ! "$DOTNET" --list-sdks 2>/dev/null | grep -q '^8\.'; then
    cat >&2 <<EOF
.NET 8 SDK not found (${DOTNET:-no dotnet on PATH}). This project targets net8.0 and needs the SDK to build.
Install it, e.g. without sudo into ~/.dotnet:
    curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0
or the macOS installer from https://dotnet.microsoft.com/download/dotnet/8.0
EOF
    exit 1
fi

# Build steps (e.g. StrawberryShake GraphQL codegen in SmartFaceClients) call plain `dotnet`,
# so the SDK we found must also be on PATH, with DOTNET_ROOT pointing at it.
DOTNET_DIR="$(cd "$(dirname "$DOTNET")" && pwd -P)"
export DOTNET_ROOT="$DOTNET_DIR"
export PATH="$DOTNET_DIR:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

cd "$SCRIPT_DIR"

export AeosDashboards__Aeos__Server__Wsdl="$AEOS_WSDL"
export AeosDashboards__Aeos__Server__User="$AEOS_USER"
export AeosDashboards__Aeos__Server__Pass="$AEOS_PASS"
export AeosDashboards__AllowChanges="$ALLOW_CHANGES"
export AeosDashboards__AnalyticsReporting__Enabled="$ANALYTICS_REPORTING"
export Serilog__LogDirectory="$SCRIPT_DIR/logs"

exec "$DOTNET" run
