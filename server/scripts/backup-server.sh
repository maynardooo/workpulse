#!/bin/sh
# Backup server WorkPulse (Fase 4.3).
# Menyalin ./data (JSONL per client + SQLite read-model + updates/) dan
# ./tokens/tokens.json ke direktori backup bertanda waktu di folder server.
#
# Pemakaian: backup-server.sh [nama-direktori]
#   tanpa argumen: backup-YYYY-MM-DD-HHMM (waktu lokal host)
#   dengan argumen: nama itu dipakai apa adanya (mis. backup-manual-<sha>)
# Dijalankan terjadwal (cron harian) dan manual sebelum
# deploy apa pun. Script TIDAK pernah mencetak isi tokens.json — hanya
# nama file + ukuran. Keluar bukan-nol bila backup tidak valid
# (integrity_check SQLite gagal).
# Retensi: hanya direktori backup-YYYY-MM-DD-HHMM yang dipangkas
# (14 terbaru dipertahankan); backup manual (mis. backup-manual-*)
# TIDAK pernah dihapus script ini.
set -eu

DIR=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
cd "$DIR"

NAME=${1:-backup-$(date +%F-%H%M)}
DEST="$DIR/$NAME"

echo "[$(date '+%F %T')] BACKUP-MULAI $NAME"

mkdir -p "$DEST/data" "$DEST/tokens"

# 1. JSONL + updates/ + file data lain: cp -a (append-only; server tetap jalan).
cp -a "$DIR/data/." "$DEST/data/"

# 2. SQLite read-model: salinan konsisten lewat .backup (aman walau server
#    jalan); menimpa salinan cp -a di atas yang bisa robek bila ada tulis
#    bersamaan.
if [ -f "$DIR/data/workpulse.db" ]; then
    sqlite3 "$DIR/data/workpulse.db" ".backup '$DEST/data/workpulse.db'"
else
    echo "[$(date '+%F %T')] BACKUP-WARN workpulse.db tidak ada, lewati"
fi

# 3. Token enrollment (hanya disalin, tidak pernah dicetak isinya).
if [ -f "$DIR/tokens/tokens.json" ]; then
    cp -a "$DIR/tokens/tokens.json" "$DEST/tokens/tokens.json"
else
    echo "[$(date '+%F %T')] BACKUP-WARN tokens/tokens.json tidak ada, lewati"
fi

# 4. Verifikasi: integritas salinan SQLite + hitungan isi.
if [ -f "$DEST/data/workpulse.db" ]; then
    CHECK=$(sqlite3 "$DEST/data/workpulse.db" "PRAGMA integrity_check;")
    if [ "$CHECK" != "ok" ]; then
        echo "[$(date '+%F %T')] BACKUP-GAGAL integrity_check: $CHECK" >&2
        exit 1
    fi
fi
NFILES=$(find "$DEST" -type f | wc -l)
NLINES=$(find "$DEST/data" -name '*.jsonl' -print0 | xargs -0 -r cat | wc -l)
SIZE=$(du -sh "$DEST" | cut -f1)

# 5. Retensi: 14 backup terjadwal terbaru dipertahankan; yang lebih lama dihapus.
#    Pola hanya cocok dengan backup-YYYY-MM-DD-HHMM (bukan backup-manual-*).
#    `ls -dt` mengurutkan terbaru dulu; lewati 14 pertama, hapus sisanya.
#    (Bila <15 entri, tidak ada yang dihapus.)
ls -dt backup-20[0-9][0-9]-[0-9][0-9]-[0-9][0-9]-[0-9][0-9][0-9][0-9] 2>/dev/null | tail -n +15 | while IFS= read -r OLD; do
    rm -rf "$DIR/$OLD"
    echo "[$(date '+%F %T')] BACKUP-PRUNED $OLD"
done

echo "[$(date '+%F %T')] BACKUP-OK $NAME size=$SIZE files=$NFILES jsonl_lines=$NLINES"
