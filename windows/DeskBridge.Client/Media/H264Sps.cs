namespace DeskBridge.Client.Media;

/// <summary>
/// Annex-B ストリームのNAL走査とSPSからの解像度取得。
/// デコーダの入力メディアタイプに実解像度（1920x1200 / 2560x1600）を
/// 最初から渡すために使う。読めなければ呼び出し側が既定値＋ストリーム変更で追従する。
/// </summary>
internal static class H264Sps
{
    /// <summary>NAL種別が含まれるか（スタートコードは長短どちらも可）。</summary>
    public static bool ContainsNalType(ReadOnlySpan<byte> annexB, int nalType)
    {
        foreach ((int offset, int headerLength, int _) in EnumerateNals(annexB))
        {
            if ((annexB[offset + headerLength] & 0x1F) == nalType)
                return true;
        }
        return false;
    }

    /// <summary>SPS (NAL type 7) があれば表示解像度を返す。</summary>
    public static bool TryGetResolution(ReadOnlySpan<byte> annexB, out int width, out int height)
    {
        width = 0;
        height = 0;
        foreach ((int offset, int headerLength, int length) in EnumerateNals(annexB))
        {
            int header = offset + headerLength;
            if ((annexB[header] & 0x1F) != 7) continue;
            return TryParseSps(annexB.Slice(header + 1, length - headerLength - 1), out width, out height);
        }
        return false;
    }

    /// <summary>(スタートコード開始位置, スタートコード長, NAL全体長) を列挙する。</summary>
    private static List<(int Offset, int HeaderLength, int Length)> EnumerateNals(ReadOnlySpan<byte> data)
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
            else if (i + 4 <= data.Length && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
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
            // NALヘッダ1バイトが無い断片は除く
            if (end - starts[k].Offset > starts[k].HeaderLength)
                nals.Add((starts[k].Offset, starts[k].HeaderLength, end - starts[k].Offset));
        }
        return nals;
    }

    private static bool TryParseSps(ReadOnlySpan<byte> rbspWithEmulation, out int width, out int height)
    {
        width = 0;
        height = 0;
        // emulation prevention (00 00 03) を除去
        var rbsp = new List<byte>(rbspWithEmulation.Length);
        int zeros = 0;
        foreach (byte b in rbspWithEmulation)
        {
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            rbsp.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }

        var reader = new BitReader(rbsp.ToArray());
        try
        {
            int profileIdc = reader.ReadBits(8);
            reader.ReadBits(8); // constraint flags + reserved
            reader.ReadBits(8); // level_idc
            reader.ReadExpGolomb(); // seq_parameter_set_id

            int chromaFormatIdc = 1;
            if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128
                or 138 or 139 or 134 or 135)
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

            reader.ReadExpGolomb(); // log2_max_frame_num_minus4
            int pocType = reader.ReadExpGolomb();
            if (pocType == 0)
            {
                reader.ReadExpGolomb(); // log2_max_pic_order_cnt_lsb_minus4
            }
            else if (pocType == 1)
            {
                reader.ReadBit();       // delta_pic_order_always_zero_flag
                reader.ReadSignedExpGolomb(); // offset_for_non_ref_pic
                reader.ReadSignedExpGolomb(); // offset_for_top_to_bottom_field
                int cycle = reader.ReadExpGolomb();
                for (int k = 0; k < cycle; k++)
                    reader.ReadSignedExpGolomb();
            }

            reader.ReadExpGolomb(); // max_num_ref_frames
            reader.ReadBit();       // gaps_in_frame_num_value_allowed_flag
            int widthMbsMinus1 = reader.ReadExpGolomb();
            int heightMapUnitsMinus1 = reader.ReadExpGolomb();
            int frameMbsOnly = reader.ReadBit();
            if (frameMbsOnly == 0)
                reader.ReadBit();   // mb_adaptive_frame_field_flag
            reader.ReadBit();       // direct_8x8_inference_flag

            int cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
            if (reader.ReadBit() == 1) // frame_cropping_flag
            {
                cropLeft = reader.ReadExpGolomb();
                cropRight = reader.ReadExpGolomb();
                cropTop = reader.ReadExpGolomb();
                cropBottom = reader.ReadExpGolomb();
            }

            // 4:2:0 前提のクロップ単位（VideoToolbox出力は4:2:0）
            int cropUnitX = chromaFormatIdc == 0 ? 1 : 2;
            int cropUnitY = (chromaFormatIdc == 0 ? 1 : 2) * (2 - frameMbsOnly);
            width = (widthMbsMinus1 + 1) * 16 - (cropLeft + cropRight) * cropUnitX;
            height = (2 - frameMbsOnly) * (heightMapUnitsMinus1 + 1) * 16
                     - (cropTop + cropBottom) * cropUnitY;
            return width > 0 && height > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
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
                throw new InvalidOperationException("SPSが短すぎます");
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
            return (1 << leadingZeros) - 1 + (leadingZeros > 0 ? ReadBits(leadingZeros) : 0);
        }

        public int ReadSignedExpGolomb()
        {
            int codeNum = ReadExpGolomb();
            return (codeNum & 1) == 1 ? (codeNum + 1) / 2 : -(codeNum / 2);
        }
    }
}
