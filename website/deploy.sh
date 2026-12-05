#!/usr/bin/env bash
set -euo pipefail

SOURCE_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/"
REMOTE_USER="${REMOTE_USER:-dbjd}"
REMOTE_HOST="${REMOTE_HOST:-38.65.95.65}"
REMOTE_DIR="${REMOTE_DIR:-/var/www/pcsr/}"
SSH_KEY="${SSH_KEY:-$HOME/.ssh/id_ed25519}"

if ! command -v rsync >/dev/null 2>&1; then
  echo "错误：本机需要先安装 rsync。" >&2
  exit 1
fi
if [[ ! -f "$SSH_KEY" ]]; then
  echo "错误：找不到 SSH 私钥。请通过 SSH_KEY=/路径/私钥 指定。" >&2
  exit 1
fi

RSYNC_ARGS=(-az --delete --human-readable --itemize-changes
  --exclude='.git/' --exclude='deploy.sh' --exclude='.DS_Store'
  --chmod=F644,D755
  --rsync-path='sudo rsync'
  -e "ssh -i $SSH_KEY -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new")
if [[ "${DRY_RUN:-0}" == "1" ]]; then
  RSYNC_ARGS+=(--dry-run)
fi

echo "同步 PeakCSR 门户到 $REMOTE_USER@$REMOTE_HOST:$REMOTE_DIR"
rsync "${RSYNC_ARGS[@]}" "$SOURCE_DIR" "$REMOTE_USER@$REMOTE_HOST:$REMOTE_DIR"
echo "完成。纯静态文件更新无需 reload Caddy。"
