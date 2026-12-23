using System;
using System.IO;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI.Theming
{
    /// <summary>
    /// Reads an animated GIF one frame at a time, straight from the file. Only the finished picture is held in memory (never every frame,
    /// which for an ordinary GIF adds up to hundreds of megabytes), so it can only be played forwards.
    ///
    /// Each frame changes part of the one before it, so <see cref="Pixels"/> is the whole picture after the last frame read.
    /// It has no ties to the interface thread, but only one thread may use it at a time.
    /// </summary>
    public sealed class GifReader : IDisposable
    {
        private const long MostCanvas = 16L * 1024 * 1024; // pixels: a file claiming more than this is damaged or made to cause trouble
        private const int MostCodes = 4096;

        private readonly Stream File;
        private readonly int FullWidth, FullHeight, Step;
        private readonly long FirstBlock;
        private readonly int[] SharedColours;
        private readonly Color? Under;
        private readonly double Opacity;
        private readonly int Clear;

        // The frame on screen, and what to do with it before the next one is drawn.
        private int Disposal, FrameLeft, FrameTop, FrameWidth, FrameHeight;
        private int[] Before;

        // From the block in front of a frame.
        private int NextDisposal, NextDelay, NextTransparent = -1;

        // Unpacking.
        private readonly short[] Prefix = new short[MostCodes];
        private readonly byte[] Suffix = new byte[MostCodes], Stack = new byte[MostCodes + 1], Block = new byte[256];

        /// <summary>The size of <see cref="Pixels"/>: the GIF's own, or a whole fraction of it if that is more than was asked for.</summary>
        public int Width { get; }
        public int Height { get; }

        /// <summary>The width the GIF says it is.</summary>
        public int NaturalWidth => FullWidth;

        /// <summary>The picture after the last frame read, in premultiplied BGRA (Pbgra32).</summary>
        public int[] Pixels { get; }

        /// <summary>
        /// Opens a GIF. <paramref name="Under"/> and <paramref name="Opacity"/> are the colour behind the picture and its strength: they are
        /// worked into the GIF's colour table, so they cost nothing while it plays. Throws <see cref="InvalidDataException"/> if it is not a GIF.
        /// </summary>
        public GifReader(Stream File, Color? Under = null, double Opacity = 1, long MostPixels = long.MaxValue)
        {
            this.File = File;
            this.Under = Under;
            this.Opacity = Math.Max(0, Math.Min(1, Opacity));

            if (!IsGif(File)) throw new InvalidDataException("This is not a GIF.");

            FullWidth = Short();
            FullHeight = Short();

            int Packed = Byte();

            Byte(); // background colour: every program ignores it and shows such places as see-through
            Byte(); // pixel shape

            if (FullWidth == 0 || FullHeight == 0 || (long)FullWidth * FullHeight > MostCanvas) throw new InvalidDataException("The GIF's size is not valid.");

            Step = 1;

            while ((long)Fraction(FullWidth, Step) * Fraction(FullHeight, Step) > Math.Max(1, MostPixels)) Step++;

            Width = Fraction(FullWidth, Step);
            Height = Fraction(FullHeight, Step);
            Clear = Mix(0, 0, 0, 0);

            if ((Packed & 0x80) != 0) SharedColours = Colours(2 << (Packed & 7));

            FirstBlock = File.Position;
            Pixels = new int[Width * Height];

            Array.Fill(Pixels, Clear);
        }

        private static int Fraction(int Size, int Step) => (Size + Step - 1) / Step;

        /// <summary>Whether the stream starts like a GIF, whatever the file is called. Leaves the stream just after that mark.</summary>
        public static bool IsGif(Stream File)
        {
            byte[] Mark = new byte[6];

            return File.ReadAtLeast(Mark, Mark.Length, false) == Mark.Length && Mark[0] == 'G' && Mark[1] == 'I' && Mark[2] == 'F' && Mark[3] == '8' && (Mark[4] == '7' || Mark[4] == '9') && Mark[5] == 'a';
        }

        /// <summary>
        /// Draws the next frame, starting over after the last one. Returns how long to show it, in milliseconds.
        /// A damaged or cut-off GIF starts over from where it stops making sense. Throws if it does not have a single readable frame.
        /// </summary>
        public int Next()
        {
            for (int Attempt = 0; Attempt < 2; Attempt++)
            {
                try
                {
                    if (FindFrame())
                    {
                        DrawFrame();

                        // Hardly any or no time means "as fast as possible" to the file, but every browser shows such a frame for a tenth of a second.
                        return NextDelay <= 1 ? 100 : NextDelay * 10;
                    }
                }
                catch (Exception x) when (x is EndOfStreamException || x is InvalidDataException) { }

                Restart();
            }

            throw new InvalidDataException("The GIF has no readable frames.");
        }

        /// <summary>Whether another frame follows the one just read. False for a GIF that is a plain, still picture.</summary>
        public bool HasMore()
        {
            long Here = File.Position;
            int Disposal_ = NextDisposal, Delay = NextDelay, Transparent = NextTransparent;

            try { return FindFrame(); }
            catch (EndOfStreamException) { return false; }
            finally
            {
                File.Position = Here;
                (NextDisposal, NextDelay, NextTransparent) = (Disposal_, Delay, Transparent);
            }
        }

        private void Restart()
        {
            File.Position = FirstBlock;
            Disposal = 0;

            Array.Fill(Pixels, Clear);
        }

        // Moves to just after the mark that starts the next frame. False at the end of the file.
        private bool FindFrame()
        {
            NextDisposal = NextDelay = 0;
            NextTransparent = -1;

            while (true)
                switch (Byte())
                {
                    case 0x2C: return true;

                    case 0x21:
                        bool Control = Byte() == 0xF9;

                        for (int Size; (Size = ReadBlock()) > 0;)
                            if (Control && Size >= 4)
                            {
                                NextDisposal = (Block[0] >> 2) & 7;
                                NextDelay = Block[1] | (Block[2] << 8);
                                NextTransparent = (Block[0] & 1) != 0 ? Block[3] : -1;
                            }

                        break;

                    case 0: break; // some programs leave stray zeroes between blocks

                    default: return false;
                }
        }

        private void DrawFrame()
        {
            int Left = Short(), Top = Short(), Wide = Short(), High = Short(), Packed = Byte();

            if ((long)Wide * High > MostCanvas) throw new InvalidDataException("The frame's size is not valid.");

            int[] Table = (Packed & 0x80) != 0 ? Colours(2 << (Packed & 7)) : SharedColours ?? new int[0];

            // Take the last frame away first, if it asked for that.
            if (Disposal == 2)
                Each(FrameLeft, FrameTop, FrameWidth, FrameHeight, (From, Count) => Array.Fill(Pixels, Clear, From, Count));
            else if (Disposal == 3 && Before != null)
                Array.Copy(Before, Pixels, Pixels.Length);

            (Disposal, FrameLeft, FrameTop, FrameWidth, FrameHeight) = (NextDisposal, Left, Top, Wide, High);

            if (Disposal == 3) Array.Copy(Pixels, Before ??= new int[Pixels.Length], Pixels.Length);

            Unpack(Left, Top, Wide, High, (Packed & 0x40) != 0, Table);
        }

        // The runs of Pixels inside a rectangle of the full-size picture.
        private void Each(int Left, int Top, int Wide, int High, Action<int, int> Run)
        {
            int FromX = Fraction(Left, Step), ToX = Math.Min(Width, Fraction(Left + Wide, Step)), ToY = Math.Min(Height, Fraction(Top + High, Step));

            for (int Y = Fraction(Top, Step); Y < ToY && FromX < ToX; Y++) Run(Y * Width + FromX, ToX - FromX);
        }

        private void Unpack(int Left, int Top, int Wide, int High, bool Interlaced, int[] Table)
        {
            int MinimumBits = Byte();

            if (MinimumBits < 1 || MinimumBits > 11) throw new InvalidDataException("The frame's data is not valid.");

            int ClearCode = 1 << MinimumBits, EndCode = ClearCode + 1, Free = ClearCode + 2, Bits = MinimumBits + 1, Previous = -1, First = 0, Held = 0, HeldBits = 0, Depth = 0;
            int BlockSize = 0, BlockAt = 0, X = 0, Y = 0, Pass = 0, Rows = 0;
            bool Ended = false;

            for (int Code = 0; Code < Math.Min(ClearCode, MostCodes); Code++) Suffix[Code] = (byte)Code;

            int Row = RowStart(Top);

            while (Rows < High && Wide > 0)
            {
                if (HeldBits < Bits)
                {
                    if (BlockAt == BlockSize)
                    {
                        BlockSize = ReadBlock();
                        BlockAt = 0;

                        if (BlockSize == 0) { Ended = true; break; }
                    }

                    Held |= Block[BlockAt++] << HeldBits;
                    HeldBits += 8;

                    continue;
                }

                int Read = Held & ((1 << Bits) - 1);

                Held >>= Bits;
                HeldBits -= Bits;

                if (Read == ClearCode)
                {
                    Bits = MinimumBits + 1;
                    Free = ClearCode + 2;
                    Previous = -1;

                    continue;
                }

                if (Read == EndCode) break;

                int Walk = Read;

                if (Previous < 0)
                {
                    if (Read > EndCode) break; // damaged: nothing to refer back to yet
                }
                else if (Read >= Free)
                {
                    if (Read > Free) break; // damaged

                    Stack[Depth++] = (byte)First; // the one code that may be used before it is known: the last one again, plus its own first colour
                    Walk = Previous;
                }

                while (Walk >= ClearCode)
                {
                    Stack[Depth++] = Suffix[Walk];
                    Walk = Prefix[Walk];
                }

                First = Suffix[Walk];
                Stack[Depth++] = (byte)First;

                if (Previous >= 0 && Free < MostCodes)
                {
                    Prefix[Free] = (short)Previous;
                    Suffix[Free] = (byte)First;
                    Free++;

                    if (Free == 1 << Bits && Bits < 12) Bits++;
                }

                Previous = Read;

                while (Depth > 0)
                {
                    int Colour = Stack[--Depth];

                    if (Rows >= High) continue; // more data than the frame has room for

                    if (Row >= 0 && Colour != NextTransparent)
                    {
                        int At = Left + X;

                        if (At < FullWidth && (Step == 1 || At % Step == 0)) Pixels[Row + At / Step] = Colour < Table.Length ? Table[Colour] : Mix(0, 0, 0, 255);
                    }

                    if (++X < Wide) continue;

                    X = 0;
                    Rows++;

                    if (!Interlaced) Y++;
                    else
                    {
                        Y += Pass == 0 ? 8 : 16 >> Pass;

                        while (Y >= High && Pass < 3)
                        {
                            Pass++;
                            Y = 8 >> Pass;
                        }
                    }

                    Row = Rows < High ? RowStart(Top + Y) : -1;
                }
            }

            while (!Ended) Ended = ReadBlock() == 0; // whatever is left of the frame
        }

        // Where a row of the full-size picture starts in Pixels, or -1 if it is outside it or one of those left out.
        private int RowStart(int Y) => Y < FullHeight && Y % Step == 0 ? Y / Step * Width : -1;

        private int[] Colours(int Count)
        {
            int[] Table = new int[Count];

            for (int Index = 0; Index < Count; Index++)
            {
                int Red = Byte(), Green = Byte(), Blue = Byte();

                Table[Index] = Mix(Red, Green, Blue, 255);
            }

            return Table;
        }

        // A colour of the GIF (or nothing, with no alpha) at the chosen strength over the colour behind it.
        private int Mix(int Red, int Green, int Blue, int Alpha)
        {
            double Cover = Alpha / 255d * Opacity, Behind = (1 - Cover) * (Under?.A ?? 0) / 255d;

            int Part(int Own, int Other) => (int)Math.Round(Own * Cover + Other * Behind);

            return ((int)Math.Round((Cover + Behind) * 255) << 24) | (Part(Red, Under?.R ?? 0) << 16) | (Part(Green, Under?.G ?? 0) << 8) | Part(Blue, Under?.B ?? 0);
        }

        private int Byte()
        {
            int Read = File.ReadByte();

            return Read >= 0 ? Read : throw new EndOfStreamException();
        }

        private int Short() => Byte() | (Byte() << 8);

        private int ReadBlock()
        {
            int Size = Byte();

            File.ReadExactly(Block, 0, Size);

            return Size;
        }

        public void Dispose() => File.Dispose();
    }
}
