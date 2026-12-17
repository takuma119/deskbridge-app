#!/usr/bin/env bash
# libdatachannel を Mac (arm64) 向けにビルドする。M0-SPIKE.md §5.1 参照。
set -euo pipefail
TAG="${1:?usage: build-libdatachannel-mac.sh <tag>}"
cd "$(dirname "$0")/../third_party"
if [ ! -d libdatachannel ]; then
  git clone --recursive https://github.com/paullouisageneau/libdatachannel.git
fi
cd libdatachannel
git checkout "$TAG"
cmake -B build -DCMAKE_BUILD_TYPE=Release \
  -DUSE_GNUTLS=OFF -DUSE_MBEDTLS=OFF -DUSE_NICE=OFF \
  -DNO_WEBSOCKET=ON \
  -DOPENSSL_ROOT_DIR="$(brew --prefix openssl@3)"
cmake --build build -j
