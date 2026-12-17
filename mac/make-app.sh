#!/bin/sh
# DeskBridgeMac を .app バンドル化する。
#
#   ./make-app.sh
#   CODESIGN_IDENTITY="Apple Development: ..." ./make-app.sh
#
# - Bundle ID は local.deskbridge.mac-agent で固定 (Info.plist)。
#   画面収録 TCC 許可が紐付くため変更しないこと。
# - CODESIGN_IDENTITY 既定は "-" (アドホック署名)。アドホック署名は
#   再ビルドのたびに署名が変わり TCC 許可が外れることがあるため、
#   可能なら Apple Development 証明書を使う。
#   確認: security find-identity -v -p codesigning
# - libdatachannel と OpenSSL (Homebrew) を Contents/Frameworks へ同梱し、
#   install name を @rpath へ書き換える。詳細は README.md。
set -eu

cd "$(dirname "$0")"

CODESIGN_IDENTITY="${CODESIGN_IDENTITY:--}"
LDC_LIB_DIR="${LDC_LIB_DIR:-$HOME/third_party/libdatachannel/build}"
APP_DIR="build-app/DeskBridgeMac.app"
FRAMEWORKS_DIR="$APP_DIR/Contents/Frameworks"

if [ ! -f "$LDC_LIB_DIR/libdatachannel.dylib" ]; then
    echo "エラー: $LDC_LIB_DIR/libdatachannel.dylib がありません" >&2
    echo "libdatachannel v0.25.0 をソースビルドするか LDC_LIB_DIR を指定してください" >&2
    exit 1
fi

swift build -c release
BIN_PATH="$(swift build -c release --show-bin-path)/DeskBridgeMac"

rm -rf "$APP_DIR"
mkdir -p "$APP_DIR/Contents/MacOS" "$APP_DIR/Contents/Resources" "$FRAMEWORKS_DIR"
cp "$BIN_PATH" "$APP_DIR/Contents/MacOS/DeskBridgeMac"
cp AppBundle/Info.plist "$APP_DIR/Contents/Info.plist"
cp AppBundle/DeskBridge.icns "$APP_DIR/Contents/Resources/DeskBridge.icns"

# --- libdatachannel + OpenSSL 同梱 ---
# libdatachannel.dylib はシンボリックリンク (実体 libdatachannel.0.dylib)。
# 実体をコピーし、id を @rpath/libdatachannel.0.dylib にする。
cp -L "$LDC_LIB_DIR/libdatachannel.dylib" "$FRAMEWORKS_DIR/libdatachannel.0.dylib"
chmod u+w "$FRAMEWORKS_DIR/libdatachannel.0.dylib"
install_name_tool -id "@rpath/libdatachannel.0.dylib" \
    "$FRAMEWORKS_DIR/libdatachannel.0.dylib"

# libdatachannel が参照する Homebrew OpenSSL を otool で特定して同梱し、
# 参照を @rpath へ書き換える (brew のバージョン更新でパスが変わっても追従)。
for dep in $(otool -L "$FRAMEWORKS_DIR/libdatachannel.0.dylib" \
        | awk 'NR>1 {print $1}' | grep -E 'lib(ssl|crypto)\.' || true); do
    base="$(basename "$dep")"
    if [ ! -f "$dep" ]; then
        echo "エラー: 依存ライブラリ $dep が見つかりません" >&2
        exit 1
    fi
    cp -L "$dep" "$FRAMEWORKS_DIR/$base"
    chmod u+w "$FRAMEWORKS_DIR/$base"
    install_name_tool -id "@rpath/$base" "$FRAMEWORKS_DIR/$base"
    install_name_tool -change "$dep" "@rpath/$base" \
        "$FRAMEWORKS_DIR/libdatachannel.0.dylib"
    echo "同梱: $base (from $dep)"
done
# libssl 自身が参照する libcrypto も @rpath 化する。
if [ -f "$FRAMEWORKS_DIR/libssl.3.dylib" ]; then
    for dep in $(otool -L "$FRAMEWORKS_DIR/libssl.3.dylib" \
            | awk 'NR>1 {print $1}' | grep -E 'libcrypto\.' || true); do
        install_name_tool -change "$dep" "@rpath/$(basename "$dep")" \
            "$FRAMEWORKS_DIR/libssl.3.dylib"
    done
fi

# 実行ファイル側: 開発用 rpath (LDC ビルドディレクトリ) は残っていても
# 実害はないが、配布物では同梱 Frameworks を優先させるため先頭に足す。
# Package.swift で @executable_path/../Frameworks も rpath に入れてある。
install_name_tool -add_rpath "@executable_path/../Frameworks" \
    "$APP_DIR/Contents/MacOS/DeskBridgeMac" 2>/dev/null || true

# --- 署名 (内側の dylib から順に) ---
for dylib in "$FRAMEWORKS_DIR"/*.dylib; do
    codesign --force --sign "$CODESIGN_IDENTITY" "$dylib"
done
codesign --force --sign "$CODESIGN_IDENTITY" "$APP_DIR"
codesign --verify --verbose "$APP_DIR"

echo ""
echo "作成しました: $APP_DIR"
echo "  Bundle ID: local.deskbridge.mac-agent"
echo "  署名: $CODESIGN_IDENTITY"
echo "  同梱ライブラリ:"
ls -1 "$FRAMEWORKS_DIR" | sed 's/^/    /'
echo ""
echo "起動 (GUI セッションで。初回は画面収録許可が必要):"
echo "  open $APP_DIR"
echo "ログを見ながら起動する場合:"
echo "  $APP_DIR/Contents/MacOS/DeskBridgeMac"
