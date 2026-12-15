using System;
using System.Diagnostics;
using System.Globalization;

namespace ClickableTransparentOverlay
{
    internal enum NativeWindowState { Foreground, Background, Minimized }

    internal sealed class NativeGpuFramePacing
    {
        private readonly int? foreground = ReadOverride("GAMEHELPER2_NATIVE_FOREGROUND_FPS_LIMIT");
        private readonly int? background = ReadOverride("GAMEHELPER2_NATIVE_BACKGROUND_FPS_LIMIT");
        private readonly int? minimized = ReadOverride("GAMEHELPER2_NATIVE_MINIMIZED_FPS_LIMIT");
        private NativeWindowState previousState;
        private int previousLimit = -1;
        private long nextPresent;

        private static int? ReadOverride(string name) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var fps)
                && fps is >= 0 and <= 240 ? fps : null;

        internal bool ShouldPresent(NativeWindowState state, Overlay overlay, bool force)
        {
            var limit = state switch
            {
                NativeWindowState.Minimized => this.minimized ?? overlay.MinimizedFPSLimit,
                NativeWindowState.Background => this.background ?? overlay.BackgroundFPSLimit,
                _ => this.foreground ?? overlay.FPSLimit,
            };
            var now = Stopwatch.GetTimestamp();
            if (force || limit != this.previousLimit || state != this.previousState)
            {
                this.nextPresent = now;
                this.previousState = state;
                this.previousLimit = limit;
            }
            if (limit <= 0) return true;
            if (now < this.nextPresent) return false;

            // Advance from the deadline rather than the current tick to avoid
            // quantizing a 30 Hz cap down to 20 Hz on slightly early 60 Hz ticks.
            var interval = Stopwatch.Frequency / Math.Min(limit, 240);
            this.nextPresent += interval;
            if (this.nextPresent <= now) this.nextPresent = now + interval;
            return true;
        }

        internal static int ResolveFrameLimit(string? configuredValue, int fallback)
        {
            if (int.TryParse(configuredValue, NumberStyles.None, CultureInfo.InvariantCulture, out var configured) &&
                configured is >= 0 and <= 240)
            {
                return configured;
            }

            return fallback is >= 0 and <= 240 ? fallback : 60;
        }

        internal static int RemainingSleepMilliseconds(int framesPerSecond, double elapsedMilliseconds)
        {
            if (framesPerSecond <= 0 || !double.IsFinite(elapsedMilliseconds) || elapsedMilliseconds < 0)
            {
                return 0;
            }

            var remaining = (1000.0 / framesPerSecond) - elapsedMilliseconds;
            return remaining > 1 ? (int)remaining : 0;
        }
    }
}
