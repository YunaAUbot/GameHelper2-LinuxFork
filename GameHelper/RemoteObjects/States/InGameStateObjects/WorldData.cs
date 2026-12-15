// <copyright file="WorldData.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.RemoteObjects.States.InGameStateObjects
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;
    using Coroutine;
    using GameHelper.CoroutineEvents;
    using GameHelper.RemoteObjects.FilesStructures;
    using GameOffsets.Natives;
    using GameOffsets.Objects.States.InGameState;
    using ImGuiNET;

    /// <summary>
    ///     Points to InGameState -> WorldData object.
    /// </summary>
    public class WorldData : RemoteObjectBase
    {
        private IntPtr areaDetailsPtrCache = IntPtr.Zero;
        /// <summary>
        ///     Wrapper for the World-to-Screen matrix. Wrapped in a sealed class
        ///     so we can swap it atomically via Volatile.Write — a 64-byte struct
        ///     write is not atomic on x64, which produces torn matrices for
        ///     concurrent WorldToScreen readers (audit F-131).
        /// </summary>
        private sealed class MatrixSnap(Matrix4x4 matrix)
        {
            public readonly Matrix4x4 M = matrix;
        }
        private MatrixSnap matrixSnap = new(Matrix4x4.Identity);

        /// <summary>
        ///     Gets the Area Details.
        /// </summary>
        public WorldAreaDat AreaDetails { get; } = new(IntPtr.Zero);

        /// <summary>
        ///     Converts the World position to Screen location.
        /// </summary>
        /// <param name="worldPosition">3D world position of the entity.</param>
        /// <returns>screen location of the entity.</returns>
        public Vector2 WorldToScreen(StdTuple3D<float> worldPosition) =>
            this.WorldToScreen(worldPosition, worldPosition.Z);

        /// <summary>
        ///     Converts the World position to Screen location.
        /// </summary>
        /// <param name="worldPosition">3D world position of the entity.</param>
        /// <param name="height">height value (e.g. terrain heigh or entity Z axis)</param>
        /// <returns>screen location of the entity.</returns>
        public Vector2 WorldToScreen(StdTuple3D<float> worldPosition, float height) =>
            this.WorldToScreen(new Vector2(worldPosition.X, worldPosition.Y), height);

        /// <summary>Projects a world position, returning zero if projection is unavailable.</summary>
        public Vector2 WorldToScreen(Vector2 worldPosition, float height) =>
            this.TryWorldToScreen(worldPosition, height, out var screen) ? screen : Vector2.Zero;

        /// <summary>
        /// Projects a point in front of the camera. Off-screen coordinates are valid:
        /// callers can clip the entire bar or line instead of discarding its anchor.
        /// </summary>
        public bool TryWorldToScreen(Vector2 worldPosition, float height, out Vector2 screen)
        {
            screen = default;
            if (this.Address == IntPtr.Zero)
            {
                return false;
            }

            ref readonly var matrix = ref System.Threading.Volatile.Read(ref this.matrixSnap).M;
            double x = worldPosition.X, y = worldPosition.Y, z = height;
            var w = x * matrix.M14 + y * matrix.M24 + z * matrix.M34 + matrix.M44;
            if (!(w > 0) || !double.IsFinite(w))
            {
                return false;
            }

            var window = Core.Process.WindowArea;
            if (window.Width <= 0 || window.Height <= 0)
            {
                return false;
            }

            // Preserve the original double-precision dot products and pixel rounding.
            var clipX = x * matrix.M11 + y * matrix.M21 + z * matrix.M31 + matrix.M41;
            var clipY = x * matrix.M12 + y * matrix.M22 + z * matrix.M32 + matrix.M42;
            var sx = (float)Math.Round((clipX / w + 1) * (window.Width / 2f), 6, MidpointRounding.ToNegativeInfinity);
            var sy = (float)Math.Round((1 - clipY / w) * (window.Height / 2f), 6, MidpointRounding.ToNegativeInfinity);
            if (!float.IsFinite(sx) || !float.IsFinite(sy))
            {
                return false;
            }

            screen = new Vector2(sx, sy);
            return true;
        }

        /// <summary>
        ///     Initializes a new instance of the <see cref="WorldData" /> class.
        /// </summary>
        /// <param name="address">address of the remote memory object.</param>
        internal WorldData(IntPtr address)
            : base(address)
        {
            Core.CoroutinesRegistrar.Add(CoroutineHandler.Start(
                this.OnPerFrame(), "[AreaInstance] Update World Data"));
        }

        /// <summary>
        ///     Converts the <see cref="WorldData" /> class data to ImGui.
        /// </summary>
        internal override void ToImGui()
        {
            base.ToImGui();
            if (ImGui.TreeNode("WindowToScreenMatrix"))
            {
                var d = System.Threading.Volatile.Read(ref this.matrixSnap).M;
                ImGui.Text($"{d.M11:0.00}\t{d.M12:0.00}\t{d.M13:0.00}\t{d.M14:0.00}");
                ImGui.Text($"{d.M21:0.00}\t{d.M22:0.00}\t{d.M23:0.00}\t{d.M24:0.00}");
                ImGui.Text($"{d.M31:0.00}\t{d.M32:0.00}\t{d.M33:0.00}\t{d.M34:0.00}");
                ImGui.Text($"{d.M41:0.00}\t{d.M42:0.00}\t{d.M43:0.00}\t{d.M44:0.00}");
                ImGui.TreePop();
            }
        }

        /// <inheritdoc />
        protected override void CleanUpData()
        {
            this.areaDetailsPtrCache = IntPtr.Zero;
            this.AreaDetails.Address = IntPtr.Zero;
            System.Threading.Volatile.Write(ref this.matrixSnap, new MatrixSnap(Matrix4x4.Identity));
        }

        /// <inheritdoc />
        protected override void UpdateData(bool hasAddressChanged)
        {
            var reader = Core.Process.Handle;
            var data = reader.ReadMemory<WorldDataOffset>(this.Address);
            if (this.areaDetailsPtrCache != data.WorldAreaDetailsPtr)
            {
                var areaInfo = reader.ReadMemory<WorldAreaDetailsStruct>(data.WorldAreaDetailsPtr);
                this.AreaDetails.Address = areaInfo.WorldAreaDetailsRowPtr;
                this.areaDetailsPtrCache = data.WorldAreaDetailsPtr;
            }

            System.Threading.Volatile.Write(ref this.matrixSnap, new MatrixSnap(data.CameraStructurePtr.WorldToScreenMatrix));
        }

        private IEnumerator<Wait> OnPerFrame()
        {
            while (true)
            {
                yield return new Wait(GameHelperEvents.PostPerFrameDataUpdate);
                if (this.Address != IntPtr.Zero)
                {
                    this.UpdateData(false);
                }
            }
        }
    }
}
