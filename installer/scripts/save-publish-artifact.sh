#!/bin/bash
# save-publish-artifact.sh — simpan hasil publish Service+Agent per tag rilis.
# Pemakaian: ./save-publish-artifact.sh <tag> [dest-dir]
#   <tag>      mis. v1.0.0 (SemVer, harus ada di repo)
#   [dest-dir] default: $HOME/workspace/workpulse-releases
# Hasil: <dest-dir>/publish-vX.Y.Z/ berisi hasil publish flat
# (Service + Agent self-contained win-x64 Release) + SHA256SUMS + VERSION.
# HEAD repo utama TIDAK pindah (pakai git worktree terpisah).
# Syarat: working tree utama boleh kotor — worktree tidak menyentuhnya;
# tetapi skrip berhenti bila <dest-dir>/publish-vX.Y.Z sudah ada.
set -euo pipefail

TAG="${1:?Pemakaian: $0 <tag> [dest-dir]}"
DEST_ROOT="${2:-$HOME/workspace/workpulse-releases}"
REPO="$(cd "$(dirname "$0")/../.." && pwd)"

case "$TAG" in
  v[0-9]*.[0-9]*.[0-9]*) ;;
  *) echo "Tag harus berbentuk vX.Y.Z (SemVer): $TAG" >&2; exit 2 ;;
esac
VERSION="${TAG#v}"
OUT="$DEST_ROOT/publish-$TAG"
if [ -e "$OUT" ]; then
  echo "Sudah ada: $OUT — hapus dulu bila ingin membangun ulang." >&2
  exit 3
fi

WT="$(mktemp -d /tmp/wp-artifact-XXXXXX)"
trap 'git -C "$REPO" worktree remove --force "$WT" 2>/dev/null || true; rm -rf "$WT"' EXIT
git -C "$REPO" worktree add "$WT" "$TAG" >/dev/null
COMMIT="$(git -C "$WT" rev-parse --short HEAD)"

mkdir -p "$OUT"
env -u DOTNET_ROOT ~/.dotnet/dotnet publish "$WT/src/WorkPulse.Service" -c Release -r win-x64 --self-contained -o "$OUT" -p:Version="$VERSION" -p:AssemblyVersion="$VERSION" -p:FileVersion="$VERSION" >/dev/null
env -u DOTNET_ROOT ~/.dotnet/dotnet publish "$WT/src/WorkPulse.Agent" -c Release -r win-x64 --self-contained -o "$OUT" -p:Version="$VERSION" -p:AssemblyVersion="$VERSION" -p:FileVersion="$VERSION" >/dev/null

(
  cd "$OUT"
  sha256sum -- * > SHA256SUMS
  {
    echo "tag: $TAG"
    echo "commit: $COMMIT"
    echo "built: $(date '+%F %T %Z') (dotnet publish Release win-x64 self-contained)"
    echo "service_exe_sha256: $(sha256sum WorkPulseService.exe | cut -d' ' -f1)"
    echo "agent_exe_sha256: $(sha256sum WorkPulseAgent.exe | cut -d' ' -f1)"
    echo "file_version: $VERSION"
    echo "files: $(ls -1 | wc -l)"
  } > VERSION
)
echo "Tersimpan: $OUT ($(ls -1 "$OUT" | wc -l) file, tag $TAG commit $COMMIT)"
