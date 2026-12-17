using System.Buffers.Binary;
using System.Text;

namespace DeskBridge.Core;

/// <summary>クリップボード内容の種別（protocol/SPEC.md 段階A）。</summary>
public enum ClipboardKind : byte
{
    Text = 1,
    ImagePng = 2,
    Files = 3,
}

/// <summary>
/// クリップボード/ファイル転送メッセージ（protocol/SPEC.md）。
/// チャネル: Text/ImagePng は clipboard、Files は file（どちらも信頼・順序保証）。
/// 共通ヘッダ [type:u16 LE][version:u8=1][flags:u8] の後に続く。
/// 転送は Begin → (FileBegin → Chunk* → FileEnd)* → End の順。
/// Text/ImagePng は FileBegin/FileEnd なしで Chunk を直接送る。
/// </summary>
public static class ClipboardMessages
{
    public const ushort TypeBegin = 0x0020;
    public const ushort TypeFileBegin = 0x0021;
    public const ushort TypeChunk = 0x0022;
    public const ushort TypeFileEnd = 0x0023;
    public const ushort TypeEnd = 0x0024;
    public const ushort TypeAbort = 0x0025;
    public const ushort TypeProgress = 0x0026;
    public const ushort TypeDropTarget = 0x0027;
    private const byte Version = 1;

    /// <summary>1チャンクの最大データ量。SCTP最大メッセージより十分小さくする。</summary>
    public const int MaxChunkBytes = 64 * 1024;
    public const long MaxTextBytes = 10L * 1024 * 1024;
    public const long MaxImageBytes = 50L * 1024 * 1024;
    public const long MaxFileBytes = 512L * 1024 * 1024;
    public const long MaxTotalFileBytes = 1024L * 1024 * 1024;
    public const int MaxFileCount = 100;
    public const int MaxNameBytes = 512;

    public static long LimitFor(ClipboardKind kind) => kind switch
    {
        ClipboardKind.Text => MaxTextBytes,
        ClipboardKind.ImagePng => MaxImageBytes,
        ClipboardKind.Files => MaxTotalFileBytes,
        _ => 0,
    };

    private static byte[] Header(ushort type, int payloadLength)
    {
        var bytes = new byte[4 + payloadLength];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, type);
        bytes[2] = Version;
        return bytes;
    }

    /// <summary>Begin: [transferId:u32][kind:u8][fileCount:u16][totalSize:u64]</summary>
    public static byte[] SerializeBegin(uint transferId, ClipboardKind kind, int fileCount, long totalSize)
    {
        byte[] bytes = Header(TypeBegin, 4 + 1 + 2 + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        bytes[8] = (byte)kind;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(9), (ushort)fileCount);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(11), (ulong)totalSize);
        return bytes;
    }

    /// <summary>FileBegin: [transferId:u32][index:u16][size:u64][nameLen:u16][name:utf8]</summary>
    public static byte[] SerializeFileBegin(uint transferId, int index, long size, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] bytes = Header(TypeFileBegin, 4 + 2 + 8 + 2 + nameBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)index);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(10), (ulong)size);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), (ushort)nameBytes.Length);
        nameBytes.CopyTo(bytes, 20);
        return bytes;
    }

    /// <summary>Chunk: [transferId:u32][seq:u32][data...]</summary>
    public static byte[] SerializeChunk(uint transferId, uint seq, ReadOnlySpan<byte> data)
    {
        byte[] bytes = Header(TypeChunk, 4 + 4 + data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), seq);
        data.CopyTo(bytes.AsSpan(12));
        return bytes;
    }

    /// <summary>FileEnd: [transferId:u32][index:u16][sha256:32]</summary>
    public static byte[] SerializeFileEnd(uint transferId, int index, ReadOnlySpan<byte> sha256)
    {
        byte[] bytes = Header(TypeFileEnd, 4 + 2 + 32);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)index);
        sha256[..32].CopyTo(bytes.AsSpan(10));
        return bytes;
    }

    /// <summary>End: [transferId:u32][sha256:32]（Filesでは全ファイル連結ではなく空ハッシュ可、検証はFileEnd単位）</summary>
    public static byte[] SerializeEnd(uint transferId, ReadOnlySpan<byte> sha256)
    {
        byte[] bytes = Header(TypeEnd, 4 + 32);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        sha256[..32].CopyTo(bytes.AsSpan(8));
        return bytes;
    }

    /// <summary>Abort: [transferId:u32][reason:u8]</summary>
    public static byte[] SerializeAbort(uint transferId, byte reason = 0)
    {
        byte[] bytes = Header(TypeAbort, 4 + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        bytes[8] = reason;
        return bytes;
    }

    /// <summary>Progress（受信側→送信側）: [transferId:u32][received:u64]</summary>
    public static byte[] SerializeProgress(uint transferId, long received)
    {
        byte[] bytes = Header(TypeProgress, 4 + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), (ulong)received);
        return bytes;
    }

    /// <summary>
    /// DropTarget（段階B、Beginの前にfileチャネルで送る）:
    /// [transferId:u32][x:u16][y:u16] 座標は対象ディスプレイ正規化0–65535。
    /// 受信側は転送完了後、ドロップ位置のアプリへ渡す（貼り付け/表示）。
    /// </summary>
    public static byte[] SerializeDropTarget(uint transferId, ushort x, ushort y)
    {
        byte[] bytes = Header(TypeDropTarget, 4 + 2 + 2);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), transferId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), x);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), y);
        return bytes;
    }

    public static bool TryParse(byte[] bytes, out ClipboardMessage? message)
    {
        message = null;
        if (bytes.Length < 4 || bytes[2] != Version)
            return false;
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        ReadOnlySpan<byte> p = bytes.AsSpan(4);
        switch (type)
        {
            case TypeBegin:
                if (p.Length < 15) return false;
                var kind = (ClipboardKind)p[4];
                if (!Enum.IsDefined(kind)) return false;
                message = new ClipboardBeginMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p), kind,
                    BinaryPrimitives.ReadUInt16LittleEndian(p[5..]),
                    (long)BinaryPrimitives.ReadUInt64LittleEndian(p[7..]));
                return true;
            case TypeFileBegin:
                if (p.Length < 16) return false;
                int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(p[14..]);
                if (nameLen > MaxNameBytes || p.Length < 16 + nameLen) return false;
                message = new ClipboardFileBeginMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p),
                    BinaryPrimitives.ReadUInt16LittleEndian(p[4..]),
                    (long)BinaryPrimitives.ReadUInt64LittleEndian(p[6..]),
                    Encoding.UTF8.GetString(p.Slice(16, nameLen)));
                return true;
            case TypeChunk:
                if (p.Length < 8 || p.Length - 8 > MaxChunkBytes) return false;
                message = new ClipboardChunkMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p),
                    BinaryPrimitives.ReadUInt32LittleEndian(p[4..]),
                    p[8..].ToArray());
                return true;
            case TypeFileEnd:
                if (p.Length < 38) return false;
                message = new ClipboardFileEndMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p),
                    BinaryPrimitives.ReadUInt16LittleEndian(p[4..]),
                    p.Slice(6, 32).ToArray());
                return true;
            case TypeEnd:
                if (p.Length < 36) return false;
                message = new ClipboardEndMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p), p.Slice(4, 32).ToArray());
                return true;
            case TypeAbort:
                if (p.Length < 5) return false;
                message = new ClipboardAbortMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p), p[4]);
                return true;
            case TypeProgress:
                if (p.Length < 12) return false;
                message = new ClipboardProgressMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p),
                    (long)BinaryPrimitives.ReadUInt64LittleEndian(p[4..]));
                return true;
            case TypeDropTarget:
                if (p.Length < 8) return false;
                message = new ClipboardDropTargetMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(p),
                    BinaryPrimitives.ReadUInt16LittleEndian(p[4..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(p[6..]));
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// 受信ファイル名のサニタイズ。パス区切り・親参照・制御文字を除去し、
    /// ベース名だけを返す。空になる場合は "file"。
    /// </summary>
    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "file";
        string baseName = name.Replace('\\', '/');
        int slash = baseName.LastIndexOf('/');
        if (slash >= 0)
            baseName = baseName[(slash + 1)..];
        var chars = baseName.Where(c => c >= 0x20 && c != 0x7f
            && !"<>:\"|?*".Contains(c)).ToArray();
        string cleaned = new string(chars).Trim().Trim('.');
        if (cleaned.Length == 0 || cleaned is "." or "..")
            return "file";
        // Windows予約名を避ける
        string stem = Path.GetFileNameWithoutExtension(cleaned).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT"))
                && char.IsDigit(stem[3])))
            cleaned = "_" + cleaned;
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }

    /// <summary>同名衝突時に "name (1).ext" 形式で空き名を作る。</summary>
    public static string UniqueFileName(string directory, string fileName)
    {
        string candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
            return candidate;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; ; i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }
}

public abstract record ClipboardMessage(ushort Type, uint TransferId);
public sealed record ClipboardBeginMessage(uint TransferId, ClipboardKind Kind, int FileCount, long TotalSize)
    : ClipboardMessage(ClipboardMessages.TypeBegin, TransferId);
public sealed record ClipboardFileBeginMessage(uint TransferId, int Index, long Size, string Name)
    : ClipboardMessage(ClipboardMessages.TypeFileBegin, TransferId);
public sealed record ClipboardChunkMessage(uint TransferId, uint Seq, byte[] Data)
    : ClipboardMessage(ClipboardMessages.TypeChunk, TransferId);
public sealed record ClipboardFileEndMessage(uint TransferId, int Index, byte[] Sha256)
    : ClipboardMessage(ClipboardMessages.TypeFileEnd, TransferId);
public sealed record ClipboardEndMessage(uint TransferId, byte[] Sha256)
    : ClipboardMessage(ClipboardMessages.TypeEnd, TransferId);
public sealed record ClipboardAbortMessage(uint TransferId, byte Reason)
    : ClipboardMessage(ClipboardMessages.TypeAbort, TransferId);
public sealed record ClipboardProgressMessage(uint TransferId, long Received)
    : ClipboardMessage(ClipboardMessages.TypeProgress, TransferId);
public sealed record ClipboardDropTargetMessage(uint TransferId, ushort X, ushort Y)
    : ClipboardMessage(ClipboardMessages.TypeDropTarget, TransferId);
