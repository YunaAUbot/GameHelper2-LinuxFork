// <copyright file="ItemService.cs" company="GameHelper">
// Copyright (c) GameHelper. All rights reserved.
// </copyright>

namespace GameHelper.Plugin
{
    using System;
    using System.Diagnostics.CodeAnalysis;
    using System.Numerics;
    using GameHelper.Cache;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.UiElement;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using GameOffsets.Objects.UiElement;

    /// <summary>Shared, read-only decoding for ground items and UI slots.</summary>
    public static class ItemService
    {
        public const int DefaultSlotOffset = 1248;

        // Parent caches subscribe to host coroutines for their entire lifetime. Keep one
        // per panel, not one per plugin activation, UI rebuild or area transition.
        private static readonly Lazy<SlotGeometry> FirstPanel = new(() => new SlotGeometry("p1"));
        private static readonly Lazy<SlotGeometry> SecondPanel = new(() => new SlotGeometry("p2"));

        public static SlotGeometry GetSlotGeometry(bool secondPlayer) =>
            secondPlayer ? SecondPanel.Value : FirstPanel.Value;

        public sealed class SlotGeometry
        {
            private readonly UiElementParents parents;

            internal SlotGeometry(string name)
            {
                this.parents = new UiElementParents(null, GameStateTypes.InGameState, GameStateTypes.EscapeState, name);
            }

            public void Clear() => this.parents.Clear();

            public void Refresh() => this.parents.UpdateAllParentsParallel();

            public bool TryGetRect(nint address, in UiElementBaseOffset data, out Vector2 position, out Vector2 size)
            {
                position = size = default;
                if (address == 0 || data.Self != 0 && data.Self != address || !UiElementBaseFuncs.IsVisibleChecker(data.Flags))
                {
                    return false;
                }

                var element = new UiElementBase(address, this.parents, initialize: false);
                element.InitializeCachedParent(data);
                position = element.Position;
                size = element.Size;
                return position != Vector2.Zero && size.X > 0 && size.Y > 0 &&
                    float.IsFinite(position.X) && float.IsFinite(position.Y) &&
                    float.IsFinite(size.X) && float.IsFinite(size.Y);
            }
        }

        public static bool TryReadElement(nint address, out UiElementBaseOffset element) =>
            Core.Process.Handle.TryReadMemory(address, out element) && (element.Self == 0 || element.Self == address);

        public static nint[] ReadChildren(in UiElementBaseOffset element)
        {
            var vector = element.ChildrensPtr;
            var bytes = vector.Last.ToInt64() - vector.First.ToInt64();
            return bytes > 0 && bytes <= 20000 * IntPtr.Size
                ? Core.Process.Handle.ReadStdVector<nint>(vector) : Array.Empty<nint>();
        }

        /// <summary>Reads the candidate only. Speculative UI pointers must still be validated.</summary>
        public static nint ReadSlotCandidate(nint elementAddress, int offset = DefaultSlotOffset) =>
            elementAddress != 0 && Core.Process.Handle.TryReadMemory<nint>(elementAddress + offset, out var itemAddress)
                ? itemAddress : 0;

        /// <summary>Constructs a fresh item for a known item pointer, never reusing an old component cache.</summary>
        public static Item? ReadFreshItem(nint itemAddress)
        {
            if (!SafeMemoryHandle.IsValidAddress(itemAddress))
            {
                return null;
            }

            var item = new Item(itemAddress);
            return item.IsValid && !string.IsNullOrEmpty(item.Path) && item.Path.StartsWith("Metadata/Items", StringComparison.OrdinalIgnoreCase)
                ? item : null;
        }

        /// <summary>Validates an untrusted slot pointer and rejects an item that changed during decoding.</summary>
        public static bool TryReadSlotItem(nint itemAddress, [NotNullWhen(true)] out Item? item, out string failureReason)
        {
            item = null;
            if (!PluginUiElementReflection.TryValidateItemAddress(itemAddress, out var path, out failureReason))
            {
                return false;
            }

            var fresh = ReadFreshItem(itemAddress);
            if (fresh == null || !string.Equals(fresh.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                failureReason = "item changed after validation";
                return false;
            }

            item = fresh;
            return true;
        }
    }
}
