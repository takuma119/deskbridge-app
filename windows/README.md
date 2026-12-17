# Windows クライアント（C# / .NET）

libdatachannel 経由で映像を受け、Media Foundation でデコードして D3D11 で描画する。
入力は Raw Input で取得して DataChannel で送る（M2）。
設計の正本は `../DESIGN.md`（特に §3 映像、§4 入力、§5 通信）。

- `DeskBridge.Client`: UI + 描画 + 接続 + 入力キャプチャ（発見・シグナリング・映像受信・デコード・描画・統計HUD・Raw Input）
- `DeskBridge.Core`: UI非依存のロジック（機能メッセージ、座標変換、キー対応、修飾キー状態）。テスト対象
- `DeskBridge.Tests`: Core の単体テスト

## ビルドと実行

前提: .NET 8 SDK、Windows x64。

```powershell
cd windows
dotnet build DeskBridge.Client -c Release
.\DeskBridge.Client\bin\Release\net8.0-windows\DeskBridge.Client.exe
# 起動直後に指定先へ自動接続（発見を飛ばす。統合テスト・将来の自動接続用）
.\DeskBridge.Client\bin\Release\net8.0-windows\DeskBridge.Client.exe --connect 192.168.1.50
```

初回起動時に Windows ファイアウォールの許可ダイアログが出たら許可する
（シグナリング TCP と ICE の UDP 受信に必要。スパイクDで Public プロファイルに
遮断された実績がある）。

### datachannel.dll の配置（リポジトリには入れない）

libdatachannel 公式プリビルド（MSVC x64）を使う。バージョンは Mac 側と揃えて
**v0.25.0** に固定する（スパイクDで疎通確認済みの版）。

1. <https://github.com/paullouisageneau/libdatachannel/releases> から
   v0.25.0 の Windows x64 向けプリビルド資産をダウンロードする
2. 展開して `datachannel.dll` を `windows/native/datachannel.dll` に置く
   （`windows/.gitignore` で除外済み。コミットしない）
3. `dotnet build` すると csproj が出力フォルダへコピーする

配置が無い場合は
ビルド時に警告が出て、実行時に接続できない（DLL未配置と表示される）。

## シグナリング仕様

Mac 側エージェントとこの仕様で合わせる。M3 でPINペアリング＋署名検証＋
DTLSフィンガープリント固定を実装（詳細は protocol/SPEC.md「シグナリング認証」）。
初回接続時は Mac 画面の6桁PINを入力するダイアログが出る。以後は自動接続。
長期鍵・DTLS証明書・ペアリング相手は DPAPI 暗号化した
`%LocalAppData%\DeskBridge\identity.dpapi` に保存する（平文ファイルに置かない）。
認証失敗（PINキャンセル含む）時は自動再接続しない。
映像・DataChannel 自体は DTLS/SRTP/SCTP で暗号化される。

### 発見（UDP 47101）

- Windows → ブロードキャスト `255.255.255.255:47101` へ JSON 1データグラム（長さ前置なし）:

  ```json
  {"type":"discover","app":"deskbridge","version":1,"name":"<PC名>"}
  ```

- Mac → 送信元へユニキャストで応答:

  ```json
  {"type":"announce","app":"deskbridge","version":1,"name":"<Mac名>","host":"<MacのLAN IP>","signalingPort":47100}
  ```

  `host` は省略可（省略時は応答の送信元IPを使う）。`signalingPort` 省略時は 47100。
  Windows 側は約1.5秒応答を集め、IPで重複排除してリスト表示する。
  発見できない場合は IP（または `IP:ポート`、ホスト名）の手動入力でも接続できる。
  接続成功した相手のIPは client-settings.json（LastKnownHost）に保存され、
  次回探索時はブロードキャストと並行してそのIPへユニキャストでも送る
  （ブロードキャストが届かない環境でも一覧に出るようにするため）。
- あわせて Bonjour/mDNS 探索も並行して行う。Mac 側は `_deskbridge._tcp`
  （ポート = シグナリング、TXT に name/version/protocol）を公開し、
  Windows 側は 224.0.0.251:5353 へ QU ビット付き PTR クエリを送って
  応答（PTR/SRV/TXT/A）をユニキャストで受ける。結果は UDP 発見と
  IP で重複排除して一覧に出す。
- 映像画面へファイルをドラッグ&ドロップすると、ドロップ位置付きで
  Macへ転送され、ドロップ先アプリへ貼り付けられる（段階B）。
  フォルダは中身のファイルへ展開される。

### 接続（TCP 47100）

Windows が Mac の TCP 47100 へ接続する。フレーミングは
**4バイト big-endian 長さ + UTF-8 JSON オブジェクト**（上限1MiB）。
未知の `type` と未知フィールドは無視すること（前方互換）。

| type | 方向 | フィールド | 意味 |
|---|---|---|---|
| `hello` | 両方向 | `app`, `version`, `role`, `name` | 接続直後に Windows が hello を送る。Mac は hello で応答し、続けて offer を送る（Mac=offerer） |
| `offer` | offerer → answerer | `sdp` | SDP offer（ICE候補を含む） |
| `answer` | answerer → offerer | `sdp` | SDP answer（ICE候補を含む） |
| `candidate` | 両方向 | `candidate`, `mid` | trickle ICE 候補。SDP内候補との重複は無害として無視してよい |
| `bye` | 両方向 | - | 切断通知。受信したらセッションを閉じる |
| `error` | 両方向 | `message` | エラー通知 |

役割と流れ（**Mac=offerer / Windows=answerer**。スパイクD実証構成を優先。
DESIGN §13決定ログ 2026-12-17）:

```text
Windows                                  Mac
  │ ── TCP接続 (47100) ───────────────→ │
  │ ── hello ─────────────────────────→ │
  │ ←── hello ───────────────────────── │
  │ ←── offer (映像 + control) ──────── │
  │ ── answer ────────────────────────→ │
  │ ←→ candidate (trickle、任意) ─────→ │
  │ ══ WebRTC (DTLS/SRTP/SCTP) ═════════ │
  │ ←══ H.264映像トラック (mid=video) ══ │
  │ ── bye ───────────────────────────→ │  切断時
```

- ICE は host 候補のみ（STUN/TURN なし）。両側とも `disableAutoNegotiation=true` で、
  ICE gathering 完了後に候補入り SDP を送る（残り候補は `candidate` で trickle）。
- Windows は LAN IP を `bindAddress` に指定する（Tailscale 側候補を避けるため。スパイクD）。
  Mac 側も同様に LAN IP を指定すること。
- 映像トラック: `mid="video"`、H.264、payload type 96。Mac が offer に含めて作成し、
  H264RtpPacketizer → RtcpSrReporter → RtcpNackResponder → PliHandler → RembHandler →
  PacingHandler のチェーンで送信する。Windows 側の受信チェーンは
  RtcpReceivingSession → H264RtpDepacketizer
  （長スタートコード区切り Annex-B でフレームを受け取る）。
- DataChannel `control`（信頼・順序保証）は Mac が作成する。Windows は
  `{"type":"request-keyframe"}` で IDR を要求し、Mac から `video-config` / `stats` を受ける。
  配信画素数はツールバーでフルHD（1920×1200）/ 2K（2560×1600、既定）を選べ、
  選択はclient-settings.jsonに保存され、接続時と変更時に
  `{"type":"set-resolution",...}` でMacへ送る
  （mac/README.md の契約。M2 以降の入力・制御もここに足す。DESIGN §5.1）。
- IDR 要求は RTCP PLI（`rtcRequestKeyframe`）と control の `request-keyframe` を併送する。
  PLI 単独では Mac 側到達が観測されなかったため（M1実機確認で control 経由の到達を確認）。
  Windows は接続時・参照欠落時・映像停止時に最大500ms間隔で要求する。
  Mac 側は次フレームを IDR にすること（SPS/PPS を IDR に含める。解像度は SPS から読む）。

### 映像の扱い（Windows 側）

- 受信フレームは最新1枚のみ保持し、未デコード分を上書きしたら欠落として数え、
  次の IDR まで P フレームを捨てて PLI を要求する（DESIGN §3.3）。
- 150ms より古い P フレームも同様に捨てる（期限管理の初期値。M4 で調整）。
- デコードは MF 低遅延モード（`MF_LOW_LATENCY`。`CODECAPI_AVLowLatencyMode` は
  この MFT では非対応のため試行のみ）で D3D11 テクスチャへ直接出力し、
  VideoProcessor でレターボックス表示する。Present は vsync 待ちなし。
- 統計HUD（下部ステータスバー）: 表示fps / 受信fps / Mbps / drop累計（+区間増分）/
  デコードms（EMA）/ 解像度。drop は「上書き・期限切れ・IDR待ちで捨てたフレーム数」で、
  RTP パケット欠落そのものではない。

## 入力（M2）

接続後に映像をクリックすると入力キャプチャが始まり、映像外のクリック・
フォーカス喪失・切断で終了する（終了時は release-all を送信。押しっぱなし防止）。

- DataChannel は Mac=offerer が `control`（信頼）/ `input-event`（信頼）/
  `input-move`（非信頼・順序なし・maxRetransmits=0）を作成し、Windows は
  受信したチャネルへ送信する。Windows が offerer になるフォールバック経路では
  Windows 側が同じ構成で作成する。
- メッセージ形式: `[type:u16 LE][version:u8=1][flags:u8][payload]`。
  `0x0005` heartbeat（control、1秒間隔）/ `0x0006` release-all（input-event）/
  `0x0010` key `[hidUsage:u16][down:u8][modifiers:u8]` /
  `0x0011` button `[button:u8][down:u8][x:u16][y:u16]` /
  `0x0012` wheel `[deltaX:i16][deltaY:i16][x:u16][y:u16][flags:u8]` /
  `0x0013` move `[seq:u32][x:u16][y:u16][buttons:u8]`。
  座標は表示領域（レターボックス矩形）基準の正規化座標 0〜65535。
  実装は `DeskBridge.Core/InputMessages.cs`（単体テストあり）。
- modifiers バイト: bit0=Shift, 1=Ctrl, 2=Option(Alt), 3=Command(Win),
  4=右Shift, 5=右Ctrl, 6=右Option, 7=右Command。汎用ビットは左右どちらかで立ち、
  右ビットは右押下時に加えて立つ。
- キーは Windows スキャンコード（+E0/E1）→ HID Usage 変換（物理位置ベース、US配列）。
  対応表は `protocol/keymap.json` から生成された `DeskBridge.Core/Keymap.Generated.cs`
  を `HidKeymap` が引く（Pause の E1 のみラッパで補完）。キーリピートはそのまま転送する。
- マウス移動は約111Hz（9ms間隔）に間引き、落とした最新位置はタイマーで追送する。
  ボタン/ホイール/キーは即時送信。ホイールは Windows のデルタ（120=1ノッチ、
  正=上/右）をそのまま送る（1/120行単位。ノッチあたりの行数換算はMac側）。
- キーボードはキャプチャ中（映像フォーカス中）のみ低レベルフック
  （`WH_KEYBOARD_LL`）と Raw Input の二重経路で取得し、原則すべてのキーを
  Windows 側で抑止して Mac へ送る（同一キーの近接重複は抑止。フックが
  無言で外れても Raw Input 経路で送信継続）。CapsLock は Windows 本体で
  反転せず、Windowsキー単体・Win+矢印・Alt+Tab・Ctrl+Esc 等も Mac へ届く。
  PowerToys Keyboard Manager の単キー再マップ由来（`dwExtraInfo=0x11`）の
  CapsLock/英数（VK 0xF0）と付随 Shift は、合成イベントでも抑止して物理
  CapsLock として Mac へ送る。それ以外の合成注入（他アプリの `SendInput`）
  は通す。解除は映像外クリックか Ctrl+Alt+Shift+Esc。Alt+F4 は緊急脱出
  として通す（Mac へは送らない）。Ctrl+Alt+Del は奪えない。
  メディアキー/Fn は対象外。
- 注意: 低レベルキーボードフックはキーロガーに似た挙動のため、セキュリティ
  ソフトに誤検知・警告される場合がある。フックはキャプチャ中のみ設置し、
  フォーカス喪失・切断・終了で必ず解除する。キー内容の記録・保存はしない。

## 残課題（M2 時点）

- Mac 側との実接続・映像表示は確認済み（docs/m1-verification-2026-12-17.md）。
  PLI 単独の到達は未観測のため control 併送を継続する
- 対話セッションでの present 実表示遅延の測定（スパイクBの残課題）
- 色空間（BT.601/709、limited/full）の確認。現状 VideoProcessor 既定変換
- ソフトウェアデコード（DXGI サーフェスでない出力）へのフォールバック未実装
- ~~自動再接続、ペアリング（M3）、適応ビットレート（M4）~~ 実装済み
- 入力の実機確認（Mac側注入との結合、Cmdショートカット・ドラッグ・スクロール量の体感調整）
- 低レベルフックによるキー抑止の実機確認（CapsLock反転なし、Win+矢印、解除ショートカット）
