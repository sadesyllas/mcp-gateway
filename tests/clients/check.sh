#!/bin/bash
# Exercise real Linux clients with the synthetic workload and an independent MCP peer.
set -euo pipefail
cd "$(dirname "$0")/../.."

case "$(docker version --format '{{.Server.Arch}}')" in
    arm64) cpu=arm64; vendor=aarch64 ;;
    amd64) cpu=x64; vendor=x86_64 ;;
    *) echo "Use an arm64 or amd64 Linux Docker engine." >&2; exit 1 ;;
esac
image=mcr.microsoft.com/dotnet/sdk:11.0.101
container=$(docker run --rm --detach --network bridge --add-host east.example.org:127.0.0.1 \
    --tmpfs /tmp:exec,size=1800m --tmpfs /source:exec,size=1300m \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 "$image" sleep 900)
packages=$(mktemp -d)
trap 'docker stop --timeout 1 "$container" >/dev/null; rm -rf "$packages"' EXIT

# Copy tracked inputs only. No Docker socket, host client settings or tenant mounts.
git archive HEAD -- src tests/MCPGateway.Portal.Host.Tests tests/clients config scripts/invalidate-restored-state.sql \
    Directory.Build.props Directory.Packages.props global.json MCPGateway.slnx |
    docker exec -i "$container" tar -xf - -C /source
docker exec -w /source "$container" bash -ec '
    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends python3-venv openssl
    python3 -m venv /tmp/py
    /tmp/py/bin/pip install -q mcp==2.3.0
    openssl req -x509 -newkey rsa:2048 -nodes -days 1 -addext "subjectAltName=DNS:east.example.org" \
        -addext "basicConstraints=critical,CA:FALSE" -subj "/CN=east.example.org" \
        -keyout /tmp/local.key -out /tmp/local.crt 2>/dev/null
    openssl pkcs12 -export -in /tmp/local.crt -inkey /tmp/local.key -out /tmp/local.pfx -passout pass:
    cp tests/clients/EntraTests.Workload.cs tests/MCPGateway.Portal.Host.Tests/
    dotnet restore MCPGateway.slnx
    dotnet build MCPGateway.slnx --configuration Release --no-restore
'
# Use pinned platform binaries without postinstall scripts. npm verifies the package integrity.
install_client() {
    local package=$1 path=$2 binary=$3 archive
    archive=$(npm pack --ignore-scripts --silent --pack-destination "$packages" "$package")
    tar -xzOf "$packages/$archive" "$path" |
        docker exec -i "$container" sh -ec 'cat > "$1" && chmod 700 "$1"' client "$binary"
}
install_client "@anthropic-ai/claude-code-linux-$cpu@2.1.332" package/claude /tmp/claude
install_client "@openai/codex@0.172.0-linux-$cpu" "package/vendor/$vendor-unknown-linux-musl/bin/codex" /tmp/codex

# Disconnect before starting any client. Only the local TLS listener is reachable.
docker network disconnect bridge "$container"
docker exec -w /source "$container" timeout 100 dotnet test --solution MCPGateway.slnx \
    --configuration Release --no-build --filter-method '*.IsolatedWorkloadClients' --minimum-expected-tests 1
