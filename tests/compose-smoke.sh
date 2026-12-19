#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

# Isolate this run from a developer's Compose stack and choose a free host port.
export MCPKOSKINO_PORT=0
MCPKOSKINO_POSTGRES_PASSWORD=$(docker run --rm postgres:18-alpine cat /proc/sys/kernel/random/uuid)
export MCPKOSKINO_POSTGRES_PASSWORD
MCPKOSKINO_SEARCH_TOKEN="Bearer seeded-$(docker run --rm postgres:18-alpine cat /proc/sys/kernel/random/uuid)"
export MCPKOSKINO_SEARCH_TOKEN

smoke_compose() {
    docker compose -p "mcpkoskino-smoke-$$" -f compose.yaml -f tests/compose.smoke.yaml "$@"
}

trap 'smoke_compose down --volumes --rmi local' EXIT
smoke_compose up --build --wait --wait-timeout 90
portal=$(smoke_compose ps -q portal)
test "$(docker exec "$portal" id -u)" = 1000980001
docker exec "$portal" dotnet MCPKoskino.Portal.Host.dll --validate
test "$(docker exec "$portal" wget -qO- --header='Authorization: Bearer seeded-header' \
    --header='Cookie: session=seeded-cookie' 'http://127.0.0.1:8080/health/live?code=seeded-code')" = 'MCPKoskino live'
test "$(docker exec "$portal" wget -qO- http://127.0.0.1:8080/health/ready)" = 'MCPKoskino ready'
smoke_compose stop -t 15 portal
test "$(docker inspect --format '{{.State.ExitCode}}' "$portal")" = 0
logs=$(docker logs "$portal" 2>&1)
case "$logs" in
    *seeded-*) echo "A request marker appeared in portal logs" >&2; exit 1 ;;
esac
echo "Compose health, arbitrary UID, shutdown and log checks passed."
