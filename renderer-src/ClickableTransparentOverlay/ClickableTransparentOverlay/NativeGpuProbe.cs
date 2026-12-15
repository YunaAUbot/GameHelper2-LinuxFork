namespace ClickableTransparentOverlay
{
    using System;
    using System.Diagnostics;
    using System.Drawing;
    using System.IO;
    using System.Net;
    using System.Net.Sockets;
    using System.Security.Cryptography;

    // Lifecycle bridge for the default Linux renderer. The visible ARGB GLX
    // surface receives compact ImGui geometry and replaces Wine's host HWND.
    internal sealed class NativeGpuProbe
    {
        private static string heartbeatWindowsPath;
        private static NativeGpuHeartbeat heartbeat;
        private static NativeGpuTransport transport;
        private static bool fontSent;
        private static bool? interactive;
        private static bool? keyboardCapture;
        private static bool menuInput;
        private static int session;
        internal static long BytesSent => transport?.BytesSent ?? 0;
        internal static long FramesSent => transport?.FramesSent ?? 0;
        internal static long FramesSkipped => transport?.FramesSkipped ?? 0;
        internal static NativeWindowState WindowState { get; private set; }
        internal static bool NeedsPresent { get; private set; }
        private NativeGpuProbe() { }

        internal static bool TryStart(Rectangle bounds)
        {
            try
            {
                var baseDirectory = AppContext.BaseDirectory;
                if (!baseDirectory.StartsWith("Z:\\", StringComparison.OrdinalIgnoreCase)) return false;
                var helper = Path.Combine(baseDirectory, "gamehelper2-gpu-overlay");
                if (!File.Exists(helper)) return false;
                var unixHelper = "/" + helper.Substring(3).Replace('\\', '/');
                var ownerSetting = Environment.GetEnvironmentVariable("GAMEHELPER2_OVERLAY_OWNER_PID");
                var heartbeatSetting = Environment.GetEnvironmentVariable("GAMEHELPER2_OVERLAY_HEARTBEAT");
                var ownerPid = 0;
                if (ownerSetting is not null &&
                    (!int.TryParse(ownerSetting, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out ownerPid) || ownerPid <= 0))
                    throw new ArgumentException("Invalid overlay owner PID");
                var unixHeartbeat = heartbeatSetting ?? $"/tmp/gamehelper2-gpu-overlay-{Environment.ProcessId}.alive";
                // Reject Windows separators, quoting/control characters and traversal:
                // this path is passed through start.exe and mapped onto Wine's Z drive.
                if (!unixHeartbeat.StartsWith("/", StringComparison.Ordinal) ||
                    unixHeartbeat.StartsWith("//", StringComparison.Ordinal) ||
                    unixHeartbeat.IndexOfAny(new[] { '\\', '"', ':', '*', '?', '<', '>', '|' }) >= 0)
                    throw new ArgumentException("Invalid overlay heartbeat path");
                foreach (var character in unixHeartbeat)
                    if (char.IsControl(character))
                        throw new ArgumentException("Invalid overlay heartbeat path");
                foreach (var segment in unixHeartbeat.Split('/'))
                    if (segment == "." || segment == "..")
                        throw new ArgumentException("Invalid overlay heartbeat path");
                if (unixHeartbeat.EndsWith("/", StringComparison.Ordinal))
                    throw new ArgumentException("Invalid overlay heartbeat path");
                heartbeatWindowsPath = @"Z:" + unixHeartbeat.Replace('/', '\\');
                heartbeat = new NativeGpuHeartbeat(heartbeatWindowsPath, bounds, TimeSpan.FromSeconds(1));
                using var reservation = new TcpListener(IPAddress.Loopback, 0);
                reservation.Start();
                var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
                // The listener only selects a collision-free port.  Release it
                // before the native helper binds the same loopback endpoint.
                reservation.Stop();
                var token = RandomNumberGenerator.GetBytes(32);
                transport = new NativeGpuTransport(port, token);
                _ = Process.Start(new ProcessStartInfo
                {
                    FileName = @"C:\\windows\\system32\\start.exe",
                    // Zero disables the native helper's legacy wall-clock expiry.
                    // Authenticated shutdown plus the owner heartbeat still bound
                    // cleanup without making every healthy overlay die after an hour.
                    Arguments = $"/unix \"{unixHelper}\" {bounds.X} {bounds.Y} {bounds.Width} {bounds.Height} 0 \"{unixHeartbeat}\" {port} {Convert.ToHexString(token)} {ownerPid}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                if (transport.WaitForReady(TimeSpan.FromSeconds(3)))
                {
                    session = transport.Session;
                    return true;
                }
                Stop();
                return false;
            }
            catch { Stop(); return false; }
        }

        internal static void Pulse(Rectangle bounds)
        {
            heartbeat?.Update(bounds, menuInput);
        }

        internal static void ToggleMenuInput() => menuInput = !menuInput;

        internal static void InvalidateFont()
        {
            fontSent = false;
            NeedsPresent = true;
        }

        private static bool TransferAssets(ImGuiRenderer renderer, out IntPtr fontTexture)
        {
            var font = renderer.GetNativeFontAtlas();
            fontTexture = font.TextureId;
            if (session == 0) return false;
            if (!fontSent && font.Pixels.Length > 0)
            {
                if (!transport.TryQueue(NativeGpuFrameProtocol.SerializeFont(font.Pixels, font.Width, font.Height), session)) return false;
                fontSent = true;
            }
            while (renderer.TryPeekNativeTextureDelete(out var textureId))
            {
                if (!transport.TryQueue(NativeGpuFrameProtocol.SerializeTextureDelete(textureId), session)) return false;
                renderer.MarkNativeTextureDeleteInFlight(textureId);
            }
            if (renderer.NextNativeTexture is { } texture)
            {
                var message = NativeGpuFrameProtocol.SerializeTexture(texture.Id.ToInt64(), texture.Pixels, texture.Width, texture.Height, texture.UploadOffset);
                if (!transport.TryQueue(message, session)) return false;
                renderer.MarkNativeTextureChunkSent(texture.Id, message.Pixels.Length);
            }
            return true;
        }

        internal static void SkipPresent(ImGuiRenderer renderer)
        {
            TransferAssets(renderer, out _);
            transport.SkipFrame();
        }

        internal static void Present(ImGuiNET.ImDrawDataPtr drawData, ImGuiRenderer renderer)
        {
            if (TransferAssets(renderer, out var fontTexture) &&
                transport.TryQueue(NativeGpuFrameProtocol.Serialize(drawData, fontTexture), session))
                NeedsPresent = false;
            else
                transport.SkipFrame();
        }

        internal static void SetInteractive(bool wantsInput)
        {
            if (session == 0 || interactive == wantsInput) return;
            if (transport.TryQueue(NativeGpuFrameProtocol.SerializeMode(NativeGpuFrameProtocol.InputModeMagic, wantsInput), session))
            {
                interactive = wantsInput;
                NeedsPresent = true;
            }
        }

        internal static void SetKeyboardCapture(bool wantsInput)
        {
            if (session == 0 || keyboardCapture == wantsInput) return;
            if (transport.TryQueue(NativeGpuFrameProtocol.SerializeMode(NativeGpuFrameProtocol.KeyboardModeMagic, wantsInput), session))
            {
                keyboardCapture = wantsInput;
                NeedsPresent = true;
            }
        }

        internal static void PollInput(ImGuiInputHandler input, ImGuiRenderer renderer)
        {
            var current = transport.Session;
            if (current != session)
            {
                if (session != 0) PrepareReconnect(input, renderer);
                session = current;
            }
            if (session == 0)
            {
                transport.StartReconnectIfNeeded();
                return;
            }
            while (transport.TryReadEvent(out var kind, out var code, out var down, out var value, out var value2))
            {
                if (kind == NativeGpuFrameProtocol.WindowStateMagic)
                {
                    WindowState = (NativeWindowState)code;
                    continue;
                }
                if (kind == NativeGpuFrameProtocol.KeyInputMagic)
                {
                    input.AddNativeKey((uint)code, down, value);
                    continue;
                }
                if (kind == NativeGpuFrameProtocol.NativeTextureAckMagic)
                {
                    var textureId = (long)value | ((long)value2 << 32);
                    if (code == 1) renderer.AcknowledgeNativeTexture(new IntPtr(textureId), down);
                    else if (code == 2) renderer.AcknowledgeNativeTextureDelete(textureId, down);
                    continue;
                }
                input.AddNativeMousePosition(BitConverter.Int32BitsToSingle((int)value), BitConverter.Int32BitsToSingle((int)value2));
                switch (code)
                {
                    case -2: if (down) input.AddNativeMouseWheel(0, 1); break;
                    case -3: if (down) input.AddNativeMouseWheel(0, -1); break;
                    case -4: if (down) input.AddNativeMouseWheel(-1, 0); break;
                    case -5: if (down) input.AddNativeMouseWheel(1, 0); break;
                    default: input.AddNativeMouseButton(code, down); break;
                }
            }
        }

        internal static bool IsConnected => transport?.IsConnected == true;

        internal static void PrepareReconnect(ImGuiInputHandler input, ImGuiRenderer renderer)
        {
            interactive = null;
            keyboardCapture = null;
            InvalidateFont();
            WindowState = NativeWindowState.Foreground;
            input.ResetNativeInput();
            renderer.ResetNativeTransferStateForReconnect();
        }

        internal static void Stop()
        {
            transport?.TrySend(NativeGpuFrameProtocol.SerializeShutdown());
            transport?.Dispose();
            transport = null;
            session = 0;
            WindowState = NativeWindowState.Foreground;
            NeedsPresent = false;
            heartbeat?.Dispose(); heartbeat = null;
            if (heartbeatWindowsPath is not null)
            {
                try { File.WriteAllText(heartbeatWindowsPath, "-1 0 0 0 0 0\n"); } catch { }
            }
            fontSent = false; interactive = null; keyboardCapture = null; menuInput = false;
            NativeKeyState.Reset();
            heartbeatWindowsPath = null;
        }
    }
}
