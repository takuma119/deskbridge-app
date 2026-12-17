# 機能メッセージ・シグナリング仕様（ドラフト）

DESIGN.md §5 の詳細化。入力メッセージはM2で確定（2026-12-17）。

## チャネル構成（WebRTC / libdatachannel）

| 種別 | 信頼性 | 用途 |
|---|---|---|
| 映像トラック (RTP/SRTP) | NACK再送 + PLI | H.264映像 |
| 音声トラック (RTP/SRTP) | NACK再送 | Opus音声。mid=`audio`、payloadType=111、SSRC=43、48kHzステレオ、20msフレーム（960サンプル）、約180kbps（エンコーダ設定256kbps、実測約183kbps）。Mac=sendonly / Windows=recvonly。RTPタイムスタンプは48kHzクロック（libdatachannel OpusPacketizer/Depacketizer）。映像との厳密同期はしない |
| DataChannel `input-move` | 非信頼・順序なし (maxRetransmits=0) | マウス移動 |
| DataChannel `input-event` | 信頼・順序保証 | キー、クリック、ホイール |
| DataChannel `control` | 信頼・順序保証 | セッション設定、統計、IDR要求 |
| DataChannel `clipboard` | 信頼・順序保証 | クリップボード同期（テキスト/画像、段階A） |
| DataChannel `file` | 信頼・順序保証 | ファイル転送（チャンク + bufferedAmountバックプレッシャ、段階A） |

## メッセージ共通フォーマット（案）

```text
[種別: u16][バージョン: u8][フラグ: u8][ペイロード...]
```

- 未知の種別は無視する（前方互換）。バージョン違いは互換範囲を明示する
- 整数はリトルエンディアン。文字列はUTF-8 + 長さプレフィックス

## メッセージ種別（案）

| 種別 | チャネル | 内容 |
|---|---|---|
| 0x0001 | control | Hello（対応バージョン、機能ビットマップ） |
| 0x0002 | control | セッション設定（解像度、fps、ビットレート上限） |
| 0x0003 | control | 統計レポート（受信数、欠落、ジッタ、期限切れ） |
| 0x0004 | control | IDR要求 |
| 0x0005 | control | heartbeat（Windows→Mac、1秒間隔。Macは3秒途絶で全キー/ボタン解放） |
| 0x0006 | input-event | release-all（全キー/ボタン解放） |
| 0x0010 | input-event | キーイベント（HID Usage、押下/解放） |
| 0x0011 | input-event | マウスボタン（座標付き） |
| 0x0012 | input-event | ホイール |
| 0x0013 | input-move | マウス移動（絶対座標、連番付き） |
| 0x0020〜0x0027 | clipboard / file | クリップボード/ファイル転送（下記） |

controlチャネルのJSONテキスト（バイナリ種別とは別系統。未知のtypeは無視）:

| type | 方向 | 内容 |
|---|---|---|
| `request-keyframe` | Windows→Mac | IDR要求（PLI併送） |
| `set-resolution` | Windows→Mac | 配信画素数 `{width, height}` |
| `receiver-stats` | Windows→Mac | 適応ビットレート制御（M4）の入力。約1秒間隔、直前区間の差分 `{receivedFrames, droppedFrames, staleFrames, idrWaitEntries, jitterMs, adaptiveMode}`。adaptiveModeは適応制御モード（`quality`=新・画質優先が既定、`legacy`=旧・比較用。欠落・未知は現状維持、切替時は目標を上限へ戻す）。jitterはRTPタイムスタンプ（90kHz）と到着時刻からRFC 3550式で推定（静止画面の間隔は除外） |
| `stats` | Mac→Windows | 5秒間隔の送信統計 `{fps, bitrateMbps, encodeMsMedian, encodeMsP95, targetBitrateMbps, targetFps, adaptiveMode}`。target*は適応制御の現在目標、adaptiveModeは現在モード |
| `video-config` | Mac→Windows | 解像度変更通知 `{width, height, fps}` |

## シグナリング

- 発見: UDPブロードキャスト＋前回接続先ユニキャスト併送＋Bonjour/mDNS（`_deskbridge._tcp`、TXTは表示名・対応バージョンのみ。個人情報を含めない）＋手動IP
- 接続: TCP（4バイトbig-endian長＋UTF-8 JSON）でSDP offer/answer とICE候補を交換
- ICEはhost候補のみ（STUN/TURNなし、LAN内限定）

## シグナリング認証（M3確定、2026-12-17）

長期鍵はECDSA P-256。公開鍵はX9.63非圧縮形式（65バイト）base64、
署名はECDSA/SHA-256・IEEE P1363形式（r‖s、64バイト）base64。
deviceIdは公開鍵SHA-256の先頭16バイトhex。nonceは32バイト乱数base64。
署名対象は改行区切りの正規化文字列（末尾改行なし）で、実装は
`DeskBridge.Core/SecurityProtocol.cs` と `mac/.../Security/Identity.swift` が正本。

手順:

1. Windows→Mac `hello` `{name, deviceId, publicKey, nonce, signature}`
   署名対象 `deskbridge-signaling-v1\nhello\n{deviceId}\n{nonce}\n{publicKey}`
2. ペアリング済み: Mac→Windows `hello` `{name, deviceId, publicKey, nonce, signature, width, height, fps}`
   署名対象 `...\nhello\n{macDeviceId}\n{winNonce}\n{macNonce}\n{macPublicKey}`。
   Windowsは保存済み公開鍵との一致と署名を検証する
3. 未ペアリング: Macは6桁PINを画面表示し `pairing-required`（署名対象は
   種別部分が `pairing-required` の同形）を送る。WindowsはPIN入力後
   `pair` `{pinProof}` を送る。pinProofは
   `HMAC-SHA256(key=SHA256("deskbridge-pin-v1:"+PIN),`
   `msg="deskbridge-pin-proof-v1\n{winNonce}\n{macNonce}\n{winPublicKey}\n{macPublicKey}")`
   のbase64（PIN平文は送らない）。試行3回まで、不一致は `pairing-failed`、
   成功は署名付き `paired`（署名対象
   `...\npaired\n{macDeviceId}\n{winDeviceId}\n{winNonce}\n{macNonce}`）。
   PIN有効期間90秒、失敗後は5秒クールダウン
4. Mac→Windows `offer` `{sdp, signature}`、Windows→Mac `answer` `{sdp, signature}`。
   署名対象 `...\n{offer|answer}\n{senderDeviceId}\n{winNonce}\n{macNonce}\n{sdp}`。
   trickle `candidate` `{candidate, mid, signature}` の署名対象は
   `...\ncandidate\n{senderDeviceId}\n{winNonce}\n{macNonce}\n{mid}\n{candidate}`
5. DTLSフィンガープリント（SDP `a=fingerprint:sha-256`、コロン除去・大文字化が正規形）は
   ペアリング直後の初回offer/answerで固定保存し、以後不一致は切断する。
   DTLS証明書は自己署名EC P-256を永続化する（Mac: Keychain、Windows: DPAPI保存。
   PEMはlibdatachannelのファイルパス要求のため接続時に実体化）
6. 未ペアリング・署名不正・フィンガープリント不一致・認証情報のない旧版は
   `error` を返して切断する。Windowsは認証失敗時に自動再接続しない

## 入力ペイロード（M2確定）

共通ヘッダ `[type:u16 LE][version:u8=1][flags:u8]` の後に続く。
未知type・未知version・短いデータは無視する。末尾の余分バイトも無視（前方互換）。

| type | ペイロード |
|---|---|
| 0x0005 heartbeat | なし |
| 0x0006 release-all | なし |
| 0x0010 key | `[hidUsage:u16][down:u8][modifiers:u8]` modifiersビット: 0=Shift,1=Ctrl,2=Option(Alt),3=Command(Win),4=右Shift,5=右Ctrl,6=右Option,7=右Command。汎用ビットは左右どちらかで立ち、右ビットは右押下時に加えて立つ。修飾キー自身も適用後状態で送る |
| 0x0011 button | `[button:u8][down:u8][x:u16][y:u16]` button: 0=left,1=right,2=middle,3=back,4=forward。座標は正規化0–65535 |
| 0x0012 wheel | `[deltaX:i16][deltaY:i16][x:u16][y:u16][flags:u8]` deltaは1/120行単位、正=上/右（Windows規約）。flags bit0=ピクセル単位。Mac側は同符号で注入 (1ノッチ=3行)。ナチュラルスクロール設定は合成イベントに適用されない |
| 0x0013 move | `[seq:u32][x:u16][y:u16][buttons:u8]` buttonsは押下中ボタンのbitmask。seqは巡回比較で古い移動を破棄 |

座標はレターボックス表示矩形内を0–65535に正規化し、矩形外は端にクランプする。
キー対応表は `keymap.json` が正本で、`tools/keymap-gen/generate.py` が
Swift（HID→CGKeyCode）とC#（scancode+extended→HID）の表を生成する。

## クリップボード/ファイル転送ペイロード（段階A確定、2026-12-17）

共通ヘッダ `[type:u16 LE][version:u8=1][flags:u8]` の後に続く。
テキスト/画像は `clipboard`、ファイルは `file` チャネル（どちらも信頼・順序保証）。
転送順序は Begin → (FileBegin → Chunk* → FileEnd)* → End。
テキスト/画像は FileBegin/FileEnd なしで Chunk を直接送る。
送信側は `bufferedAmount` が1MiBを超えている間待つ（バックプレッシャ）。
受信側は1割ごとに Progress を返す。異常時は Abort。

| type | ペイロード |
|---|---|
| 0x0020 Begin | `[transferId:u32][kind:u8][fileCount:u16][totalSize:u64]` kind: 1=テキスト(UTF-8), 2=画像(PNG), 3=ファイル群 |
| 0x0021 FileBegin | `[transferId:u32][index:u16][size:u64][nameLen:u16][name:utf8]` |
| 0x0022 Chunk | `[transferId:u32][seq:u32][data...]` data最大64KiB、seqはファイル内（テキスト/画像は転送内）で0から |
| 0x0023 FileEnd | `[transferId:u32][index:u16][sha256:32]` |
| 0x0024 End | `[transferId:u32][sha256:32]` テキスト/画像は全体のハッシュ、ファイル群は検証済みのためゼロ |
| 0x0025 Abort | `[transferId:u32][reason:u8]` |
| 0x0026 Progress | `[transferId:u32][received:u64]` 受信側→送信側 |
| 0x0027 DropTarget | `[transferId:u32][x:u16][y:u16]` 段階B。Beginの前にfileチャネルで送る。座標は対象ディスプレイ正規化0–65535。受信側は完了後ドロップ位置のアプリへ渡す（前面化+クリック+貼り付け、失敗時はFinder/Explorerで表示。ペーストボード反映は常に行う） |

上限: テキスト10MiB、画像50MiB、単一ファイル512MiB、合計1GiB、ファイル数100、名前512バイト。
受信側は上限・宣言サイズ・チャンク順序・SHA-256を検証し、不正なら破棄する。
ファイル名はサニタイズ（パス区切り・親参照・制御文字・Windows予約名を除去）し、
固定ステージング（Mac: `~/Library/Application Support/DeskBridge/Staging/`、
Windows: `%LocalAppData%\DeskBridge\Staging\`、転送ごとのIDフォルダは作らない）で受け、
完了後に最終保存先へ移動して保存（同名衝突時はリネーム）。Macの保存先はドロップ先
フォルダ（Finderウィンドウ／デスクトップ）が特定できればそこ、無ければ `~/Downloads`。
Windowsの保存先はダウンロードフォルダ。
完了後にファイルURL/ファイル一覧をペーストボード/クリップボードへ載せる。
フォルダは対象外（ファイルのみ）。自分が反映した内容の再送は
changeCount/シーケンス番号と内容署名で抑止する。
