#!/bin/sh
# Entrypoint image server WorkPulse: siapkan folder data + tokens di
# bind-mount SEBELUM drop ke user workpulse. Daemon Docker membuat sumber
# bind-mount yang belum ada sebagai root:root, dan user workpulse tidak
# bisa menulis ke sana — tanpa script ini `docker compose up -d` pertama
# kali gagal menulis database/token. Script ini jalan sebagai root,
# membuat kedua folder (bila belum ada), menyerahkan kepemilikan titik
# mount-nya ke user workpulse (tanpa rekursif — hanya foldernya, bukan
# isi yang sudah ada), lalu menjalankan server sebagai user itu.
#
# Folder diambil dari env yang sama dengan aplikasi:
#   WORKPULSE_DATA_ROOT (default /data)
#   WORKPULSE_TOKENS_FILE (default /app/tokens/tokens.json)
#
# Catatan: `runuser` (util-linux) dipakai untuk drop privilege — tersedia
# di image runtime aspnet:10.0 (Debian). `exec` membuat dotnet menerima
# sinyal stop container langsung.
set -eu

DATA_ROOT="${WORKPULSE_DATA_ROOT:-/data}"
TOKENS_FILE="${WORKPULSE_TOKENS_FILE:-/app/tokens/tokens.json}"
TOKENS_DIR="$(dirname "$TOKENS_FILE")"

mkdir -p "$DATA_ROOT" "$TOKENS_DIR"
chown workpulse:workpulse "$DATA_ROOT" "$TOKENS_DIR"

exec runuser -u workpulse -- dotnet WorkPulse.Server.dll "$@"
