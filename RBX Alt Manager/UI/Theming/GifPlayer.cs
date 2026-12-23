using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RBX_Alt_Manager.UI.Theming
{
    /// <summary>
    /// Plays an animated GIF into <see cref="Picture"/>, a bitmap that anything can show like any other picture.
    ///
    /// Frames are made on another thread, one at a time. The app mostly sits behind Roblox clients that need the processor more, so a GIF
    /// only plays while the app is the program in use, unless the "Play GIFs" setting says otherwise. While paused it does nothing at all.
    /// </summary>
    public sealed class GifPlayer : IDisposable
    {
        public const string SettingKey = "PlayGifs";
        public const string InUse = "InUse", Always = "Always", Never = "Never";

        private const long ScreenPixels = 1920L * 2160; // the same limit still pictures have
        private const int ShortestFrame = 40;          // milliseconds: a faster GIF keeps its speed but skips frames. Every change redraws what is on top of the picture too
        private const int LookAgain = 1000;

        private static string Mode = InUse;
        private static bool Hooked, AppActive;
        private static event Action Woken;

        private readonly GifReader Reader;
        private readonly Blurred Soft;
        private TaskCompletionSource Paused;
        private readonly CancellationTokenSource Ended = new CancellationTokenSource();

        /// <summary>The frame on screen. Changes by itself while the GIF plays, and stays as it is once this is disposed.</summary>
        public WriteableBitmap Picture { get; }

        private int[] Output => Soft?.Pixels ?? Reader.Pixels;

        /// <summary>
        /// Starts playing a file, or returns null if it is not an animated GIF (going by what is in it, not by its name).
        /// The colour, strength and blur are those of a theme background. One with more pixels than <paramref name="MostPixels"/> is made smaller. Interface thread only.
        /// </summary>
        public static GifPlayer Open(string File, Color? Under = null, double Opacity = 1, double Blur = 0, long MostPixels = ScreenPixels)
        {
            // Read as it plays rather than kept in memory. Sharing everything lets it be replaced or deleted meanwhile.
            FileStream Source = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384);

            try
            {
                if (GifReader.IsGif(Source))
                {
                    Source.Position = 0;

                    GifReader Reader = new GifReader(Source, Under, Opacity, MostPixels);
                    int Delay = Reader.Next();

                    if (Reader.HasMore()) return new GifPlayer(Reader, Blur, Delay);
                }
            }
            catch (InvalidDataException) { } // the still picture code decides what to make of it
            catch
            {
                Source.Dispose();

                throw;
            }

            Source.Dispose();

            return null;
        }

        private GifPlayer(GifReader Reader, double Blur, int Delay)
        {
            this.Reader = Reader;

            if (Blur > 0) Soft = new Blurred(Reader, Blur);

            Soft?.Update();

            int Width = Soft?.Width ?? Reader.Width, Height = Soft?.Height ?? Reader.Height;
            double Dpi = 96d * Width / Reader.NaturalWidth; // made smaller or not, it takes up the size the GIF says it is

            Picture = new WriteableBitmap(Width, Height, Dpi, Dpi, PixelFormats.Pbgra32, null);

            Show();
            Hook();

            Woken += Wake;

            // Queued, not called: the saved theme is applied before the app's message loop runs, and what is awaited there would carry on on another thread.
            Picture.Dispatcher.BeginInvoke(() => Play(Delay));
        }

        /// <summary>Reads the "Play GIFs" setting. Playing ones follow it at once.</summary>
        public static void LoadSetting()
        {
            string Saved = AccountManager.General?.Get(SettingKey);

            Mode = Saved == Always || Saved == Never ? Saved : InUse;

            Woken?.Invoke();
        }

        private static void Hook()
        {
            if (Hooked || Application.Current == null) return;

            Hooked = true;
            AppActive = Application.Current.Windows.OfType<Window>().Any(Open => Open.IsActive);

            Application.Current.Activated += (s, e) => { AppActive = true; Woken?.Invoke(); };
            Application.Current.Deactivated += (s, e) => AppActive = false;
        }

        private static bool MayPlay => Mode == Always ? Application.Current?.Windows.OfType<Window>().Any(Open => Open.IsVisible && Open.WindowState != WindowState.Minimized) == true : Mode == InUse && AppActive;

        private void Wake() => Paused?.TrySetResult();

        private void Show() => Picture.WritePixels(new Int32Rect(0, 0, Picture.PixelWidth, Picture.PixelHeight), Output, Picture.PixelWidth * 4, 0);

        private async void Play(int Delay)
        {
            try
            {
                Stopwatch Shown = Stopwatch.StartNew();

                while (!Ended.IsCancellationRequested)
                {
                    if (!MayPlay)
                    {
                        Paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                        // Nothing says when a hidden window is shown again without being used, so only "Always" has to look now and then.
                        if (Mode == Always) await Task.WhenAny(Paused.Task, Task.Delay(LookAgain));
                        else await Paused.Task;

                        Paused = null;

                        continue;
                    }

                    Stopwatch Making = Stopwatch.StartNew();
                    int Next = await Task.Run(Advance);

                    // Rests at least as long as the frame took to make, so that a GIF too heavy for this PC plays slower instead of keeping a core busy.
                    int Left = Math.Max(Delay - (int)Shown.ElapsedMilliseconds, (int)Making.ElapsedMilliseconds);

                    if (Left > 0) await Task.Delay(Left, Ended.Token);
                    if (Ended.IsCancellationRequested) break;

                    Show();

                    Shown.Restart();
                    Delay = Next;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger.Error($"A GIF stopped playing: {x.Message}"); }
            finally
            {
                Dispose();
                Reader.Dispose(); // here rather than in Dispose, which may be called while a frame is being read
            }
        }

        private int Advance()
        {
            int Total = 0;

            while (Total < ShortestFrame) Total += Reader.Next();

            Soft?.Update();

            return Total;
        }

        public void Dispose()
        {
            Ended.Cancel();
            Woken -= Wake;

            Wake();
        }

        /// <summary>
        /// A small, blurred copy of the picture. Blurring takes away the detail anyway, so it is done on few enough pixels to keep up with every frame.
        /// </summary>
        private sealed class Blurred
        {
            private readonly GifReader Source;
            private readonly int Reach;
            private readonly int[] Spare;
            private readonly byte[] Shares; // what each possible sum comes to when divided over the pixels it was made of

            public int Width { get; }
            public int Height { get; }
            public int[] Pixels { get; }

            public Blurred(GifReader Source, double Blur)
            {
                this.Source = Source;

                int Step = 1, Most = Blur >= 10 ? 320 : 640;

                while (Source.Width / Step > Most) Step++;

                Width = Math.Max(1, Source.Width / Step);
                Height = Math.Max(1, Source.Height / Step);
                Reach = Math.Max(1, Math.Min(100, (int)Math.Round(Blur * Width / 1280d / 3))); // three passes this wide look like the blur still pictures get
                Pixels = new int[Width * Height];
                Spare = new int[Width * Height];

                int Size = Reach * 2 + 1;

                Shares = new byte[255 * Size + 1];

                for (int Sum = 0; Sum < Shares.Length; Sum++) Shares[Sum] = (byte)((Sum + Size / 2) / Size);
            }

            public void Update()
            {
                Shrink();

                for (int Pass = 0; Pass < 3; Pass++)
                {
                    Smear(Pixels, Spare, Width, Height);
                    Smear(Spare, Pixels, Height, Width);
                }
            }

            private void Shrink()
            {
                int[] From = Source.Pixels;

                for (int Y = 0; Y < Height; Y++)
                {
                    int Top = (int)((long)Y * Source.Height / Height), Bottom = (int)((long)(Y + 1) * Source.Height / Height);

                    for (int X = 0; X < Width; X++)
                    {
                        int Left = (int)((long)X * Source.Width / Width), Right = (int)((long)(X + 1) * Source.Width / Width);
                        int A = 0, R = 0, G = 0, B = 0, Count = (Bottom - Top) * (Right - Left);

                        for (int Row = Top; Row < Bottom; Row++)
                            for (int At = Row * Source.Width + Left, End = At + Right - Left; At < End; At++)
                            {
                                int Pixel = From[At];

                                A += Pixel >> 24 & 255; R += Pixel >> 16 & 255; G += Pixel >> 8 & 255; B += Pixel & 255;
                            }

                        Pixels[Y * Width + X] = A / Count << 24 | R / Count << 16 | G / Count << 8 | B / Count;
                    }
                }
            }

            // Averages each pixel of every row with its neighbours, and writes the rows as columns: doing that twice blurs both ways, always reading
            // memory in order. The edge pixels count as going on forever, so the edges do not fade.
            private void Smear(int[] From, int[] To, int Count, int Rows)
            {
                byte[] Share = Shares;
                int Most = Count - 1;

                for (int Row = 0; Row < Rows; Row++)
                {
                    ReadOnlySpan<int> Line = From.AsSpan(Row * Count, Count);
                    ulong Sum = Spread(Line[0]) * (ulong)(Reach + 1);

                    for (int Index = 1; Index <= Reach; Index++) Sum += Spread(Line[Math.Min(Most, Index)]);

                    for (int Index = 0, At = Row; Index < Count; Index++, At += Rows)
                    {
                        To[At] = Share[(int)(Sum >> 48)] << 24 | Share[(int)(Sum >> 16 & 0xFFFF)] << 16 | Share[(int)(Sum >> 32 & 0xFFFF)] << 8 | Share[(int)(Sum & 0xFFFF)];

                        Sum += Spread(Line[Math.Min(Most, Index + Reach + 1)]) - Spread(Line[Math.Max(0, Index - Reach)]);
                    }
                }
            }

            // The four parts of a pixel with room between them, so that all four are added up at once.
            private static ulong Spread(int Pixel) => ((ulong)(uint)Pixel & 0xFF00FF00) << 24 | (uint)Pixel & 0x00FF00FFUL;
        }
    }
}
