#!/usr/bin/env python3
"""protocol/keymap.json から Swift / C# のキー対応表を生成する。

正本は protocol/keymap.json (HID Usage を正規形とする)。
生成物は手で編集しない。keymap.json を変えたら本スクリプトを再実行する。

使い方:
    python3 tools/keymap-gen/generate.py [--check]

生成先:
    mac/Sources/DeskBridgeMac/Input/Keymap.Generated.swift
        HID Usage -> macOS CGKeyCode (+ キー名)
    windows/DeskBridge.Core/Keymap.Generated.cs
        Windows Set 1 scancode (+extended) -> HID Usage (+ キー名、逆引き)

--check: 生成せず、既存の生成物が最新かどうかだけ検証する (古ければ exit 1)。
"""

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
KEYMAP_JSON = ROOT / "protocol" / "keymap.json"
SWIFT_OUT = ROOT / "mac" / "Sources" / "DeskBridgeMac" / "Input" / "Keymap.Generated.swift"
CSHARP_OUT = ROOT / "windows" / "DeskBridge.Core" / "Keymap.Generated.cs"

HEADER = "自動生成ファイル。手で編集しないこと。\n正本: protocol/keymap.json / 生成: tools/keymap-gen/generate.py"


def parse_hex(value):
    """'0x1E' 形式または null を int / None にする。"""
    if value is None:
        return None
    return int(value, 16)


def load_keys():
    doc = json.loads(KEYMAP_JSON.read_text(encoding="utf-8"))
    keys = []
    for entry in doc["keys"]:
        keys.append(
            {
                "hid": parse_hex(entry["hid"]),
                "name": entry["name"],
                "scancode": parse_hex(entry.get("windowsScancode")),
                "extended": bool(entry.get("windowsExtended", False)),
                "mac": parse_hex(entry.get("macKeyCode")),
            }
        )
    validate(keys)
    return keys


def validate(keys):
    def check_duplicates(values, label):
        seen = {}
        for value, name in values:
            if value in seen:
                raise SystemExit(
                    f"keymap.json: {label} が重複: {value!r} ({seen[value]} / {name})"
                )
            seen[value] = name

    check_duplicates([(k["hid"], k["name"]) for k in keys], "hid")
    check_duplicates([(k["name"], k["name"]) for k in keys], "name")
    check_duplicates(
        [((k["scancode"], k["extended"]), k["name"]) for k in keys if k["scancode"] is not None],
        "(windowsScancode, windowsExtended)",
    )
    check_duplicates(
        [(k["mac"], k["name"]) for k in keys if k["mac"] is not None], "macKeyCode"
    )
    for k in keys:
        if not 0 <= k["hid"] <= 0xFFFF:
            raise SystemExit(f"keymap.json: hid が範囲外: {k['name']}")


def generate_swift(keys):
    lines = [
        "// " + HEADER.replace("\n", "\n// "),
        "",
        "/// HID Usage (Page 0x07) -> macOS CGKeyCode の対応表 (US配列)。",
        "enum Keymap {",
        "    /// HID Usage -> CGKeyCode。対応キーがない HID は含まれない。",
        "    static let macKeyCodeByHid: [UInt16: UInt16] = [",
    ]
    for k in keys:
        if k["mac"] is None:
            continue
        lines.append(
            f"        0x{k['hid']:02X}: 0x{k['mac']:02X},  // {k['name']}"
        )
    lines += [
        "    ]",
        "",
        "    /// HID Usage -> キー名 (ログ用)。",
        "    static let nameByHid: [UInt16: String] = [",
    ]
    for k in keys:
        lines.append(f'        0x{k["hid"]:02X}: "{k["name"]}",')
    lines += ["    ]", "}", ""]
    return "\n".join(lines)


def generate_csharp(keys):
    lines = [
        "// " + HEADER.replace("\n", "\n// "),
        "",
        "namespace DeskBridge.Core;",
        "",
        "/// <summary>",
        "/// Windows Set 1 scancode -> HID Usage (Page 0x07) の対応表 (US配列)。",
        "/// キーは (extended ? 0x100 : 0) | scancode。extended は E0 プレフィックス。",
        "/// </summary>",
        "public static class Keymap",
        "{",
        "    /// <summary>(extended ビット込み) scancode -> HID Usage。</summary>",
        "    public static readonly IReadOnlyDictionary<int, ushort> HidByScancode =",
        "        new Dictionary<int, ushort>",
        "        {",
    ]
    for k in keys:
        if k["scancode"] is None:
            continue
        combined = (0x100 if k["extended"] else 0) | k["scancode"]
        ext = " (extended)" if k["extended"] else ""
        lines.append(
            f"            [0x{combined:03X}] = 0x{k['hid']:02X}, // {k['name']}{ext}"
        )
    lines += [
        "        };",
        "",
        "    /// <summary>HID Usage -> (extended ビット込み) scancode。対応がないキーは含まれない。</summary>",
        "    public static readonly IReadOnlyDictionary<ushort, int> ScancodeByHid =",
        "        new Dictionary<ushort, int>",
        "        {",
    ]
    for k in keys:
        if k["scancode"] is None:
            continue
        combined = (0x100 if k["extended"] else 0) | k["scancode"]
        lines.append(f"            [0x{k['hid']:02X}] = 0x{combined:03X}, // {k['name']}")
    lines += [
        "        };",
        "",
        "    /// <summary>HID Usage -> キー名 (ログ用)。</summary>",
        "    public static readonly IReadOnlyDictionary<ushort, string> NameByHid =",
        "        new Dictionary<ushort, string>",
        "        {",
    ]
    for k in keys:
        lines.append(f'            [0x{k["hid"]:02X}] = "{k["name"]}",')
    lines += ["        };", "}", ""]
    return "\n".join(lines)


def main():
    check_only = "--check" in sys.argv[1:]
    keys = load_keys()
    outputs = [(SWIFT_OUT, generate_swift(keys)), (CSHARP_OUT, generate_csharp(keys))]
    stale = []
    for path, content in outputs:
        current = path.read_text(encoding="utf-8") if path.exists() else None
        if current == content:
            print(f"最新: {path.relative_to(ROOT)}")
        elif check_only:
            stale.append(path)
            print(f"古い: {path.relative_to(ROOT)}")
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content, encoding="utf-8")
            print(f"生成: {path.relative_to(ROOT)} ({len(keys)} キー)")
    if stale:
        print("generate.py を実行して生成物を更新してください", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
