#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

# Isolate this run from a developer's Compose stack and choose a free host port.
export MCPGATEWAY_PORT=0
MCPGATEWAY_POSTGRES_PASSWORD=$(docker run --rm postgres:18-alpine cat /proc/sys/kernel/random/uuid)
export MCPGATEWAY_POSTGRES_PASSWORD
MCPGATEWAY_SEARCH_TOKEN="Bearer seeded-$(docker run --rm postgres:18-alpine cat /proc/sys/kernel/random/uuid)"
export MCPGATEWAY_SEARCH_TOKEN

export COMPOSE_PROJECT_NAME="mcpgateway-smoke-$$"
smoke_compose() {
    scripts/compose.py -f compose.yaml -f tests/compose.smoke.yaml "$@"
}

trap 'smoke_compose down --volumes --rmi local' EXIT
smoke_compose up --build --wait --wait-timeout 90
# A second startup through the old variables must keep the database.
database=$(smoke_compose ps -q postgres)
export MCPKOSKINO_PORT="$MCPGATEWAY_PORT"
export MCPKOSKINO_SEARCH_TOKEN="$MCPGATEWAY_SEARCH_TOKEN"
export MCPKOSKINO_POSTGRES_PASSWORD="$MCPGATEWAY_POSTGRES_PASSWORD"
if MCPGATEWAY_SEARCH_TOKEN=seeded-conflict smoke_compose config -q 2>/dev/null; then exit 1; fi
unset MCPGATEWAY_PORT MCPGATEWAY_SEARCH_TOKEN MCPGATEWAY_POSTGRES_PASSWORD
smoke_compose up --wait --wait-timeout 90
test "$(smoke_compose ps -q postgres)" = "$database"
portal=$(smoke_compose ps -q portal)
test "$(docker exec "$portal" id -u)" = 1000980001
smoke_compose exec -T portal dotnet MCPGateway.Portal.Host.dll --validate
test "$(docker exec "$portal" wget -qO- --header='Authorization: Bearer seeded-header' \
    --header='Cookie: session=seeded-cookie' 'http://127.0.0.1:8080/health/live?code=seeded-code')" = 'MCPGateway live'
test "$(docker exec "$portal" wget -qO- http://127.0.0.1:8080/health/ready)" = 'MCPGateway ready'
smoke_compose stop -t 15 portal
test "$(docker inspect --format '{{.State.ExitCode}}' "$portal")" = 0
logs=$(docker logs "$portal" 2>&1)
case "$logs" in
    *seeded-*) echo "A request marker appeared in portal logs" >&2; exit 1 ;;
esac
echo "Compose health, arbitrary UID, shutdown and log checks passed."
