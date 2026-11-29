#!/usr/bin/env bash
# ==============================================================================
# 815 登入器補丁發布工具 (macOS 為主力，相容 Linux)
# 適用方案 C (FTP)：掃描本地補丁目錄 → NFC/編碼檢查 → 算 MD5 → 增量上傳至 FTP
#                 (或直寫本機 FTP 根目錄) → 最後原子更新 update.txt
# ==============================================================================
set -euo pipefail

SOURCE_DIR=""
FTP_HOST=""
FTP_PORT="21"
FTP_USER="anonymous"
FTP_PASS="${EVE_FTP_PASS:-}"
REMOTE_DIR="/"
LOCAL_FTP_ROOT=""
MANIFEST_NAME="update.txt"
USE_SSL="0"
FULL_MODE="0"
DRY_RUN="0"
CHECK_ENCODING="0"
PROMPT_PASS="0"

usage() {
  cat <<'EOF'
用法:
  ./publish-ftp.sh --source <補丁目錄> --host <FTP主機> [選項]
  ./publish-ftp.sh --source <補丁目錄> --local-ftp-root <本機FTP根目錄> [選項]

選項:
  -s, --source <dir>          要發布的客戶端檔案目錄 (必填)
  -H, --host <host>           遠端 FTP 主機位址 (與 --local-ftp-root 擇一)
  -P, --port <port>           FTP 連接埠 (預設: 21)
  -u, --user <user>           FTP 上傳帳號 (預設: anonymous)
  -p, --pass <pass>           FTP 上傳密碼 (亦可用環境變數 EVE_FTP_PASS)
      --prompt-pass           互動式輸入密碼 (避免密碼留在命令列歷史)
  -r, --remote-dir <dir>      FTP 遠端目錄 (預設: /)
  -l, --local-ftp-root <dir>  直接寫入本機 FTP 服務根目錄 (適合 FTP 跑在同一台 Mac)
  -m, --manifest <name>       清單檔名 (預設: update.txt)
      --ssl                   使用 FTPS (Explicit TLS)
      --full                  全量上傳 (預設為增量模式：比對遠端 update.txt 僅傳異動檔)
      --check-encoding        檢查 Encoder.ini (BIG5) 與 EveLauncher.ini (UTF-8 無 BOM) 編碼
      --dry-run               僅試跑並顯示異動清單與 update.txt，不實際寫入/上傳
  -h, --help                  顯示說明

範例 (Mac 開服器本機 FTP 目錄直寫):
  ./publish-ftp.sh -s ./patch_files -l /srv/eve815-ftp --check-encoding

範例 (從 Mac 上傳至遠端 FTP):
  EVE_FTP_PASS='secret' ./publish-ftp.sh -s ./patch_files -H ftp.example.com -u uploader -r /patch
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    -s|--source) SOURCE_DIR="$2"; shift 2 ;;
    -H|--host) FTP_HOST="$2"; shift 2 ;;
    -P|--port) FTP_PORT="$2"; shift 2 ;;
    -u|--user) FTP_USER="$2"; shift 2 ;;
    -p|--pass) FTP_PASS="$2"; shift 2 ;;
    --prompt-pass) PROMPT_PASS="1"; shift ;;
    -r|--remote-dir) REMOTE_DIR="$2"; shift 2 ;;
    -l|--local-ftp-root) LOCAL_FTP_ROOT="$2"; shift 2 ;;
    -m|--manifest) MANIFEST_NAME="$2"; shift 2 ;;
    --ssl) USE_SSL="1"; shift ;;
    --full) FULL_MODE="1"; shift ;;
    --check-encoding) CHECK_ENCODING="1"; shift ;;
    --dry-run) DRY_RUN="1"; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "[ERR] 未知參數: $1" >&2; usage; exit 2 ;;
  esac
done

if [[ -z "$SOURCE_DIR" || ! -d "$SOURCE_DIR" ]]; then
  echo "[ERR] 請提供有效的 --source 目錄: $SOURCE_DIR" >&2
  exit 2
fi

if [[ -z "$LOCAL_FTP_ROOT" && -z "$FTP_HOST" && "$DRY_RUN" != "1" ]]; then
  echo "[ERR] 請指定 --host 或 --local-ftp-root（或加 --dry-run 試跑）" >&2
  exit 2
fi

if [[ "$PROMPT_PASS" == "1" ]]; then
  read -r -s -p "FTP 密碼 ($FTP_USER@$FTP_HOST): " FTP_PASS
  echo ""
fi

if ! command -v python3 >/dev/null 2>&1; then
  echo "[ERR] 需要 python3（macOS 內建或 Xcode CLT 提供）" >&2
  exit 1
fi

if [[ -n "$FTP_HOST" ]] && ! command -v curl >/dev/null 2>&1; then
  echo "[ERR] 遠端 FTP 模式需要 curl" >&2
  exit 1
fi

# 正規化遠端目錄
normalize_dir() {
  local d="${1:-/}"
  d="${d//\\//}"
  [[ "$d" != /* ]] && d="/$d"
  [[ "$d" != */ ]] && d="$d/"
  printf '%s' "$d"
}
REMOTE_DIR="$(normalize_dir "$REMOTE_DIR")"

TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/eve815_pub.XXXXXX")"
cleanup() { rm -rf "$TMP_DIR"; }
trap cleanup EXIT

STAGING_DIR="$TMP_DIR/staging"
mkdir -p "$STAGING_DIR"

# 1) 若為增量模式，嘗試抓取現有清單
OLD_MANIFEST="$TMP_DIR/old_manifest.txt"
if [[ "$FULL_MODE" != "1" ]]; then
  if [[ -n "$LOCAL_FTP_ROOT" && -f "$LOCAL_FTP_ROOT/$MANIFEST_NAME" ]]; then
    cp "$LOCAL_FTP_ROOT/$MANIFEST_NAME" "$OLD_MANIFEST"
    echo "[*] 已讀取本機現有清單: $LOCAL_FTP_ROOT/$MANIFEST_NAME"
  elif [[ -n "$FTP_HOST" ]]; then
    SCHEME="ftp"
    CURL_SSL_ARGS=()
    if [[ "$USE_SSL" == "1" ]]; then
      CURL_SSL_ARGS+=(--ssl-reqd)
    fi
    BASE_URL="${SCHEME}://${FTP_HOST}:${FTP_PORT}${REMOTE_DIR}"
    if curl -fsS --ftp-pasv "${CURL_SSL_ARGS[@]}" --user "${FTP_USER}:${FTP_PASS}" \
         "${BASE_URL}${MANIFEST_NAME}" -o "$OLD_MANIFEST" 2>/dev/null; then
      echo "[*] 已讀取遠端現有清單: ${BASE_URL}${MANIFEST_NAME}"
    else
      echo "[*] 遠端尚無現有清單，將執行全量首次發布"
    fi
  fi
fi

# 2) 用 python3 安全掃描來源目錄：
#    - 排除 macOS 垃圾檔 (.DS_Store, ._*, __MACOSX 等) 與暫存/日誌檔
#    - 檢查 NFD/NFC 並於 staging 建立 UTF-8 NFC 正規化硬連結或複本
#    - 計算 MD5 並比對舊清單產出 upload_list.tsv 與新 update.txt
NEW_MANIFEST="$TMP_DIR/$MANIFEST_NAME"
UPLOAD_LIST="$TMP_DIR/upload_list.tsv"

python3 - "$SOURCE_DIR" "$STAGING_DIR" "$OLD_MANIFEST" "$NEW_MANIFEST" "$UPLOAD_LIST" "$MANIFEST_NAME" "$CHECK_ENCODING" <<'PY'
import fnmatch
import hashlib
import os
import shutil
import sys
import unicodedata

src_root, stage_root, old_manifest_path, out_manifest, out_uploads, manifest_name, chk_enc = sys.argv[1:8]
check_encoding = (chk_enc == "1")

EXCLUDE_DIRS = {
    ".git", ".svn", ".hg", ".update", "__MACOSX", ".Spotlight-V100", ".Trashes",
    ".fseventsd", "backup_launcher", "log", "logs"
}
EXCLUDE_PATTERNS = [
    ".DS_Store", "._*", "*.bak", "*.tmp", "*.part", "*.log", "*.evelauncher.*",
    "*.new", "ui-debug.log", "EveLauncher.error.log", manifest_name
]

def is_excluded_name(name: str) -> bool:
    for pat in EXCLUDE_PATTERNS:
        if fnmatch.fnmatch(name, pat):
            return True
    return False

def md5_file(path: str) -> str:
    h = hashlib.md5()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest().lower()

# 解析舊清單 (支援 UTF-8 / CP950)
old_md5 = {}
if os.path.isfile(old_manifest_path):
    raw = open(old_manifest_path, "rb").read()
    text = None
    for enc in ("utf-8-sig", "cp950", "latin-1"):
        try:
            text = raw.decode(enc)
            break
        except UnicodeDecodeError:
            continue
    section = ""
    files_map = {}
    md5_map = {}
    for line in (text or "").splitlines():
        s = line.strip()
        if not s or s.startswith(";") or s.startswith("#"):
            continue
        if s.startswith("[") and "]" in s:
            section = s[1:s.index("]")].strip().lower()
            continue
        if "=" not in s:
            continue
        k, v = s.split("=", 1)
        k = k.strip().lower()
        v = v.split(";", 1)[0].strip()
        if section == "update":
            if k.startswith("file_"):
                idx = k[5:]
                files_map[idx] = unicodedata.normalize("NFC", v.replace("\\", "/").lstrip("/"))
            elif k.startswith("md5_"):
                idx = k[4:]
                md5_map[idx] = v.lower()
    for idx, rel in files_map.items():
        if idx in md5_map and len(md5_map[idx]) == 32:
            old_md5[rel] = md5_map[idx]

entries = []
seen_nfc = {}
encoding_warnings = 0

src_root_abs = os.path.abspath(src_root)
for dirpath, dirnames, filenames in os.walk(src_root_abs):
    dirnames[:] = sorted(d for d in dirnames if d not in EXCLUDE_DIRS and not d.startswith("._"))
    for fname in sorted(filenames):
        if is_excluded_name(fname):
            continue
        full_src = os.path.join(dirpath, fname)
        if not os.path.isfile(full_src):
            continue
        rel_raw = os.path.relpath(full_src, src_root_abs).replace(os.sep, "/")
        rel_nfc = unicodedata.normalize("NFC", rel_raw)

        if rel_nfc in seen_nfc:
            raise RuntimeError(f"NFC 正規化後出現重複路徑: {rel_nfc} ({seen_nfc[rel_nfc]} vs {rel_raw})")
        seen_nfc[rel_nfc] = rel_raw

        if check_encoding:
            base_low = os.path.basename(rel_nfc).lower()
            data = open(full_src, "rb").read()
            if base_low == "encoder.ini":
                try:
                    data.decode("cp950")
                except UnicodeDecodeError:
                    print(f"[WARN] {rel_nfc} 無法以 BIG5 (CP950) 解碼，請確認未誤存為純 UTF-8！", file=sys.stderr)
                    encoding_warnings += 1
            elif base_low == "evelauncher.ini":
                if data.startswith(b"\xef\xbb\xbf"):
                    print(f"[WARN] {rel_nfc} 含有 UTF-8 BOM，建議改為 UTF-8 無 BOM", file=sys.stderr)
                    encoding_warnings += 1

        digest = md5_file(full_src)
        staged_dst = os.path.join(stage_root, rel_nfc.replace("/", os.sep))
        os.makedirs(os.path.dirname(staged_dst), exist_ok=True)
        try:
            os.link(full_src, staged_dst)
        except OSError:
            shutil.copy2(full_src, staged_dst)

        changed = (old_md5.get(rel_nfc) != digest)
        entries.append((rel_nfc, digest, staged_dst, changed))

with open(out_manifest, "w", encoding="utf-8", newline="\n") as mf:
    mf.write("[main]\n")
    mf.write(f"count={len(entries)}\n\n")
    mf.write("[update]\n")
    for idx, (rel, digest, _, _) in enumerate(entries):
        mf.write(f"file_{idx}={rel}\n")
        mf.write(f"md5_{idx}={digest}\n")

with open(out_uploads, "w", encoding="utf-8", newline="\n") as uf:
    for rel, digest, staged_dst, changed in entries:
        if changed:
            uf.write(f"{staged_dst}\t{rel}\t{digest}\n")

changed_count = sum(1 for e in entries if e[3])
print(f"[*] 掃描完成：總計 {len(entries)} 個檔案，需上傳異動 {changed_count} 個檔案")
if encoding_warnings:
    print(f"[WARN] 共 {encoding_warnings} 個檔案有編碼警告，請確認後再發布", file=sys.stderr)
PY

echo "--- 異動上傳清單 ---"
if [[ -s "$UPLOAD_LIST" ]]; then
  awk -F'\t' '{ printf("  + %s (%s)\n", $2, substr($3,1,8)) }' "$UPLOAD_LIST"
else
  echo "  (無異動檔案)"
fi

if [[ "$DRY_RUN" == "1" ]]; then
  echo "--- [DryRun] 產生的 $MANIFEST_NAME ---"
  cat "$NEW_MANIFEST"
  exit 0
fi

# 3A) 本機 FTP 根目錄直寫模式（Mac 開服器首選）
if [[ -n "$LOCAL_FTP_ROOT" ]]; then
  mkdir -p "$LOCAL_FTP_ROOT"
  while IFS=$'\t' read -r staged_file rel_path _; do
    [[ -z "$rel_path" ]] && continue
    dest="$LOCAL_FTP_ROOT/$rel_path"
    mkdir -p "$(dirname "$dest")"
    cp -f "$staged_file" "$dest.tmp"
    mv -f "$dest.tmp" "$dest"
    echo "[OK] 本機寫入: $rel_path"
  done < "$UPLOAD_LIST"

  cp -f "$NEW_MANIFEST" "$LOCAL_FTP_ROOT/${MANIFEST_NAME}.tmp"
  mv -f "$LOCAL_FTP_ROOT/${MANIFEST_NAME}.tmp" "$LOCAL_FTP_ROOT/$MANIFEST_NAME"
  echo "[OK] 清單已原子更新: $LOCAL_FTP_ROOT/$MANIFEST_NAME"
  exit 0
fi

# 3B) 遠端 FTP 上傳模式 (curl)
CURL_ARGS=( -fsS --ftp-pasv --ftp-create-dirs --user "${FTP_USER}:${FTP_PASS}" )
if [[ "$USE_SSL" == "1" ]]; then
  CURL_ARGS+=( --ssl-reqd )
fi

BASE_URL="ftp://${FTP_HOST}:${FTP_PORT}${REMOTE_DIR}"

while IFS=$'\t' read -r staged_file rel_path _; do
  [[ -z "$rel_path" ]] && continue
  # 用 python3 對路徑每段做 URL percent-encode
  ENC_REL="$(python3 -c 'import sys,urllib.parse; print("/".join(urllib.parse.quote(p) for p in sys.argv[1].split("/")))' "$rel_path")"
  curl "${CURL_ARGS[@]}" -T "$staged_file" "${BASE_URL}${ENC_REL}"
  echo "[OK] FTP 上傳: $rel_path"
done < "$UPLOAD_LIST"

# 最後上傳清單：先傳 .tmp 再 RNFR/RNTO 原子改名；若伺服器不支援 RNFR 則直接覆蓋
TMP_MANIFEST_REMOTE="${MANIFEST_NAME}.tmp"
if curl "${CURL_ARGS[@]}" -T "$NEW_MANIFEST" "${BASE_URL}${TMP_MANIFEST_REMOTE}" \
     -Q "-RNFR ${REMOTE_DIR}${TMP_MANIFEST_REMOTE}" \
     -Q "-RNTO ${REMOTE_DIR}${MANIFEST_NAME}" 2>/dev/null; then
  echo "[OK] 清單已原子改名發布: ${BASE_URL}${MANIFEST_NAME}"
else
  curl "${CURL_ARGS[@]}" -T "$NEW_MANIFEST" "${BASE_URL}${MANIFEST_NAME}"
  echo "[OK] 清單已覆蓋發布: ${BASE_URL}${MANIFEST_NAME}"
fi
