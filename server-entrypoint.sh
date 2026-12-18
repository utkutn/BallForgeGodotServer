#!/bin/sh
set -eu

key_file=/run/ballforge-secrets/server-key
attempt=0
while [ ! -s "$key_file" ]; do
    attempt=$((attempt + 1))
    if [ "$attempt" -ge 300 ]; then
        echo "[SERVER] Required game server credential was not delivered; exiting." >&2
        exit 1
    fi
    sleep 0.1
done

if ! grep -Eq '^[A-Za-z0-9_-]{43}$' "$key_file"; then
    echo "[SERVER] Game server credential is malformed; exiting." >&2
    exit 1
fi

exec /usr/local/bin/godot_mono/Godot_v4.7.2-stable_mono_linux.x86_64 "$@"
