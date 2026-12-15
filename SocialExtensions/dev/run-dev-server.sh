#!/usr/bin/env bash
# Local test server for Social Extensions. DEV MODE: CVR verification is skipped, so it only
# listens on 127.0.0.1 and refuses to start with a non-local URL. Never expose it to other machines.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
export ASPNETCORE_URLS=http://127.0.0.1:5080
export ASPNETCORE_ENVIRONMENT=Development
export SX__PublicBaseUrl=http://127.0.0.1:5080
export SX__DataDir="$here/data"
export SX__DevSkipCvrVerification=true
export SX__AdminPassword="$(cat "$here/admin-password.txt")"
exec dotnet run --project "$here/../Server" -c Release --no-launch-profile
