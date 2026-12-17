# keymap-gen

`protocol/keymap.json` (正本、HID Usage を正規形とする US 配列対応表) から
Swift / C# のキー対応表コードを生成する。生成物は手で編集しない。

```bash
python3 tools/keymap-gen/generate.py          # 生成
python3 tools/keymap-gen/generate.py --check  # 生成物が最新か検証のみ
```

生成先:

- `mac/Sources/DeskBridgeMac/Input/Keymap.Generated.swift`
  (HID Usage → macOS CGKeyCode、キー名)
- `windows/DeskBridge.Core/Keymap.Generated.cs`
  (Windows Set 1 scancode + extended ビット `0x100` → HID Usage、逆引き、キー名)

`keymap.json` の `windowsScancode` / `macKeyCode` が `null` のキーは
その側の対応表に含まれない (例: Pause は Windows 側で単一 scancode
表現不可、Application は Mac 側に対応キーなし)。
