namespace ClickableTransparentOverlay
{
    using System;
    using System.Buffers;
    using System.Buffers.Binary;
    using ImGuiNET;

    // Only geometry needs a snapshot: the atlas and texture pixels are immutable
    // and can be retained by the writer until the corresponding header is sent.
    internal readonly struct NativeGpuPacket
    {
        internal readonly ReadOnlyMemory<byte> Header;
        internal readonly ReadOnlyMemory<byte> Pixels;
        private readonly byte[]? rented;

        internal NativeGpuPacket(byte[] header, ReadOnlyMemory<byte> pixels = default)
        {
            this.Header = header;
            this.Pixels = pixels;
        }

        internal NativeGpuPacket(byte[] frame, int bytes)
        {
            this.Header = frame.AsMemory(0, bytes);
            this.rented = frame;
        }

        internal bool IsFrame => this.rented != null;
        internal int Length => this.Header.Length + this.Pixels.Length;
        internal void Release()
        {
            if (this.rented != null) ArrayPool<byte>.Shared.Return(this.rented);
        }
    }

    internal static unsafe class NativeGpuFrameProtocol
    {
        internal const int MaxPacketBytes = 64 * 1024 * 1024;
        internal const int MaxNativeTextureChunkBytes = 256 * 1024;
        internal const uint FrameMagic = 0x31464745; // "EGF1"
        internal const uint FontMagic = 0x31415445; // "ETA1"
        internal const uint NativeTextureMagic = 0x31585445; // "ETX1"
        internal const uint NativeTextureDeleteMagic = 0x31445445; // "ETD1"
        internal const uint NativeTextureAckMagic = 0x314B5458; // "XTK1"
        internal const uint InputModeMagic = 0x31435345; // "ESC1"
        internal const uint MouseInputMagic = 0x31494E45; // "ENI1"
        internal const uint KeyboardModeMagic = 0x314B5345; // "ESK1"
        internal const uint KeyInputMagic = 0x314B4E45; // "ENK1"
        internal const uint WindowStateMagic = 0x31575345; // "ESW1"
        internal const uint ShutdownMagic = 0x31545845; // "EXT1"
        internal const uint AuthMagic = 0x31485541; // "AUH1"
        internal const uint ReadyMagic = 0x31594452; // "RDY1"

        internal static byte[] SerializeShutdown() => BitConverter.GetBytes(ShutdownMagic);

        internal static NativeGpuPacket SerializeMode(uint magic, bool enabled)
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, magic);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), enabled ? 1 : 0);
            return new NativeGpuPacket(bytes);
        }

        internal static NativeGpuPacket SerializeFont(byte[] pixels, int width, int height)
        {
            var bytes = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, FontMagic);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), width);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), height);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), pixels.Length);
            return new NativeGpuPacket(bytes, pixels);
        }

        internal static NativeGpuPacket SerializeTexture(long textureId, byte[] pixels, int width, int height, int offset)
        {
            if (textureId <= 1 || width <= 0 || height <= 0 || pixels.Length != checked(width * height * 4) || offset < 0 || offset >= pixels.Length)
                throw new ArgumentException("Invalid native texture.");
            var chunkBytes = Math.Min(MaxNativeTextureChunkBytes, pixels.Length - offset);
            var bytes = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, NativeTextureMagic);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), textureId);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), width);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), height);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), pixels.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), offset);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), chunkBytes);
            return new NativeGpuPacket(bytes, pixels.AsMemory(offset, chunkBytes));
        }

        internal static NativeGpuPacket SerializeTextureDelete(long textureId)
        {
            if (textureId <= 1) throw new ArgumentException("Invalid native texture.");
            var bytes = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, NativeTextureDeleteMagic);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), textureId);
            return new NativeGpuPacket(bytes);
        }

        internal static NativeGpuPacket Serialize(ImDrawDataPtr data, IntPtr fontTexture)
        {
            const int frameHeader = 32, listHeader = 12, commandBytes = 36;
            var packetBytes = frameHeader + (long)listHeader * data.CmdListsCount +
                (long)data.TotalVtxCount * sizeof(ImDrawVert) + (long)data.TotalIdxCount * sizeof(ushort);
            for (var i = 0; i < data.CmdListsCount; i++) packetBytes += (long)commandBytes * data.CmdLists[i].CmdBuffer.Size;
            if (packetBytes > MaxPacketBytes) return default;
            var size = (int)packetBytes;

            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                Span<byte> dst = buffer.AsSpan(0, size);
                BinaryPrimitives.WriteUInt32LittleEndian(dst, FrameMagic);
                BinaryPrimitives.WriteInt32LittleEndian(dst[4..], data.TotalVtxCount);
                BinaryPrimitives.WriteInt32LittleEndian(dst[8..], data.TotalIdxCount);
                BinaryPrimitives.WriteInt32LittleEndian(dst[12..], data.CmdListsCount);
                BinaryPrimitives.WriteSingleLittleEndian(dst[16..], data.DisplayPos.X);
                BinaryPrimitives.WriteSingleLittleEndian(dst[20..], data.DisplayPos.Y);
                BinaryPrimitives.WriteSingleLittleEndian(dst[24..], data.DisplaySize.X);
                BinaryPrimitives.WriteSingleLittleEndian(dst[28..], data.DisplaySize.Y);
                dst = dst[frameHeader..];
                for (var i = 0; i < data.CmdListsCount; i++)
                {
                    var list = data.CmdLists[i];
                    var vertices = list.VtxBuffer;
                    var indices = list.IdxBuffer;
                    var commands = list.CmdBuffer;
                    BinaryPrimitives.WriteInt32LittleEndian(dst, vertices.Size);
                    BinaryPrimitives.WriteInt32LittleEndian(dst[4..], indices.Size);
                    BinaryPrimitives.WriteInt32LittleEndian(dst[8..], commands.Size);
                    dst = dst[listHeader..];
                    var vb = new ReadOnlySpan<byte>((void*)vertices.Data, vertices.Size * sizeof(ImDrawVert));
                    vb.CopyTo(dst);
                    dst = dst[vb.Length..];
                    var ib = new ReadOnlySpan<byte>((void*)indices.Data, indices.Size * sizeof(ushort));
                    ib.CopyTo(dst);
                    dst = dst[ib.Length..];
                    for (var j = 0; j < commands.Size; j++)
                    {
                        var command = commands[j];
                        BinaryPrimitives.WriteUInt32LittleEndian(dst, command.ElemCount);
                        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..], command.IdxOffset);
                        BinaryPrimitives.WriteUInt32LittleEndian(dst[8..], command.VtxOffset);
                        var clip = command.ClipRect;
                        BinaryPrimitives.WriteSingleLittleEndian(dst[12..], clip.X);
                        BinaryPrimitives.WriteSingleLittleEndian(dst[16..], clip.Y);
                        BinaryPrimitives.WriteSingleLittleEndian(dst[20..], clip.Z);
                        BinaryPrimitives.WriteSingleLittleEndian(dst[24..], clip.W);
                        var texture = command.GetTexID();
                        BinaryPrimitives.WriteInt64LittleEndian(dst[28..], texture == fontTexture ? 1L : texture.ToInt64());
                        dst = dst[commandBytes..];
                    }
                }
                return new NativeGpuPacket(buffer, size - dst.Length);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buffer);
                throw;
            }
        }
    }
}
