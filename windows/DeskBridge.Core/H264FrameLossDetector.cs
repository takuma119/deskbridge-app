namespace DeskBridge.Core;

/// <summary>
/// H.264スライスヘッダのframe_num欠番からフレーム欠落（パケットロスで
/// アクセスユニットごと落ちた場合）を即時検知する。
///
/// 従来は欠落に気づくのが約1秒間隔の受信統計経由で、参照フレームが
/// 壊れたPフレームをデコーダのエラー隠蔽で表示し続け、崩れが長く
/// 残った。frame_numは参照フレームごとに+1されるため、欠番があれば
/// そのフレーム到着時点で（統計を待たずに）IDR要求できる。
///
/// 前提: gaps_in_frame_num_value_allowed_flag=0（VideoToolbox出力）。
/// 1のストリームでは欠番が正当なため検知を無効化する。
/// 部分欠落（フレームの一部だけ届いた場合）はframe_numが連続するため
/// ここでは検知できない（デコード失敗・統計経由の従来経路が担う）。
/// </summary>
public sealed class H264FrameLossDetector
{
    private int _frameNumBits; // SPSのlog2_max_frame_num_minus4 + 4、0=未取得
    private int? _expectedFrameNum;
    private bool _gapsAllowed;

    public void Reset()
    {
        _frameNumBits = 0;
        _expectedFrameNum = null;
        _gapsAllowed = false;
    }

    /// <summary>
    /// フレーム（Annex-Bアクセスユニット）を観測する。
    /// 欠落を検知したらtrue（このフレームは参照が壊れている）。
    /// IDRでは基準を張り直してfalseを返す。
    /// </summary>
    public bool Observe(ReadOnlySpan<byte> annexB)
    {
        int? frameNum = null;
        bool isIdr = false;
        foreach ((int offset, int headerLength, int length) in EnumerateNals(annexB))
        {
            int header = offset + headerLength;
            int nalType = annexB[header] & 0x1F;
            ReadOnlySpan<byte> rbsp = annexB.Slice(
                header + 1, length - headerLength - 1);
            if (nalType == 7)
            {
                if (TryParseSps(rbsp, out int bits, out bool gapsAllowed))
                {
                    _frameNumBits = bits;
                    _gapsAllowed = gapsAllowed;
                }
            }
            else if ((nalType == 1 || nalType == 5) && frameNum is null)
            {
                isIdr = nalType == 5;
                frameNum = TryParseSliceFrameNum(rbsp, _frameNumBits);
            }
        }

        if (frameNum is not int num || _frameNumBits <= 0 || _gapsAllowed)
            return false;

        int modulus = 1 << _frameNumBits;
        int next = (num + 1) % modulus;
        if (isIdr || _expectedFrameNum is null)
        {
            // IDRは参照を張り直す。初回は基準が無いので欠落とは言えない
            _expectedFrameNum = next;
            return false;
        }
        if (num == _expectedFrameNum.Value)
        {
            _expectedFrameNum = next;
            return false;
        }
        // 直前フレームの重複到着は欠落ではない（基準も進めない）
        int previous = (_expectedFrameNum.Value - 1 + modulus) % modulus;
        if (num == previous)
            return false;

        // 欠番: 欠けたフレームを参照するこのフレームは壊れている。
        // 基準はこのフレームへ進め、同じ欠落で繰り返し発火しない
        // （IDR待ち中の再要求はパイプライン側が間引き付きで行う）。
        _expectedFrameNum = next;
        return true;
    }

    /// <summary>(スタートコード開始位置, スタートコード長, NAL全体長) を列挙する。</summary>
    private static List<(int Offset, int HeaderLength, int Length)> EnumerateNals(
        ReadOnlySpan<byte> data)
    {
        var starts = new List<(int Offset, int HeaderLength)>();
        int i = 0;
        while (i + 3 < data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                starts.Add((i, 3));
                i += 3;
            }
            else if (i + 4 <= data.Length && data[i] == 0 && data[i + 1] == 0
                     && data[i + 2] == 0 && data[i + 3] == 1)
            {
                starts.Add((i, 4));
                i += 4;
            }
            else
            {
                i++;
            }
        }

        var nals = new List<(int, int, int)>(starts.Count);
        for (int k = 0; k < starts.Count; k++)
        {
            int end = k + 1 < starts.Count ? starts[k + 1].Offset : data.Length;
            if (end - starts[k].Offset > starts[k].HeaderLength)
                nals.Add((starts[k].Offset, starts[k].HeaderLength,
                    end - starts[k].Offset));
        }
        return nals;
    }

    /// <summary>
    /// SPSからframe_numのビット数とgaps許容フラグだけ読む
    /// （解像度取得はClient側H264Spsが担う）。
    /// </summary>
    private static bool TryParseSps(
        ReadOnlySpan<byte> rbspWithEmulation, out int frameNumBits,
        out bool gapsAllowed)
    {
        frameNumBits = 0;
        gapsAllowed = false;
        var reader = new BitReader(RemoveEmulationPrevention(rbspWithEmulation));
        try
        {
            int profileIdc = reader.ReadBits(8);
            reader.ReadBits(8); // constraint flags + reserved
            reader.ReadBits(8); // level_idc
            reader.ReadExpGolomb(); // seq_parameter_set_id

            int chromaFormatIdc = 1;
            if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118
                or 128 or 138 or 139 or 134 or 135)
            {
                chromaFormatIdc = reader.ReadExpGolomb();
                if (chromaFormatIdc == 3)
                    reader.ReadBit(); // separate_colour_plane_flag
                reader.ReadExpGolomb(); // bit_depth_luma_minus8
                reader.ReadExpGolomb(); // bit_depth_chroma_minus8
                reader.ReadBit();       // qpprime_y_zero_transform_bypass_flag
                if (reader.ReadBit() == 1) // seq_scaling_matrix_present_flag
                {
                    int count = chromaFormatIdc != 3 ? 8 : 12;
                    for (int list = 0; list < count; list++)
                    {
                        if (reader.ReadBit() == 0) continue;
                        int size = list < 6 ? 16 : 64;
                        int lastScale = 8, nextScale = 8;
                        for (int j = 0; j < size; j++)
                        {
                            if (nextScale != 0)
                            {
                                int delta = reader.ReadSignedExpGolomb();
                                nextScale = (lastScale + delta + 256) % 256;
                            }
                            lastScale = nextScale == 0 ? lastScale : nextScale;
                        }
                    }
                }
            }

            int log2MaxFrameNumMinus4 = reader.ReadExpGolomb();
            if (log2MaxFrameNumMinus4 > 12)
                return false; // frame_numは最大16bit
            frameNumBits = log2MaxFrameNumMinus4 + 4;

            int pocType = reader.ReadExpGolomb();
            if (pocType == 0)
            {
                reader.ReadExpGolomb(); // log2_max_pic_order_cnt_lsb_minus4
            }
            else if (pocType == 1)
            {
                reader.ReadBit(); // delta_pic_order_always_zero_flag
                reader.ReadSignedExpGolomb(); // offset_for_non_ref_pic
                reader.ReadSignedExpGolomb(); // offset_for_top_to_bottom_field
                int cycle = reader.ReadExpGolomb();
                for (int k = 0; k < cycle; k++)
                    reader.ReadSignedExpGolomb();
            }

            reader.ReadExpGolomb(); // max_num_ref_frames
            gapsAllowed = reader.ReadBit() == 1;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// スライスヘッダ先頭（first_mb_in_slice, slice_type,
    /// pic_parameter_set_id, frame_num）からframe_numを読む。
    /// separate_colour_plane_flag=1の場合はcolor_plane_idが挟まるが、
    /// VideoToolboxの4:2:0出力では立たないため対象外。
    /// </summary>
    private static int? TryParseSliceFrameNum(
        ReadOnlySpan<byte> rbspWithEmulation, int frameNumBits)
    {
        if (frameNumBits <= 0)
            return null; // SPS未受信（IDRより先にPが来た等）
        var reader = new BitReader(RemoveEmulationPrevention(rbspWithEmulation));
        try
        {
            reader.ReadExpGolomb(); // first_mb_in_slice
            reader.ReadExpGolomb(); // slice_type
            reader.ReadExpGolomb(); // pic_parameter_set_id
            return reader.ReadBits(frameNumBits);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> data)
    {
        var rbsp = new List<byte>(data.Length);
        int zeros = 0;
        foreach (byte b in data)
        {
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            rbsp.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return rbsp.ToArray();
    }

    private sealed class BitReader
    {
        private readonly byte[] _data;
        private int _bitPos;

        public BitReader(byte[] data) => _data = data;

        public int ReadBit()
        {
            int byteIndex = _bitPos / 8;
            if (byteIndex >= _data.Length)
                throw new InvalidOperationException("RBSPが短すぎます");
            int bit = (_data[byteIndex] >> (7 - _bitPos % 8)) & 1;
            _bitPos++;
            return bit;
        }

        public int ReadBits(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++)
                value = (value << 1) | ReadBit();
            return value;
        }

        public int ReadExpGolomb()
        {
            int leadingZeros = 0;
            while (ReadBit() == 0)
            {
                leadingZeros++;
                if (leadingZeros > 31)
                    throw new InvalidOperationException("Exp-Golombが不正です");
            }
            return (1 << leadingZeros) - 1
                + (leadingZeros > 0 ? ReadBits(leadingZeros) : 0);
        }

        public int ReadSignedExpGolomb()
        {
            int codeNum = ReadExpGolomb();
            return (codeNum & 1) == 1 ? (codeNum + 1) / 2 : -(codeNum / 2);
        }
    }
}
