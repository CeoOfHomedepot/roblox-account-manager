using System;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Makes a QR code for a short text: the address a phone scans to pair (see PhoneControl). Written here instead of
    /// taken from a library so nothing new has to be trusted. It does only what that needs: text as bytes, the "M" level of
    /// error correction, and the six smallest sizes, which hold up to 106 bytes.
    /// </summary>
    internal static class QrCode
    {
        // For sizes 1 to 6 at level M: error correction bytes for each block, and how many blocks (all the same size)
        private static readonly int[] EccPerBlock = { 10, 16, 26, 18, 24, 16 }, Blocks = { 1, 1, 1, 2, 2, 4 }, Codewords = { 26, 44, 70, 100, 134, 172 };

        /// <summary>The longest text, in UTF-8 bytes, that fits.</summary>
        public const int Longest = 106;

        /// <summary>The code as dark (true) and light squares, [row, column], without the empty border it needs around it. Null when the text is too long.</summary>
        public static bool[,] Encode(string Text)
        {
            byte[] Data = Encoding.UTF8.GetBytes(Text ?? string.Empty);
            int Version = 0;

            for (int Try = 1; Try <= 6 && Version == 0; Try++)
                if (Data.Length + 2 <= DataBytes(Try)) Version = Try; // 4 bits for the kind and 8 for the length come first

            if (Version == 0) return null;

            byte[] All = AddCorrection(Pack(Data, DataBytes(Version)), Version);
            int Size = 17 + 4 * Version;
            bool[,] Dark = new bool[Size, Size], Fixed = new bool[Size, Size];

            DrawFixed(Dark, Fixed, Size, Version);
            DrawData(Dark, Fixed, Size, All);

            // The pattern laid over the data that leaves the code easiest to read
            int Best = 0, Lowest = int.MaxValue;

            for (int Mask = 0; Mask < 8; Mask++)
            {
                Flip(Dark, Fixed, Size, Mask);
                DrawFormat(Dark, Fixed, Size, Mask);

                int Penalty = PenaltyOf(Dark, Size);

                if (Penalty < Lowest) { Lowest = Penalty; Best = Mask; }

                Flip(Dark, Fixed, Size, Mask); // doing it twice undoes it
            }

            Flip(Dark, Fixed, Size, Best);
            DrawFormat(Dark, Fixed, Size, Best);

            return Dark;
        }

        private static int DataBytes(int Version) => Codewords[Version - 1] - EccPerBlock[Version - 1] * Blocks[Version - 1];

        private static byte[] Pack(byte[] Data, int Capacity)
        {
            byte[] Packed = new byte[Capacity];
            int Bit = 0;

            void Put(int Value, int Bits)
            {
                for (int Index = Bits - 1; Index >= 0; Index--, Bit++)
                    if (((Value >> Index) & 1) != 0) Packed[Bit >> 3] |= (byte)(0x80 >> (Bit & 7));
            }

            Put(0b0100, 4); // bytes
            Put(Data.Length, 8);

            foreach (byte Each in Data) Put(Each, 8);

            Bit = Math.Min(Capacity * 8, Bit + 4); // the end mark, as far as there is room
            Bit = (Bit + 7) / 8 * 8;

            for (int Pad = 0xEC; Bit < Capacity * 8; Pad ^= 0xEC ^ 0x11) Put(Pad, 8);

            return Packed;
        }

        #region Error correction (Reed-Solomon)

        private static byte Multiply(int A, int B)
        {
            int Product = 0;

            for (int Index = 7; Index >= 0; Index--)
            {
                Product = (Product << 1) ^ ((Product >> 7) * 0x11D);
                Product ^= ((B >> Index) & 1) * A;
            }

            return (byte)Product;
        }

        private static byte[] AddCorrection(byte[] Data, int Version)
        {
            int Count = Blocks[Version - 1], Ecc = EccPerBlock[Version - 1], Each = Data.Length / Count;
            byte[] Divisor = new byte[Ecc];

            Divisor[Ecc - 1] = 1;

            int Root = 1;

            for (int Round = 0; Round < Ecc; Round++)
            {
                for (int Index = 0; Index < Ecc; Index++)
                {
                    Divisor[Index] = Multiply(Divisor[Index], Root);

                    if (Index + 1 < Ecc) Divisor[Index] ^= Divisor[Index + 1];
                }

                Root = Multiply(Root, 2);
            }

            byte[] All = new byte[Data.Length + Count * Ecc];
            byte[] Rest = new byte[Ecc];

            for (int Block = 0; Block < Count; Block++)
            {
                Array.Clear(Rest);

                for (int Index = 0; Index < Each; Index++)
                {
                    byte Value = Data[Block * Each + Index];
                    int Factor = Value ^ Rest[0];

                    Array.Copy(Rest, 1, Rest, 0, Ecc - 1);
                    Rest[Ecc - 1] = 0;

                    for (int At = 0; At < Ecc; At++) Rest[At] ^= Multiply(Divisor[At], Factor);

                    All[Index * Count + Block] = Value; // the blocks take turns, byte by byte
                }

                for (int Index = 0; Index < Ecc; Index++) All[Data.Length + Index * Count + Block] = Rest[Index];
            }

            return All;
        }

        #endregion

        #region Drawing

        private static void Set(bool[,] Dark, bool[,] Fixed, int X, int Y, bool On)
        {
            Dark[Y, X] = On;
            Fixed[Y, X] = true;
        }

        private static void DrawFixed(bool[,] Dark, bool[,] Fixed, int Size, int Version)
        {
            for (int Index = 0; Index < Size; Index++)
            {
                Set(Dark, Fixed, 6, Index, Index % 2 == 0);
                Set(Dark, Fixed, Index, 6, Index % 2 == 0);
            }

            // The three corner squares, each with a light edge around it
            foreach ((int CenterX, int CenterY) in new[] { (3, 3), (Size - 4, 3), (3, Size - 4) })
                for (int OffsetY = -4; OffsetY <= 4; OffsetY++)
                    for (int OffsetX = -4; OffsetX <= 4; OffsetX++)
                    {
                        int X = CenterX + OffsetX, Y = CenterY + OffsetY, Ring = Math.Max(Math.Abs(OffsetX), Math.Abs(OffsetY));

                        if (X >= 0 && X < Size && Y >= 0 && Y < Size) Set(Dark, Fixed, X, Y, Ring != 2 && Ring != 4);
                    }

            if (Version >= 2) // the small square near the fourth corner
                for (int OffsetY = -2; OffsetY <= 2; OffsetY++)
                    for (int OffsetX = -2; OffsetX <= 2; OffsetX++)
                        Set(Dark, Fixed, Size - 7 + OffsetX, Size - 7 + OffsetY, Math.Max(Math.Abs(OffsetX), Math.Abs(OffsetY)) != 1);

            DrawFormat(Dark, Fixed, Size, 0); // keeps its squares free of data; the real one comes with the mask
        }

        // 15 bits next to the corner squares, twice: the level of error correction (M is 0) and which mask was used
        private static void DrawFormat(bool[,] Dark, bool[,] Fixed, int Size, int Mask)
        {
            int Rest = Mask;

            for (int Index = 0; Index < 10; Index++) Rest = (Rest << 1) ^ ((Rest >> 9) * 0x537);

            int Bits = ((Mask << 10) | Rest) ^ 0x5412;

            bool Bit(int Index) => ((Bits >> Index) & 1) != 0;

            for (int Index = 0; Index <= 5; Index++) Set(Dark, Fixed, 8, Index, Bit(Index));

            Set(Dark, Fixed, 8, 7, Bit(6));
            Set(Dark, Fixed, 8, 8, Bit(7));
            Set(Dark, Fixed, 7, 8, Bit(8));

            for (int Index = 9; Index < 15; Index++) Set(Dark, Fixed, 14 - Index, 8, Bit(Index));
            for (int Index = 0; Index < 8; Index++) Set(Dark, Fixed, Size - 1 - Index, 8, Bit(Index));
            for (int Index = 8; Index < 15; Index++) Set(Dark, Fixed, 8, Size - 15 + Index, Bit(Index));

            Set(Dark, Fixed, 8, Size - 8, true);
        }

        // Two columns at a time from the right, up and then down, into every square that is still free
        private static void DrawData(bool[,] Dark, bool[,] Fixed, int Size, byte[] All)
        {
            int Bit = 0;

            for (int Right = Size - 1; Right >= 1; Right -= 2)
            {
                if (Right == 6) Right = 5;

                for (int Step = 0; Step < Size; Step++)
                    for (int Side = 0; Side < 2; Side++)
                    {
                        int X = Right - Side, Y = ((Right + 1) & 2) == 0 ? Size - 1 - Step : Step;

                        if (Fixed[Y, X] || Bit >= All.Length * 8) continue;

                        Dark[Y, X] = ((All[Bit >> 3] >> (7 - (Bit & 7))) & 1) != 0;
                        Bit++;
                    }
            }
        }

        private static void Flip(bool[,] Dark, bool[,] Fixed, int Size, int Mask)
        {
            for (int Y = 0; Y < Size; Y++)
                for (int X = 0; X < Size; X++)
                {
                    if (Fixed[Y, X]) continue;

                    bool Turn = Mask switch
                    {
                        0 => (X + Y) % 2 == 0,
                        1 => Y % 2 == 0,
                        2 => X % 3 == 0,
                        3 => (X + Y) % 3 == 0,
                        4 => (X / 3 + Y / 2) % 2 == 0,
                        5 => X * Y % 2 + X * Y % 3 == 0,
                        6 => (X * Y % 2 + X * Y % 3) % 2 == 0,
                        _ => ((X + Y) % 2 + X * Y % 3) % 2 == 0
                    };

                    if (Turn) Dark[Y, X] = !Dark[Y, X];
                }
        }

        // The standard's four measures of how hard a pattern is to read: long runs, blocks, shapes like the corner squares, and an uneven mix
        private static int PenaltyOf(bool[,] Dark, int Size)
        {
            int Penalty = 0, DarkCount = 0;

            for (int Turn = 0; Turn < 2; Turn++) // rows, then columns
                for (int A = 0; A < Size; A++)
                {
                    int Run = 0, History = 0;
                    bool Colour = false;

                    for (int B = 0; B < Size; B++)
                    {
                        bool Now = Turn == 0 ? Dark[A, B] : Dark[B, A];

                        if (B > 0 && Now == Colour) Run++;
                        else
                        {
                            if (Run >= 5) Penalty += Run - 2;

                            Colour = Now;
                            Run = 1;
                        }

                        // dark, light, three dark, light, dark with four light on one side
                        History = ((History << 1) | (Now ? 1 : 0)) & 0x7FF;

                        if (B >= 10 && (History == 0b10111010000 || History == 0b00001011101)) Penalty += 40;
                    }

                    if (Run >= 5) Penalty += Run - 2;
                }

            for (int Y = 0; Y < Size; Y++)
                for (int X = 0; X < Size; X++)
                {
                    if (Dark[Y, X]) DarkCount++;

                    if (X + 1 < Size && Y + 1 < Size && Dark[Y, X] == Dark[Y, X + 1] && Dark[Y, X] == Dark[Y + 1, X] && Dark[Y, X] == Dark[Y + 1, X + 1]) Penalty += 3;
                }

            return Penalty + Math.Abs(DarkCount * 20 - Size * Size * 10) / (Size * Size) * 10;
        }

        #endregion
    }
}
