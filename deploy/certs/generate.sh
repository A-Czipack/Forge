#!/bin/sh
# Creates, in the given directory, a local CA and a TLS server certificate for the
# Control Plane, valid for the names used in docker-compose (forge-api) and from the
# host (localhost, 127.0.0.1). Local development only. The CA private key is never
# written to the output directory and is deleted afterwards, so the CA cannot sign
# anything else. To renew, remove the forge-certs volume.
set -eu

out="${1:?usage: generate.sh <output-dir>}"
# Non-root user of the mcr.microsoft.com/dotnet/aspnet images ($APP_UID).
api_uid=1654

if [ -f "$out/ca.crt" ] && [ -f "$out/forge-api.crt" ] && [ -f "$out/forge-api.key" ]; then
    echo "TLS certificates already present in $out"
    exit 0
fi

work="$(mktemp -d)"
cd "$work"

openssl req -x509 -new -nodes -newkey rsa:3072 -sha256 -days 825 \
    -keyout ca.key -out ca.crt \
    -subj "/CN=Forge local development CA" \
    -addext "basicConstraints=critical,CA:TRUE" \
    -addext "keyUsage=critical,keyCertSign,cRLSign"

openssl req -new -nodes -newkey rsa:2048 -sha256 \
    -keyout forge-api.key -out forge-api.csr \
    -subj "/CN=forge-api"

cat > forge-api.ext <<EXT
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=DNS:forge-api,DNS:localhost,IP:127.0.0.1
EXT

openssl x509 -req -sha256 -days 397 \
    -in forge-api.csr -CA ca.crt -CAkey ca.key -CAcreateserial \
    -extfile forge-api.ext -out forge-api.crt

mkdir -p "$out"
install -m 0444 ca.crt "$out/ca.crt"
install -m 0444 forge-api.crt "$out/forge-api.crt"
install -m 0400 -o "$api_uid" -g "$api_uid" forge-api.key "$out/forge-api.key"

# Remove the working files, CA private key included.
rm -f ca.key ca.srl ca.crt forge-api.key forge-api.csr forge-api.ext forge-api.crt
cd /
rmdir "$work"

echo "TLS certificates created in $out (CA: Forge local development CA)"
