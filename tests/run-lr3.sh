#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"
results="$(pwd)/TestResults/lr3-$(date -u +%Y%m%dT%H%M%SZ)-$$"
mkdir -p "$results"
echo "Results: $results"

unit_status=0
dotnet test tests/EventPlatform.UnitTests/EventPlatform.UnitTests.csproj -m:1 \
    --settings tests/lr3.runsettings --collect "XPlat Code Coverage" \
    --logger "trx;LogFileName=unit.trx" --results-directory "$results" || unit_status=$?

coverage_status=0
python3 tests/check-lr3-coverage.py "$results" 2>&1 | tee "$results/coverage.txt" || coverage_status=$?

case "$(uname -m)" in
    arm64|aarch64) export EVENTPLATFORM_LR3_CONTAINER_PLATFORM=linux/arm64 ;;
    x86_64|amd64) export EVENTPLATFORM_LR3_CONTAINER_PLATFORM=linux/amd64 ;;
    *) echo "Unsupported container architecture: $(uname -m)" >&2; exit 1 ;;
esac
compose=(docker compose -p "eventplatform-lr3-$$" -f tests/docker-compose.lr3.yml)
api_port="${EVENTPLATFORM_LR3_API_PORT:-35220}"
frontend_port="${EVENTPLATFORM_LR3_FRONTEND_PORT:-33000}"
api_url="http://127.0.0.1:$api_port"
export EVENTPLATFORM_E2E_URL="http://127.0.0.1:$frontend_port"
export EVENTPLATFORM_E2E_SCREENSHOTS="$results/screenshots"

cleanup() {
    local status=$?
    local pid
    for pid in "${frontend_pid:-}" "${api_pid:-}"; do
        if [[ -n "$pid" ]]; then
            kill "$pid" 2>/dev/null || true
            wait "$pid" 2>/dev/null || true
        fi
    done
    if [[ "$status" -ne 0 ]]; then
        "${compose[@]}" logs --no-color > "$results/compose.log" 2>&1 || true
    fi
    "${compose[@]}" down --volumes --remove-orphans || true
}

docker info >/dev/null
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
if [[ ! -f frontend/node_modules/next/dist/bin/next ]]; then
    npm --prefix frontend ci 2>&1 | tee "$results/npm.log"
fi
python3 - "$api_port" "$frontend_port" <<'PY'
import socket
import sys

if sys.argv[1] == sys.argv[2]:
    sys.exit("API and frontend ports must differ.")
for port in sys.argv[1:]:
    with socket.socket() as probe:
        try:
            probe.bind(("127.0.0.1", int(port)))
        except (OSError, ValueError, OverflowError) as error:
            sys.exit(f"Cannot use local port {port}: {error}")
PY

"${compose[@]}" up -d --wait --wait-timeout 120 2>&1 | tee "$results/startup.log"
postgres_address=$("${compose[@]}" port postgres 5432)
redis_address=$("${compose[@]}" port redis 6379)

dotnet build src/EventPlatform.API/EventPlatform.API.csproj -m:1 2>&1 | tee "$results/api-build.log"
ASPNETCORE_ENVIRONMENT=Development \
ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=${postgres_address##*:};Database=eventplatform;Username=postgres;Password=postgres" \
ConnectionStrings__Redis="$redis_address" \
JwtSettings__Secret=local-eventplatform-lr3-test-secret-only \
JwtSettings__Issuer=EventPlatform \
JwtSettings__Audience=EventPlatform \
JwtSettings__ExpiresInMinutes=60 \
JwtSettings__RefreshTokenExpiresInDays=7 \
StripeSettings__SecretKey=sk_test_eventplatform_lr3 \
StripeSettings__WebhookSecret=whsec_eventplatform_lr3 \
EmailSettings__SmtpHost=127.0.0.1 \
EmailSettings__SmtpPort=1 \
EmailSettings__SenderName=EventPlatform \
EmailSettings__SenderEmail=lab@example.com \
GoogleSettings__ClientId='' \
    dotnet src/EventPlatform.API/bin/Debug/net10.0/EventPlatform.API.dll --urls "$api_url" \
    > "$results/api.log" 2>&1 &
api_pid=$!

NEXT_PUBLIC_API_URL="$api_url" NEXT_TELEMETRY_DISABLED=1 \
    node frontend/node_modules/next/dist/bin/next dev frontend --hostname 127.0.0.1 --port "$frontend_port" \
    > "$results/frontend.log" 2>&1 &
frontend_pid=$!

for url in "$api_url/api/events" "$EVENTPLATFORM_E2E_URL"; do
    deadline=$((SECONDS + 120))
    until curl --fail --silent --max-time 5 "$url" >/dev/null; do
        if ! kill -0 "$api_pid" "$frontend_pid" 2>/dev/null; then
            echo "API or frontend stopped. See $results/api.log and $results/frontend.log." >&2
            exit 1
        fi
        if (( SECONDS >= deadline )); then
            echo "Timed out waiting for $url" >&2
            exit 1
        fi
        sleep 2
    done
done

e2e_status=0
dotnet build tests/EventPlatform.PlaywrightTests/EventPlatform.PlaywrightTests.csproj -m:1 2>&1 | tee "$results/playwright-build.log"
pwsh tests/EventPlatform.PlaywrightTests/bin/Debug/net10.0/playwright.ps1 install chromium 2>&1 | tee "$results/playwright-install.log"
dotnet test tests/EventPlatform.PlaywrightTests/EventPlatform.PlaywrightTests.csproj --no-build -m:1 \
    --logger "trx;LogFileName=playwright.trx" --results-directory "$results" || e2e_status=$?

echo "Results: $results"
(( unit_status == 0 && coverage_status == 0 && e2e_status == 0 ))
