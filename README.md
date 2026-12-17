# DeskBridge

同じWi-Fi（LAN）内で、Macの画面をWindowsに表示し、Windowsのキーボード・マウスでそのまま操作できるアプリです。
映像・音声・入力・クリップボード・ファイル転送を一つのアプリで完結させます。

## できること

- Mac画面の表示と操作（キーボード / マウス / ホイール）
- Macの音声をWindowsで再生
- コピー＆ペーストの同期（テキスト / 画像 / ファイル）
- WindowsからMac画面へのファイルのドラッグ＆ドロップ
- クラムシェル対応（Macの蓋を閉じたまま使用、電源接続時）
- 回線状況に応じた画質の自動調整（適応ビットレート）
- 切断時の自動再接続
- 初回PINペアリングによる接続制限（ペアリング済み機器のみ接続可能）

## 必要なもの

- Mac: Apple Silicon / macOS 15以降
- Windows: Windows 11
- 両機が同じLANに接続されていること
- キーボードはUS配列を想定

## 使い方

1. MacでDeskBridgeエージェントを起動する（メニューバーに常駐します）
2. WindowsでDeskBridgeクライアントを起動する
3. 一覧からMacを選んで接続する（見つからない場合はIPアドレスを直接入力）
4. 初回のみ、Mac画面に表示される6桁PINをWindowsで入力する
5. 映像をクリックすると入力キャプチャが始まります。解除は映像外クリックか `Ctrl+Alt+Shift+Esc`

初回はMac側で画面収録とアクセシビリティの許可、Windows側でファイアウォールの許可が必要です。

### 主な操作

| 操作 | 方法 |
|---|---|
| 全画面 | ツールバーの全画面ボタン（キャプチャ中は `Ctrl+Alt+Shift+F`） |
| 入力ソース切替（英字/かな） | CapsLock短押し |
| タブ切替 | 水平スクロール（右=次、左=前。設定で変更可） |
| ファイル送信 | WindowsでコピーしてMacで `Cmd+V`、またはMac画面へドラッグ＆ドロップ |
| ファイル受信 | MacでコピーしてWindowsで `Ctrl+V` |

## ビルド

現時点ではソースからのビルドが必要です。

- Mac側: [mac/README.md](mac/README.md)
- Windows側: [windows/README.md](windows/README.md)

伝送基盤には [libdatachannel](https://github.com/paullouisageneau/libdatachannel)（WebRTC / MPL-2.0）を使っています。

## 構成

```text
deskbridge/
├─ mac/          # Mac側エージェント（Swift）
├─ windows/      # Windows側クライアント（C# / .NET）
├─ protocol/     # 通信仕様・キーマップ
├─ DESIGN.md     # 設計書
└─ third_party/  # 第三者コンポーネントのライセンス表示
```

## ライセンス

MIT License（[LICENSE](LICENSE)）。第三者コンポーネントのライセンス表示は `third_party/` を参照してください。
