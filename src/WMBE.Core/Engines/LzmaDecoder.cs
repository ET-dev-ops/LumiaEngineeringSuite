namespace Wmbe.Core.Engines;

/// <summary>
/// A self-contained LZMA ("lzma_alone") decoder for the compressed sections inside Lumia UEFI firmware
/// volumes: a 13-byte header (5 property bytes + a little-endian u64 uncompressed size) followed by the
/// LZMA range-coded stream. Reimplemented from the published LZMA format — no third-party code — so LES
/// can read the BootMgrApp.efi size that drives the custom-flash gap-fill estimate without shipping any
/// WPinternals binaries. Pure and unit-tested.
/// </summary>
public static class LzmaDecoder
{
    private const int NumStates = 12;
    private const int ModelTotalBits = 11;
    private const ushort ModelInit = 1 << (ModelTotalBits - 1); // 1024

    /// <summary>Decodes an lzma_alone stream (13-byte header) into a new byte array.</summary>
    public static byte[] Decompress(byte[] data, int offset = 0, int? length = null)
    {
        int available = length ?? data.Length - offset;
        if (available < 13) throw new InvalidDataException("LZMA stream is too short for its header.");
        byte prop = data[offset];
        if (prop >= 9 * 5 * 5) throw new InvalidDataException("Invalid LZMA properties byte.");
        int lc = prop % 9, rest = prop / 9, lp = rest % 5, pb = rest / 5;

        long outSize = BitConverter.ToInt64(data, offset + 5);
        if (outSize < 0 || outSize > int.MaxValue) throw new InvalidDataException("Unsupported LZMA output size.");
        var output = new byte[outSize];

        using var input = new MemoryStream(data, offset + 13, available - 13, writable: false);
        var decoder = new Decoder(input, lc, lp, pb);
        decoder.Decode(output);
        return output;
    }

    private sealed class Decoder
    {
        private readonly Stream _input;
        private readonly int _lc, _lp, _pb;
        private uint _range = 0xFFFFFFFF, _code;
        private int _state;
        private readonly uint[] _reps = new uint[4];

        private readonly ushort[] _isMatch = NewModel(NumStates * 16);
        private readonly ushort[] _isRep = NewModel(NumStates);
        private readonly ushort[] _isRepG0 = NewModel(NumStates);
        private readonly ushort[] _isRepG1 = NewModel(NumStates);
        private readonly ushort[] _isRepG2 = NewModel(NumStates);
        private readonly ushort[] _isRep0Long = NewModel(NumStates * 16);
        private readonly ushort[] _posSlot = NewModel(4 * 64);
        private readonly ushort[] _specPos = NewModel(115);
        private readonly ushort[] _align = NewModel(16);
        private readonly ushort[] _literal;
        private readonly ushort[] _lenChoice = NewModel(2), _repLenChoice = NewModel(2);
        private readonly ushort[] _lenLow = NewModel(16 * 8), _repLenLow = NewModel(16 * 8);
        private readonly ushort[] _lenMid = NewModel(16 * 8), _repLenMid = NewModel(16 * 8);
        private readonly ushort[] _lenHigh = NewModel(256), _repLenHigh = NewModel(256);

        public Decoder(Stream input, int lc, int lp, int pb)
        {
            _input = input; _lc = lc; _lp = lp; _pb = pb;
            _literal = NewModel(0x300 << (lc + lp));
            if (_input.ReadByte() != 0) throw new InvalidDataException("LZMA range coder init byte is not zero.");
            for (int i = 0; i < 4; i++) _code = (_code << 8) | (byte)_input.ReadByte();
        }

        private static ushort[] NewModel(int size)
        {
            var m = new ushort[size];
            Array.Fill(m, ModelInit);
            return m;
        }

        private int DecodeBit(ushort[] probs, int index)
        {
            ushort prob = probs[index];
            uint bound = (_range >> ModelTotalBits) * prob;
            int bit;
            if (_code < bound)
            {
                _range = bound;
                probs[index] = (ushort)(prob + ((1 << ModelTotalBits) - prob >> 5));
                bit = 0;
            }
            else
            {
                _range -= bound;
                _code -= bound;
                probs[index] = (ushort)(prob - (prob >> 5));
                bit = 1;
            }
            if (_range < 1 << 24)
            {
                _range <<= 8;
                _code = (_code << 8) | (byte)_input.ReadByte();
            }
            return bit;
        }

        private uint DecodeBitTree(ushort[] probs, int offset, int bits)
        {
            uint symbol = 1;
            for (int i = 0; i < bits; i++) symbol = (symbol << 1) | (uint)DecodeBit(probs, offset + (int)symbol);
            return symbol - (1u << bits);
        }

        private uint DecodeBitTreeReverse(ushort[] probs, int offset, int bits)
        {
            uint symbol = 1, result = 0;
            for (int i = 0; i < bits; i++)
            {
                int bit = DecodeBit(probs, offset + (int)symbol);
                symbol = (symbol << 1) | (uint)bit;
                result |= (uint)bit << i;
            }
            return result;
        }

        private uint DecodeDirectBits(int bits)
        {
            uint result = 0;
            for (int i = 0; i < bits; i++)
            {
                _range >>= 1;
                uint underflow = (_code - _range) >> 31;
                _code -= _range;
                result = (result << 1) | (1 - underflow);
                if (underflow != 0) _code += _range;
                if (_range < 1 << 24)
                {
                    _range <<= 8;
                    _code = (_code << 8) | (byte)_input.ReadByte();
                }
            }
            return result;
        }

        private int DecodeLen(ushort[] choice, ushort[] low, ushort[] mid, ushort[] high, int posState)
        {
            if (DecodeBit(choice, 0) == 0) return (int)DecodeBitTree(low, posState * 8, 3);
            if (DecodeBit(choice, 1) == 0) return 8 + (int)DecodeBitTree(mid, posState * 8, 3);
            return 16 + (int)DecodeBitTree(high, 0, 8);
        }

        public void Decode(byte[] output)
        {
            int outPos = 0;
            while (outPos < output.Length)
            {
                int posState = outPos & ((1 << _pb) - 1);
                if (DecodeBit(_isMatch, (_state << 4) + posState) == 0)
                {
                    DecodeLiteral(output, ref outPos);
                    continue;
                }

                uint len;
                if (DecodeBit(_isRep, _state) == 1)
                {
                    // A repeated match.
                    if (DecodeBit(_isRepG0, _state) == 0)
                    {
                        if (DecodeBit(_isRep0Long, (_state << 4) + posState) == 0)
                        {
                            _state = _state < 7 ? 9 : 11;
                            Copy(output, ref outPos, _reps[0], 1);
                            continue;
                        }
                    }
                    else
                    {
                        uint dist;
                        if (DecodeBit(_isRepG1, _state) == 0) dist = _reps[1];
                        else
                        {
                            if (DecodeBit(_isRepG2, _state) == 0) dist = _reps[2];
                            else { dist = _reps[3]; _reps[3] = _reps[2]; }
                            _reps[2] = _reps[1];
                        }
                        _reps[1] = _reps[0];
                        _reps[0] = dist;
                    }
                    len = (uint)DecodeLen(_repLenChoice, _repLenLow, _repLenMid, _repLenHigh, posState) + 2;
                    _state = _state < 7 ? 8 : 11;
                }
                else
                {
                    // A new match.
                    _reps[3] = _reps[2]; _reps[2] = _reps[1]; _reps[1] = _reps[0];
                    _state = _state < 7 ? 7 : 10;
                    len = (uint)DecodeLen(_lenChoice, _lenLow, _lenMid, _lenHigh, posState) + 2;
                    int lenState = len - 2 < 4 ? (int)len - 2 : 3;
                    uint posSlot = DecodeBitTree(_posSlot, lenState * 64, 6);
                    uint dist;
                    if (posSlot < 4) dist = posSlot;
                    else
                    {
                        int direct = (int)(posSlot >> 1) - 1;
                        dist = (2 | (posSlot & 1)) << direct;
                        if (posSlot < 14)
                            dist += DecodeBitTreeReverse(_specPos, (int)(dist - posSlot - 1), direct);
                        else
                        {
                            dist += DecodeDirectBits(direct - 4) << 4;
                            dist += DecodeBitTreeReverse(_align, 0, 4);
                        }
                    }
                    _reps[0] = dist;
                }
                Copy(output, ref outPos, _reps[0], (int)len);
            }
        }

        private void DecodeLiteral(byte[] output, ref int outPos)
        {
            byte previous = outPos > 0 ? output[outPos - 1] : (byte)0;
            int baseIndex = 0x300 * (((outPos & ((1 << _lp) - 1)) << _lc) + (previous >> (8 - _lc)));
            uint symbol = 1;
            if (_state >= 7)
            {
                byte match = output[outPos - (int)_reps[0] - 1];
                while (symbol < 0x100)
                {
                    int matchBit = match >> 7 & 1;
                    match <<= 1;
                    int bit = DecodeBit(_literal, baseIndex + ((1 + matchBit) << 8) + (int)symbol);
                    symbol = (symbol << 1) | (uint)bit;
                    if (matchBit != bit) break;
                }
            }
            while (symbol < 0x100) symbol = (symbol << 1) | (uint)DecodeBit(_literal, baseIndex + (int)symbol);
            output[outPos++] = (byte)symbol;
            _state = _state < 4 ? 0 : _state < 10 ? _state - 3 : _state - 6;
        }

        private static void Copy(byte[] output, ref int outPos, uint distance, int len)
        {
            int from = outPos - (int)distance - 1;
            if (from < 0) throw new InvalidDataException("LZMA match distance points before the start of the output.");
            for (int i = 0; i < len && outPos < output.Length; i++)
            {
                output[outPos] = output[from];
                outPos++;
                from++;
            }
        }
    }
}
