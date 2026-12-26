using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    /// <summary>What two PCs of a team can say to each other. Nothing else is understood: no message can run anything, or ask for a cookie, a password or a file.</summary>
    internal enum TeamFrame : byte
    {
        Beat,     // still here
        Hello,    // other PC -> main PC: its key; or the code and the hash of the key it will use from now on, and after Asked that key
        Asked,    // main -> other: the code is right; something random for the number, and once it showed its key the user is asked to allow it
        Welcome,  // main -> other: it is in
        Refused,  // main -> other: it is not, and why
        Accounts, // other -> main: which accounts it has
        Opened,   // other -> main: the client with this number connected, and which account it is
        Said,     // other -> main: what that client's script asked the team
        Ended,    // other -> main: that client is gone
        Tell,     // main -> other: a message for that client
        Drop,     // main -> other: end that client's connection
        Launch,   // main -> other: start Roblox for a shared account
        Close,    // main -> other: close a shared account's Roblox
        Result,   // other -> main: how the launch or close with this number went
        Leave,    // either way: this PC is no longer part of the team
    }

    /// <summary>
    /// The encrypted connection between two PCs of a team. Each message is its length, what it is, a number (a client's or a
    /// request's) and its content. Sending only queues, like <see cref="HiveConnection"/>: nothing ever waits for the other PC.
    /// </summary>
    internal sealed class TeamWire
    {
        private const int HeadLength = 13, SendTimeoutMs = 20000, SilentMs = 20000, BeatMs = 5000, Together = 64 * 1024;
        private const long MaxQueuedBytes = 128L * 1024 * 1024; // one PC can have many clients

        internal const int MaxStranger = 4 * 1024, MaxFromMember = 4 * 1024 * 1024, MaxFromMain = 64 * 1024 * 1024;

        private readonly SslStream Stream;
        private readonly Channel<byte[]> Outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource Ending = new CancellationTokenSource();
        private readonly Task Pumping;
        private long QueuedBytes;
        private int Queued, Closed;

        /// <summary>The longest message taken from the other PC. Small until it has shown who it is.</summary>
        public int Longest = MaxStranger;

        public bool IsClosed => Volatile.Read(ref Closed) == 1;

        /// <summary>Much still waits to be sent: what can wait should not be added yet.</summary>
        public bool IsBehind => Volatile.Read(ref QueuedBytes) > 8 * 1024 * 1024 || Volatile.Read(ref Queued) > 2000;

        /// <summary>So much waits that whoever still gets more is let go: one that is behind does not end the connection for the others.</summary>
        public bool IsFull => Volatile.Read(ref QueuedBytes) > MaxQueuedBytes / 4 * 3;

        /// <summary>The stream is ready to use, and this one's from now on.</summary>
        public TeamWire(SslStream Stream)
        {
            this.Stream = Stream;

            Pumping = Task.Run(Pump);
        }

        public void Send(TeamFrame Kind, long Number = 0, string Text = null) => Send(Kind, Number, Text == null ? ReadOnlySpan<byte>.Empty : Encoding.UTF8.GetBytes(Text));

        public void Send(TeamFrame Kind, long Number, ReadOnlySpan<byte> Content)
        {
            if (IsClosed) return;

            byte[] Frame = new byte[HeadLength + Content.Length];

            BinaryPrimitives.WriteInt32LittleEndian(Frame, Content.Length);
            Frame[4] = (byte)Kind;
            BinaryPrimitives.WriteInt64LittleEndian(Frame.AsSpan(5), Number);
            Content.CopyTo(Frame.AsSpan(HeadLength));

            Interlocked.Increment(ref Queued);

            if (Interlocked.Add(ref QueuedBytes, Frame.Length) > MaxQueuedBytes || !Outgoing.Writer.TryWrite(Frame)) Close(); // it stopped taking anything in
        }

        /// <summary>Sends what is queued, for at most this long, and then ends the connection. The other PC has a moment to end it first: what it did not read yet would be lost.</summary>
        public async Task Finish(int Milliseconds = 3000)
        {
            Outgoing.Writer.TryComplete();

            await Task.WhenAny(Pumping, Task.Delay(Milliseconds));

            if (!IsClosed)
                try { await Task.Delay(1500, Ending.Token); }
                catch (OperationCanceledException) { }

            Close();
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref Closed, 1) == 1) return;

            Outgoing.Writer.TryComplete();

            // Not on this thread: it may hold locks that whoever was reading needs as soon as it hears of this
            Task.Run(HangUp);

            void HangUp()
            {
                Ending.Cancel();
                Stream.Dispose();
            }
        }

        private async Task Pump()
        {
            byte[] Batch = ArrayPool<byte>.Shared.Rent(Together);

            try
            {
                while (true)
                {
                    using (CancellationTokenSource Quiet = CancellationTokenSource.CreateLinkedTokenSource(Ending.Token))
                    {
                        Quiet.CancelAfter(BeatMs);

                        try { if (!await Outgoing.Reader.WaitToReadAsync(Quiet.Token)) break; }
                        catch (OperationCanceledException) when (!Ending.IsCancellationRequested) { Send(TeamFrame.Beat); continue; }
                    }

                    using CancellationTokenSource Limit = CancellationTokenSource.CreateLinkedTokenSource(Ending.Token);
                    int Length = 0;

                    while (Outgoing.Reader.TryRead(out byte[] Next))
                    {
                        // Small ones leave together
                        if (Length + Next.Length > Together && Length > 0)
                        {
                            Limit.CancelAfter(SendTimeoutMs);
                            await Stream.WriteAsync(Batch.AsMemory(0, Length), Limit.Token);
                            Length = 0;
                        }

                        if (Next.Length > Together)
                            for (int At = 0; At < Next.Length; At += 1024 * 1024) // in pieces, each with its own time: a slow network is no reason to give up
                            {
                                Limit.CancelAfter(SendTimeoutMs);
                                await Stream.WriteAsync(Next.AsMemory(At, Math.Min(1024 * 1024, Next.Length - At)), Limit.Token);
                            }
                        else { Next.CopyTo(Batch, Length); Length += Next.Length; }

                        Interlocked.Decrement(ref Queued);
                        Interlocked.Add(ref QueuedBytes, -Next.Length);
                    }

                    if (Length == 0) continue;

                    Limit.CancelAfter(SendTimeoutMs);
                    await Stream.WriteAsync(Batch.AsMemory(0, Length), Limit.Token);
                }
            }
            catch (Exception x) when (IsGone(x)) { Close(); }
            catch (Exception x) { Program.Logger.Error($"Team: sending failed: {x}"); Close(); }
            finally
            {
                ArrayPool<byte>.Shared.Return(Batch, true);

                // An account keeps its last connection, and with it this one, until it connects again: what was still waiting must not stay
                while (Outgoing.Reader.TryRead(out _)) { }
            }
        }

        /// <summary>What an exception of the connection says when it only means that the other PC is gone.</summary>
        internal static bool IsGone(Exception x) => x is IOException || x is OperationCanceledException || x is ObjectDisposedException || x is SocketException || x is InvalidOperationException || x is System.Security.Authentication.AuthenticationException || x is System.ComponentModel.Win32Exception;

        /// <summary>The next message, or null when the connection ended or the other PC has been silent for too long. Beats are left out.</summary>
        public async Task<(TeamFrame Kind, long Number, byte[] Content)?> Read(int Milliseconds = SilentMs)
        {
            byte[] Head = new byte[HeadLength];

            try
            {
                while (true)
                {
                    using CancellationTokenSource Limit = CancellationTokenSource.CreateLinkedTokenSource(Ending.Token);

                    Limit.CancelAfter(Milliseconds);

                    await Stream.ReadExactlyAsync(Head, Limit.Token);

                    int Length = BinaryPrimitives.ReadInt32LittleEndian(Head);

                    if (Length < 0 || Length > Longest) { Close(); return null; }

                    byte[] Content = Length == 0 ? Array.Empty<byte>() : new byte[Length];

                    for (int At = 0; At < Length;)
                    {
                        Limit.CancelAfter(Milliseconds); // for each piece, as when sending

                        int Got = await Stream.ReadAsync(Content.AsMemory(At), Limit.Token);

                        if (Got == 0) { Close(); return null; }

                        At += Got;
                    }

                    if (Head[4] != (byte)TeamFrame.Beat) return ((TeamFrame)Head[4], BinaryPrimitives.ReadInt64LittleEndian(Head.AsSpan(5)), Content);
                }
            }
            catch (Exception x) when (IsGone(x)) { Close(); return null; }
        }
    }
}
