# Mac エージェント (Swift)

メニューバー常駐アプリ。ScreenCaptureKit (NV12) でキャプチャし、
VideoToolbox 低遅延 H.264 エンコード、libdatachannel v0.25.0 の
映像トラックで LAN 内の Windows クライアントへ送信する。
M2 で入力注入 (キーボード/マウス/ホイール) を追加。
M3 でPINペアリング＋シグナリング署名＋DTLSフィンガープリント固定を実装。

- デプロイメントターゲット: macOS 15.0
- Bundle ID: `local.deskbridge.mac-agent` (固定。画面収録 TCC 許可が
  紐付くため変更禁止)
- 設計の正本: `../DESIGN.md` §3 (映像) / §5 (通信)

## 構成

```text
mac/
├─ Package.swift                  # SwiftPM (CLibDataChannel + DeskBridgeMac)
├─ Sources/
│  ├─ CLibDataChannel/            # libdatachannel C API ヘッダ (v0.25.0)
│  └─ DeskBridgeMac/
│     ├─ main.swift / AppDelegate.swift   # メニューバー常駐 UI
│     ├─ Agent.swift              # セッション統括・統計
│     ├─ Config.swift             # ポート・解像度・ビットレート等の契約値
│     ├─ Capture/ScreenCapture.swift      # ScreenCaptureKit NV12
│     ├─ Input/
│     │  ├─ InputProtocol.swift           # 入力バイナリメッセージ解析
│     │  ├─ InputInjector.swift           # CGEvent 注入・全解放・ウォッチドッグ
│     │  └─ Keymap.Generated.swift        # HID→CGKeyCode (生成物)
│     ├─ Encode/VideoEncoder.swift        # VideoToolbox 低遅延 + Annex-B 変換
│     └─ Network/
│        ├─ DiscoveryService.swift        # UDP 発見応答
│        ├─ SignalingServer.swift         # TCP シグナリング
│        ├─ PeerSession.swift             # libdatachannel ラッパ
│        └─ LANAddress.swift              # LAN IP 検出・LAN 内判定
├─ AppBundle/Info.plist
└─ make-app.sh                    # .app 化 + dylib 同梱 + 署名
```

## ビルドと起動

前提: libdatachannel v0.25.0 のソースビルドが
`~/third_party/libdatachannel/build/libdatachannel.dylib`
にあること (環境変数 `LDC_LIB_DIR` で上書き可)。

```bash
cd mac
swift build -c release          # 開発ビルド (rpath で LDC ビルド先を参照)
./make-app.sh                   # build-app/DeskBridgeMac.app を作成
open build-app/DeskBridgeMac.app
```

初回起動時は画面収録許可が必要 (システム設定 > プライバシーと
セキュリティ > 画面収録 で DeskBridge を有効化)。許可はセッション接続時
(キャプチャ開始時) に要求される。アドホック署名 (`-`) では再ビルドで
許可が外れることがあるため、可能なら
`CODESIGN_IDENTITY="Apple Development: ..."` を指定する。

メニューバーから状態確認・解像度切替 (1920×1200 / 2560×1600 既定)・
入力注入のアクセシビリティ許可状態確認・終了ができる。
入力注入にはアクセシビリティ許可が必要 (システム設定 > プライバシーと
セキュリティ > アクセシビリティ で DeskBridgeMac を有効化)。未許可だと
CGEvent はシステムに破棄され、メニューとログに未許可と表示される。解像度は UserDefaults に保存され、配信中の切替は
パイプライン再生成 + control チャネル通知 + IDR で反映される。

### OpenSSL 同梱方法

Mac 自前ビルドの `libdatachannel.dylib` は Homebrew OpenSSL
(`/opt/homebrew/opt/openssl@3/lib/libssl.3.dylib` /
`libcrypto.3.dylib`) にリンクされている。`.app` では
`make-app.sh` が次を行う:

1. `libdatachannel.0.dylib` (実体) と、otool で特定した
   `libssl.3.dylib` / `libcrypto.3.dylib` を `Contents/Frameworks/` へコピー
2. 各 dylib の id と相互参照を `@rpath/...` へ `install_name_tool` で書き換え
3. 実行ファイルに rpath `@executable_path/../Frameworks` を追加
   (Package.swift でも付与済み。開発実行用に LDC ビルド先 rpath も併記)
4. dylib → アプリの順に codesign

注意: Homebrew で openssl@3 が更新されると開発実行時の参照先が変わる。
`otool -L ~/third_party/libdatachannel/build/libdatachannel.dylib`
で現状を確認し、壊れていたら libdatachannel を再ビルドする。
`.app` 同梱後は brew の状態に依存しない。

## シグナリング仕様 (Windows 側が合わせる契約)

### 発見 (UDP 47101)

Windows がブロードキャストで送る:

```json
{"type":"discover","protocol":1}
```

Mac が送信元へユニキャストで返す:

```json
{"type":"announce","name":"<コンピュータ名>","tcpPort":47100,
 "version":"0.1.0","protocol":1,"address":"<MacのLAN IP>"}
```

Windows は応答の送信元アドレス (または `address`) の `tcpPort` へ
TCP 接続する。LAN 外 (RFC1918 + ループバック以外。Tailscale の
100.64.0.0/10 含む) からの要求には応答しない。

あわせて Bonjour/mDNS で `_deskbridge._tcp`（ポート = シグナリング
47100、TXT に name/version/protocol）を公開する。ブロードキャストが
届かない環境でも windows 側 mDNS 探索で一覧に出るようにするため。
LAN IP 変化で待受を張り直す際は Bonjour も再公開する。

### シグナリング (TCP 47100)

フレーミング: `[4 バイト ビッグエンディアン長][UTF-8 JSON]`。
JSON はオブジェクトで必ず `type` 文字列を持つ。未知の `type` は無視する。

役割: **Mac が WebRTC offerer、Windows が answerer**
(スパイク D で実証済み構成。DESIGN §13 決定ログ 2026-12-17)。

手順 (M3認証。詳細は protocol/SPEC.md「シグナリング認証」):

1. Windows → Mac: 署名付き `hello` `{name, deviceId, publicKey, nonce, signature}`
   (接続後 10 秒以内。認証情報がない/署名不正は `error` で拒否)
2. ペアリング済みなら Mac → Windows: 署名付き `hello`
   `{name, version, protocol, width, height, fps, deviceId, publicKey, nonce, signature}`。
   未ペアリングなら Mac は 6 桁 PIN を画面パネルに表示し
   `pairing-required` を送る。Windows が PIN 証明 `pair` `{pinProof}` を返し
   (試行3回・90秒)、成功で Mac は公開鍵を Keychain に保存して
   署名付き `paired` を返す。メニューの「ペアリングを解除…」で全解除できる
3. Mac → Windows: 署名付き `offer` `{sdp, signature}`
   ICE 候補は SDP 内に埋め込み済み (gathering 完了後に送信、非トリクル)。
   `bindAddress` は Mac の LAN IP 自動検出値。host 候補のみ
   (STUN/TURN なし)。映像 m-line: `mid=video`、H.264、
   payloadType=96、SSRC=42、sendonly。
   DataChannel 用 m-line (`control` / `input-event` / `input-move`
   チャネル) も含む。DTLS 証明書は Keychain 保存の自己署名 EC を永続利用し、
   フィンガープリントが固定される
4. Windows → Mac: 署名付き `answer` `{sdp, signature}` (offer 受信後 15 秒以内)。
   Mac は署名と DTLS フィンガープリント (ペアリング時に固定) を照合し、
   不一致なら切断する。トリクル `candidate` も署名必須
5. WebRTC 接続確立後、Mac がキャプチャを開始し映像を送る。
   シグナリング TCP はセッション中開いたままにする。
6. 終了: どちらかが `{"type":"bye"}` を送るか TCP を閉じる。
   Mac はキャプチャ停止・PeerConnection 破棄して待受に戻る。

エラー時 Mac → Windows: `{"type":"error","message":"busy" | ...}` の後に切断する。
同時 1 セッションのみで、配信中の新規接続は `busy`。
接続元 IP が LAN 内 (RFC1918 私設アドレス + ループバック) の場合のみ受け付け、
その上でペアリング済み機器のみ許可する。許可・拒否ともログに記録する。
長期鍵・DTLS証明書・ペアリング相手は Keychain
(service `local.deskbridge.identity`) に保存する。

### DataChannel `control` (信頼・順序保証、JSON テキスト)

- Windows → Mac: `{"type":"request-keyframe"}` — IDR 要求
- Windows → Mac: `{"type":"set-resolution","width":1920,"height":1200}` — 配信画素数選択（1920×1200 / 2560×1600。論理サイズは不変、UserDefaultsに保存）
  (PLI でも要求できる。Mac 側で 500ms に 1 回まで間引く)
- Mac → Windows: `{"type":"video-config","width":1920,"height":1200,"fps":60}`
  — 解像度切替時
- Mac → Windows: `{"type":"stats","fps":59.8,"bitrateMbps":24.31,"encodeMsMedian":13.8,"encodeMsP95":14.9}`
  — 5 秒ごと
- 未知の `type` は無視する
- Windows → Mac: バイナリ heartbeat (type 0x0005、下記) も control で受ける。
  3 秒途絶で押しっぱなし防止の全解放を行う

### DataChannel `input-event` / `input-move` (M2 入力)

Mac (offerer) が offer に含めて作成する。`input-event` は信頼・順序保証、
`input-move` は非信頼・順序なし (maxRetransmits=0)。
共通ヘッダ `[type:u16 LE][version:u8=1][flags:u8][payload]`。
未知 type / version は無視する。

| type | チャネル | ペイロード |
|---|---|---|
| 0x0005 | control | なし (heartbeat、Windows が 1 秒間隔) |
| 0x0006 | input-event | なし (release-all) |
| 0x0010 | input-event | key: `[hidUsage:u16][down:u8][modifiers:u8]` |
| 0x0011 | input-event | mouse button: `[button:u8][down:u8][x:u16][y:u16]` |
| 0x0012 | input-event | wheel: `[deltaX:i16][deltaY:i16][x:u16][y:u16][flags:u8]` |
| 0x0013 | input-move | mouse move: `[seq:u32][x:u16][y:u16][buttons:u8]` |

- modifiers ビット: 0=Shift, 1=Ctrl, 2=Option(Alt), 3=Command(Win),
  4=右Shift, 5=右Ctrl, 6=右Option, 7=右Command。Mac 側は CGEvent flags
  (左右区別ビット込み) に反映する
- button: 0=left, 1=right, 2=middle, 3=back, 4=forward。
  座標 x/y は対象ディスプレイに対する正規化 0〜65535
- wheel delta は 1/120 行単位 (正 = 上/右、Windows 規約)。Mac 側は
  符号反転して line 単位で注入し、端数は蓄積する。
  flags bit0 = ピクセル単位 (delta はピクセル値)
- mouse move の buttons は押下中ボタンの bitmask。ボタン押下中の移動は
  dragged イベントとして注入する。seq が古い移動は捨てる
- キー対応は `../protocol/keymap.json` が正本で、
  `Input/Keymap.Generated.swift` は `tools/keymap-gen` の生成物
- 押しっぱなし防止: 切断・release-all・heartbeat 3 秒途絶で
  全キー/全ボタンの解放を注入する

### 映像トラック

- H.264 Annex-B (長スタートコード `00 00 00 01`)、IDR 前に SPS/PPS 付き
- 1920×1200 または 2560×1600 (既定)、60fps、初期 25Mbps
  (適応制御は M4。REMB は記録のみ)
- ハンドラチェーン: H264Packetizer → RtcpSrReporter →
  RtcpNackResponder (512) → PliHandler → RembHandler →
  PacingHandler (40Mbps, 5ms)
- 静止画面ではフレームが来ないため送信も止まる (仕様)

## 統計ログ

5 秒ごとに標準出力へ:
`[stats] fps=.. bitrate=..Mbps encodeMs 中央値=.. p95=.. 処理中=.. キャプチャドロップ=.. PLI累計=.. 送信エラー=..`
