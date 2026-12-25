using System;

namespace GameViewCast
{
    // QR Code Model 2, version 4-L. A single byte-mode block fits any of our
    // IPv4 preview URLs, so no version tables or block interleaving are needed.
    internal static class CastQr
    {
        const int Side = 33;
        const int DataBytes = 80;
        const int ParityBytes = 20;

        // Level L format words, including BCH parity and the format mask.
        static readonly int[] Formats = { 0x77c4, 0x72f3, 0x7daa, 0x789d, 0x662f, 0x6318, 0x6c41, 0x6976 };

        // Returns [x,y] from the top left. Draw a four-module white margin around it.
        internal static bool[,] Encode(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            if (text.Length > DataBytes - 2) throw new ArgumentException("QR URL too long.", nameof(text));

            // 4 mode bits, 8 length bits, 8 bits per character and 4 zero terminator bits.
            var block = new byte[DataBytes + ParityBytes];
            block[0] = (byte)(0x40 | (text.Length >> 4));
            block[1] = (byte)((text.Length & 15) << 4);
            for (int i = 0; i < text.Length; i++)
            {
                int c = text[i];
                if (c > 127) throw new ArgumentException("Expected an ASCII URL.", nameof(text));
                block[i + 1] |= (byte)(c >> 4);
                block[i + 2] = (byte)((c & 15) << 4);
            }
            for (int i = text.Length + 2; i < DataBytes; i++)
                block[i] = (byte)(((i - text.Length) & 1) == 0 ? 0xec : 0x11);
            AppendParity(block);

            bool[,] best = null;
            int lowest = int.MaxValue;
            for (int mask = 0; mask < Formats.Length; mask++)
            {
                var candidate = Draw(block, mask);
                int penalty = Penalty(candidate);
                if (penalty >= lowest) continue;
                lowest = penalty;
                best = candidate;
            }
            return best;
        }

        static void AppendParity(byte[] block)
        {
            // Coefficients of the monic Reed-Solomon generator with roots 2^0 ... 2^19.
            byte[] generator = { 152, 185, 240, 5, 111, 99, 6, 220, 112, 150,
                                 69, 36, 187, 22, 228, 198, 121, 121, 165, 174 };
            for (int i = 0; i < DataBytes; i++)
            {
                int factor = block[i] ^ block[DataBytes];
                for (int j = 0; j < ParityBytes; j++)
                {
                    int product = 0;
                    for (int bit = 128; bit != 0; bit >>= 1)
                    {
                        product <<= 1;
                        if (product >= 256) product ^= 0x11d;
                        if ((factor & bit) != 0) product ^= generator[j];
                    }
                    int next = j + 1 < ParityBytes ? block[DataBytes + j + 1] : 0;
                    block[DataBytes + j] = (byte)(next ^ product);
                }
            }
        }

        static bool[,] Draw(byte[] block, int mask)
        {
            var grid = new bool[Side, Side];
            var reserved = new bool[Side, Side];
            void Mark(int x, int y, bool black)
            {
                grid[x, y] = black;
                reserved[x, y] = true;
            }
            void Finder(int cx, int cy)
            {
                for (int x = Math.Max(0, cx - 4); x <= Math.Min(Side - 1, cx + 4); x++)
                for (int y = Math.Max(0, cy - 4); y <= Math.Min(Side - 1, cy + 4); y++)
                {
                    int ring = Math.Max(Math.Abs(cx - x), Math.Abs(cy - y));
                    Mark(x, y, ring == 3 || ring <= 1);
                }
            }
            Finder(3, 3);
            Finder(29, 3);
            Finder(3, 29);
            for (int i = 8; i <= 24; i++)
            {
                Mark(i, 6, i % 2 == 0);
                Mark(6, i, i % 2 == 0);
            }
            // The only alignment pattern is centered at (26,26).
            for (int x = -2; x <= 2; x++)
            for (int y = -2; y <= 2; y++)
                Mark(26 + x, 26 + y, Math.Max(Math.Abs(x), Math.Abs(y)) != 1);

            Mark(8, 25, true);
            for (int i = 0; i < 15; i++)
            {
                bool black = (Formats[mask] & (1 << i)) != 0;
                if (i < 8) Mark(8, i < 6 ? i : i + 1, black);
                else Mark(i == 8 ? 7 : 14 - i, 8, black);
                if (i < 8) Mark(32 - i, 8, black);
                else Mark(8, 18 + i, black);
            }

            // Alternate up and down in column pairs. Skip the vertical timing rail.
            int bit = 0;
            bool up = true;
            for (int right = Side - 1; right > 0; right -= 2)
            {
                if (right == 6) right--;
                for (int row = 0; row < Side; row++)
                for (int x = right; x >= right - 1; x--)
                {
                    int y = up ? Side - 1 - row : row;
                    if (reserved[x, y]) continue;
                    bool black = bit < block.Length * 8 && (block[bit / 8] & (128 >> (bit % 8))) != 0;
                    grid[x, y] = black ^ Invert(mask, x, y);
                    bit++;
                }
                up = !up;
            }
            return grid;
        }

        static bool Invert(int mask, int x, int y)
        {
            int p = x * y;
            switch (mask)
            {
                case 0: return (x + y) % 2 == 0;
                case 1: return y % 2 == 0;
                case 2: return x % 3 == 0;
                case 3: return (x + y) % 3 == 0;
                case 4: return (x / 3 + y / 2) % 2 == 0;
                case 5: return p % 2 + p % 3 == 0;
                case 6: return (p % 2 + p % 3) % 2 == 0;
                default: return (p % 3 + x + y) % 2 == 0;
            }
        }

        static int Penalty(bool[,] grid)
        {
            int score = 0, dark = 0;
            for (int x = 0; x < Side; x++)
            for (int y = 0; y < Side; y++)
            {
                bool b = grid[x, y];
                if (b) dark++;
                if (x > 0 && y > 0 && grid[x - 1, y] == b && grid[x, y - 1] == b && grid[x - 1, y - 1] == b)
                    score += 3;
            }
            for (int line = 0; line < Side; line++)
            for (int axis = 0; axis < 2; axis++)
            {
                int run = 0, history = 0;
                for (int i = 0; i < Side; i++)
                {
                    int bit = (axis == 0 ? grid[i, line] : grid[line, i]) ? 1 : 0;
                    run = (history & 1) == bit ? run + 1 : 1;
                    if (run >= 5) score += run == 5 ? 3 : 1;
                    // Finder-like 1:1:3:1:1 runs with four white modules on one side.
                    history = ((history << 1) | bit) & 0x7ff;
                    if (i >= 10 && (history == 0x05d || history == 0x5d0)) score += 40;
                }
            }
            return score + 10 * (Math.Abs(20 * dark - 10 * Side * Side) / (Side * Side));
        }
    }
}
