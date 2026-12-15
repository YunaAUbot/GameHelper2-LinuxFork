namespace ClickableTransparentOverlay
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    // One writer per authenticated connection. No socket writes or waits for
    // queue space on the render thread. A frame is replaceable; controls are not.
    internal sealed class NativeGpuTransport : IDisposable
    {
        private const int ControlCapacity = 16;
        private readonly object gate = new();
        private readonly int port;
        private readonly byte[] authentication;
        private readonly byte[] incoming = new byte[24];
        private readonly Queue<NativeGpuPacket> controls = new(ControlCapacity + 1);
        private NativeGpuPacket pendingFrame;
        private int controlsBeforeFrame;
        private int queuedPixelPackets;
        private int incomingCount;
        private int generation;
        private TcpClient? client;
        private NetworkStream? stream;
        private Thread? writer;
        private DateTime nextConnectAttempt = DateTime.MinValue;
        private bool reconnecting;
        private bool disposed;
        private long bytesSent;
        private long framesSent;
        private long framesSkipped;

        internal NativeGpuTransport(int port, byte[] authentication)
        {
            this.port = port;
            this.authentication = authentication;
        }

        internal long BytesSent => Interlocked.Read(ref this.bytesSent);
        internal long FramesSent => Interlocked.Read(ref this.framesSent);
        internal long FramesSkipped => Interlocked.Read(ref this.framesSkipped);
        internal void SkipFrame() => Interlocked.Increment(ref this.framesSkipped);
        internal bool IsConnected => this.Session != 0;
        internal int Session
        {
            get { lock (this.gate) return this.stream == null ? 0 : this.generation; }
        }

        internal bool WaitForReady(TimeSpan timeout)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < timeout)
            {
                StartReconnectIfNeeded();
                if (this.IsConnected) return true;
                Thread.Sleep(10);
            }
            return false;
        }

        internal bool TrySend(byte[] message)
        {
            var shutdown = message.Length == 4 && BinaryPrimitives.ReadUInt32LittleEndian(message) == NativeGpuFrameProtocol.ShutdownMagic;
            var queued = this.TryQueue(new NativeGpuPacket(message), this.Session, shutdown);
            if (!queued && !shutdown) this.StartReconnectIfNeeded();
            return queued;
        }

        // Takes ownership even on rejection. A rejected control stays pending
        // in the renderer; its transfer state advances only on successful enqueue.
        internal bool TryQueue(NativeGpuPacket packet, int session, bool shutdown = false)
        {
            lock (this.gate)
            {
                if (this.disposed || this.stream == null || this.generation != session ||
                    packet.Length is < 4 or > NativeGpuFrameProtocol.MaxPacketBytes)
                {
                    packet.Release();
                    return false;
                }
                if (packet.IsFrame)
                {
                    this.DiscardFrameLocked();
                    this.pendingFrame = packet;
                    // Replacing an old frame moves the new one behind *all* its
                    // preceding controls, including texture deletes and uploads.
                    this.controlsBeforeFrame = this.controls.Count;
                }
                else
                {
                    // A tiny last chunk can retain an entire removed texture.
                    // Bound those references separately from control headers.
                    if (this.controls.Count >= ControlCapacity + (shutdown ? 1 : 0)) return false;
                    if (!packet.Pixels.IsEmpty)
                    {
                        if (this.queuedPixelPackets >= 2) return false;
                        this.queuedPixelPackets++;
                    }
                    if (shutdown) this.DiscardFrameLocked();
                    this.controls.Enqueue(packet);
                }
                Monitor.PulseAll(this.gate);
                return true;
            }
        }

        private void DiscardFrameLocked()
        {
            if (!this.pendingFrame.IsFrame) return;
            this.pendingFrame.Release();
            this.pendingFrame = default;
            this.SkipFrame();
        }

        private void WriteLoop(NetworkStream connection)
        {
            Span<byte> length = stackalloc byte[4];
            try
            {
                while (true)
                {
                    NativeGpuPacket packet;
                    lock (this.gate)
                    {
                        while (this.stream == connection && !this.disposed && !this.pendingFrame.IsFrame && this.controls.Count == 0)
                            Monitor.Wait(this.gate);
                        if (this.stream != connection) return;
                        if (this.pendingFrame.IsFrame && this.controlsBeforeFrame == 0)
                        {
                            packet = this.pendingFrame;
                            this.pendingFrame = default;
                        }
                        else if (this.controls.TryDequeue(out packet))
                        {
                            if (this.pendingFrame.IsFrame) this.controlsBeforeFrame--;
                            if (!packet.Pixels.IsEmpty) this.queuedPixelPackets--;
                        }
                        else return;
                    }
                    try
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(length, packet.Length);
                        connection.Write(length);
                        connection.Write(packet.Header.Span);
                        if (!packet.Pixels.IsEmpty) connection.Write(packet.Pixels.Span);
                        Interlocked.Add(ref this.bytesSent, packet.Length + 4);
                        if (packet.IsFrame) Interlocked.Increment(ref this.framesSent);
                    }
                    finally { packet.Release(); }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                lock (this.gate)
                {
                    if (this.stream == connection) this.DisposeConnectionLocked();
                }
            }
        }

        internal bool TryReadEvent(out uint kind, out int code, out bool down, out uint value, out uint value2)
        {
            kind = 0; code = 0; down = false; value = 0; value2 = 0;
            lock (this.gate)
            {
                try
                {
                    if (this.stream == null || this.client == null) return false;
                    var available = Math.Min(this.client.Available, this.incoming.Length - this.incomingCount);
                    if (available == 0) return false;
                    var read = this.stream.Read(this.incoming, this.incomingCount, available);
                    if (read == 0) throw new EndOfStreamException();
                    this.incomingCount += read;
                    if (this.incomingCount < this.incoming.Length) return false;
                    this.incomingCount = 0;
                    var message = this.incoming.AsSpan();
                    if (BinaryPrimitives.ReadInt32LittleEndian(message) != 20)
                    {
                        this.DisposeConnectionLocked();
                        return false;
                    }
                    kind = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
                    if (kind != NativeGpuFrameProtocol.MouseInputMagic && kind != NativeGpuFrameProtocol.KeyInputMagic &&
                        kind != NativeGpuFrameProtocol.WindowStateMagic && kind != NativeGpuFrameProtocol.NativeTextureAckMagic) return false;
                    code = BinaryPrimitives.ReadInt32LittleEndian(message[8..]);
                    down = BinaryPrimitives.ReadUInt32LittleEndian(message[12..]) != 0;
                    value = BinaryPrimitives.ReadUInt32LittleEndian(message[16..]);
                    value2 = BinaryPrimitives.ReadUInt32LittleEndian(message[20..]);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    this.DisposeConnectionLocked();
                    return false;
                }
            }
        }

        internal void StartReconnectIfNeeded()
        {
            lock (this.gate)
            {
                if (this.disposed || this.stream != null || this.reconnecting || DateTime.UtcNow < this.nextConnectAttempt) return;
                this.reconnecting = true;
                this.nextConnectAttempt = DateTime.UtcNow.AddMilliseconds(500);
            }
            _ = Task.Run(this.ConnectAndAuthenticate);
        }

        private void ConnectAndAuthenticate()
        {
            TcpClient? candidate = null;
            try
            {
                candidate = new TcpClient { NoDelay = true, SendTimeout = 1000, ReceiveTimeout = 1000 };
                var connect = candidate.ConnectAsync("127.0.0.1", this.port);
                if (!connect.Wait(1000)) return;
                var connection = candidate.GetStream();
                var auth = new byte[8 + this.authentication.Length];
                BinaryPrimitives.WriteInt32LittleEndian(auth, auth.Length - 4);
                BinaryPrimitives.WriteUInt32LittleEndian(auth.AsSpan(4), NativeGpuFrameProtocol.AuthMagic);
                this.authentication.CopyTo(auth, 8);
                connection.Write(auth);
                Span<byte> response = stackalloc byte[4];
                connection.ReadExactly(response);
                if (BinaryPrimitives.ReadUInt32LittleEndian(response) != NativeGpuFrameProtocol.ReadyMagic) return;

                lock (this.gate)
                {
                    if (this.disposed) return;
                    this.writer = new Thread(() => this.WriteLoop(connection)) { IsBackground = true, Name = "Native GPU writer" };
                    this.writer.Start();
                    this.generation++;
                    this.client = candidate;
                    this.stream = connection;
                    candidate = null;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or AggregateException) { }
            finally
            {
                candidate?.Dispose();
                lock (this.gate) this.reconnecting = false;
            }
        }

        private void DisposeConnectionLocked()
        {
            this.stream = null;
            this.client?.Dispose();
            this.client = null;
            this.incomingCount = 0;
            this.controls.Clear();
            this.queuedPixelPackets = 0;
            this.DiscardFrameLocked();
            Monitor.PulseAll(this.gate);
        }

        public void Dispose()
        {
            lock (this.gate)
            {
                if (this.disposed) return;
                this.disposed = true;
                Monitor.PulseAll(this.gate);
            }
            // Give the authenticated shutdown packet a bounded drain window.
            this.writer?.Join(250);
            lock (this.gate) this.DisposeConnectionLocked();
        }
    }
}
