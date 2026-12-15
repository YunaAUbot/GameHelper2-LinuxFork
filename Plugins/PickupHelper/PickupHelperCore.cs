// <copyright file="PickupHelperCore.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace PickupHelper
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using ClickableTransparentOverlay.Win32;
    using GameHelper;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;

    /// <summary>
    ///     A hover-to-pickup helper: when the item under the cursor matches the configured
    ///     whitelist / categories / rarity, it left-clicks in place (the cursor is never moved).
    /// </summary>
    public sealed class PickupHelperCore : PCore<PickupHelperSettings>, IDiagnosticProvider
    {
        private readonly record struct HoverKey(string Area, uint Id, nint Ground, nint Item);

        private long lastClickMs;
        private HoverKey lastClickedKey;
        private long? pendingClickAtMs;
        private HoverKey hoverKey;
        private Entity? hoveredItem;
        private HoveredItem info;
        private string status = "not-drawn";
        private string? filter;
        private long waitUntilMs;

        /// <inheritdoc />
        public object GetDiagnostics() => new
        {
            status = this.status,
            category = this.info.Category,
            rarity = this.hoveredItem == null ? null : this.info.Rarity.ToString(),
            distance = this.info.Distance,
            distanceKnown = this.info.Distance.HasValue,
            filter = this.filter,
            waitMs = Math.Max(0, this.waitUntilMs - Environment.TickCount64),
        };

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        /// <inheritdoc />
        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingPathname))
            {
                var content = File.ReadAllText(this.SettingPathname);
                this.Settings = JsonConvert.DeserializeObject<PickupHelperSettings>(content) ?? new PickupHelperSettings();
            }
        }

        /// <inheritdoc />
        public override void OnDisable()
        {
            this.ClearHover("disabled");
            this.lastClickedKey = default;
        }

        private void ClearHover(string reason)
        {
            this.status = reason;
            this.hoveredItem = null;
            this.info = default;
            this.hoverKey = default;
            this.filter = null;
            this.pendingClickAtMs = null;
            this.waitUntilMs = 0;
        }

        /// <inheritdoc />
        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname) ?? string.Empty);
            var data = JsonConvert.SerializeObject(this.Settings, Formatting.Indented);
            File.WriteAllText(this.SettingPathname, data);
        }

        /// <inheritdoc />
        public override void DrawUI()
        {
            if (Core.States.GameCurrentState != GameStateTypes.InGameState || !Core.Process.Foreground)
            {
                this.ClearHover(!Core.Process.Foreground ? "background" : "outside-game");
                return;
            }

            if (!this.TryObserveHover())
            {
                this.ClearHover("no-item");
            }
            else
            {
                // Observation, discovery and the whitelist key do not require the pickup key.
                if (!string.IsNullOrEmpty(this.info.InternalName) &&
                    Utils.IsKeyPressedAndNotTimeout(this.Settings.AddHoveredKey, 250))
                {
                    this.Settings.Whitelist[this.info.InternalName] = this.info.DisplayName;
                }

                this.filter = this.MatchFilter(this.info);
                var blocked = this.PickupBlockReason();
                if (blocked != null)
                {
                    this.pendingClickAtMs = null;
                    this.waitUntilMs = 0;
                    this.status = blocked;
                }
                else
                {
                    this.AdvancePickup();
                }
            }

            if (this.Settings.ShowDebugWindow)
            {
                this.DrawDebugWindow(this.hoveredItem != null, this.info);
            }
        }

        private void AdvancePickup()
        {
            var nowMs = Environment.TickCount64;
            if (this.pendingClickAtMs == null)
            {
                this.pendingClickAtMs = nowMs + this.NextRandomDelayMs();
                this.waitUntilMs = this.pendingClickAtMs.Value;
                this.status = "delay";
                return;
            }

            if (nowMs < this.pendingClickAtMs) return;

            this.waitUntilMs = this.lastClickMs + this.Settings.ClickCooldownMs;
            if (nowMs < this.waitUntilMs)
            {
                this.status = "cooldown";
                return;
            }

            this.pendingClickAtMs = null;
            if (this.hoverKey == this.lastClickedKey && nowMs - this.lastClickMs < this.Settings.SameItemCooldownMs)
            {
                this.waitUntilMs = this.lastClickMs + this.Settings.SameItemCooldownMs;
                this.status = "same-item-cooldown";
                return;
            }

            if (Core.States.GameCurrentState != GameStateTypes.InGameState ||
                !Core.Process.Foreground || !Native.TryLeftClick(Core.Process.Pid))
            {
                this.ClearHover("input-blocked");
                return;
            }

            this.status = "click-sent";
            this.lastClickMs = nowMs;
            this.lastClickedKey = this.hoverKey;
            this.waitUntilMs = nowMs + this.Settings.ClickCooldownMs;
        }

        /// <inheritdoc />
        public override void DrawSettings()
        {
            ImGui.Checkbox(
                this.PluginText.Label("settings.require_hold_key", "Require holding key to pick up", "PHReqHold"),
                ref this.Settings.RequireHoldKey);
            ImGuiHelper.ToolTip(this.PluginText.T(
                "settings.require_hold_key.tooltip",
                "When on, items are only clicked while the pickup key is held.\nWhen off, matching items are auto-clicked whenever your cursor is over them."));

            ImGui.Text(this.PluginText.T("settings.pickup_key", "Pickup key (hold)"));
            ImGui.SameLine();
            ImGuiHelper.NonContinuousEnumComboBox("##PHPickupKey", ref this.Settings.PickupHoldKey);

            ImGui.Text(this.PluginText.T("settings.add_key", "Add hovered item to whitelist key"));
            ImGui.SameLine();
            ImGuiHelper.NonContinuousEnumComboBox("##PHAddKey", ref this.Settings.AddHoveredKey);

            ImGui.Checkbox(
                this.PluginText.Label("settings.block_panel", "Block pickup while a large panel is open", "PHBlockPanel"),
                ref this.Settings.BlockWhenLargePanelOpen);

            ImGui.SliderInt(
                this.PluginText.Label("settings.max_distance", "Max pickup distance", "PHMaxDist"),
                ref this.Settings.MaxPickupDistance, 0, 300);
            ImGuiHelper.ToolTip(this.PluginText.T(
                "settings.max_distance.tooltip",
                "Items farther than this grid distance from your character are ignored.\n0 = no limit."));

            ImGui.SliderInt(
                this.PluginText.Label("settings.min_delay", "Min pickup delay (ms)", "PHMinDelay"),
                ref this.Settings.MinPickupDelayMs, 0, 500);
            ImGui.SliderInt(
                this.PluginText.Label("settings.max_delay", "Max pickup delay (ms)", "PHMaxDelay"),
                ref this.Settings.MaxPickupDelayMs, 0, 500);
            ImGuiHelper.ToolTip(this.PluginText.T(
                "settings.delay.tooltip",
                "A random delay in this range is waited between detecting a matching item and clicking it."));

            ImGui.SliderInt(
                this.PluginText.Label("settings.click_cooldown", "Click cooldown (ms)", "PHCd"),
                ref this.Settings.ClickCooldownMs, 20, 500);
            ImGui.SliderInt(
                this.PluginText.Label("settings.same_item_cooldown", "Same-item cooldown (ms)", "PHSameCd"),
                ref this.Settings.SameItemCooldownMs, 100, 2000);

            ImGui.Checkbox(
                this.PluginText.Label("settings.debug_window", "Show debug window", "PHDbg"),
                ref this.Settings.ShowDebugWindow);

            if (ImGui.CollapsingHeader(this.PluginText.Title("settings.rarity", "Rarity", "PHRarity")))
            {
                ImGui.Checkbox(this.PluginText.Label("settings.rarity.normal", "Normal", "PHRarN"), ref this.Settings.PickupNormal);
                ImGui.Checkbox(this.PluginText.Label("settings.rarity.magic", "Magic", "PHRarM"), ref this.Settings.PickupMagic);
                ImGui.Checkbox(this.PluginText.Label("settings.rarity.rare", "Rare", "PHRarR"), ref this.Settings.PickupRare);
                ImGui.Checkbox(this.PluginText.Label("settings.rarity.unique", "Unique", "PHRarU"), ref this.Settings.PickupUnique);
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("settings.categories", "Categories", "PHCats")))
            {
                foreach (var cat in this.AllCategories())
                {
                    var enabled = this.Settings.EnabledCategories.Contains(cat);
                    if (ImGui.Checkbox($"{cat}##cat_{cat}", ref enabled))
                    {
                        if (enabled)
                        {
                            this.Settings.EnabledCategories.Add(cat);
                        }
                        else
                        {
                            this.Settings.EnabledCategories.Remove(cat);
                        }
                    }
                }

                ImGui.TextDisabled(this.PluginText.T(
                    "settings.categories.hint",
                    "Hover an item in-game to auto-discover its category here."));
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("settings.whitelist", "Whitelist", "PHWl")))
            {
                ImGui.TextDisabled(this.PluginText.F(
                    "settings.whitelist.count",
                    "{0} item(s). Hover an item in-game and press the add key.",
                    this.Settings.Whitelist.Count));

                string? toRemove = null;
                foreach (var kv in this.Settings.Whitelist)
                {
                    if (ImGui.SmallButton(this.PluginText.Label("button.delete", "X", kv.Key)))
                    {
                        toRemove = kv.Key;
                    }

                    ImGui.SameLine();
                    ImGui.Text($"{kv.Value}  ({kv.Key})");
                }

                if (toRemove != null)
                {
                    this.Settings.Whitelist.Remove(toRemove);
                }
            }
        }

        private string? PickupBlockReason()
        {
            if (this.Settings.RequireHoldKey && !Native.IsKeyDown((int)this.Settings.PickupHoldKey))
            {
                return "hold-key";
            }

            if (this.Settings.BlockWhenLargePanelOpen && Core.States.InGameStateObject.GameUi.IsAnyLargePanelOpen)
            {
                return "panel";
            }

            if (this.info.Distance is not float distance) return "distance-unknown";
            if (this.Settings.MaxPickupDistance > 0 && distance > this.Settings.MaxPickupDistance) return "too-far";
            return this.filter == null ? "filter" : null;
        }

        private int NextRandomDelayMs()
        {
            var min = Math.Max(0, this.Settings.MinPickupDelayMs);
            var max = Math.Max(min, this.Settings.MaxPickupDelayMs);
            return min == max ? min : Random.Shared.Next(min, max + 1);
        }

        private IEnumerable<string> AllCategories()
        {
            return ItemClassifier.CuratedCategories
                .Concat(this.Settings.KnownCategories)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase);
        }

        private bool RarityEnabled(Rarity rarity)
        {
            return rarity switch
            {
                Rarity.Normal => this.Settings.PickupNormal,
                Rarity.Magic => this.Settings.PickupMagic,
                Rarity.Rare => this.Settings.PickupRare,
                Rarity.Unique => this.Settings.PickupUnique,
                _ => false,
            };
        }

        private string? MatchFilter(in HoveredItem item)
        {
            if (!string.IsNullOrEmpty(item.InternalName) && this.Settings.Whitelist.ContainsKey(item.InternalName))
            {
                return "whitelist";
            }

            if (!string.IsNullOrEmpty(item.Category) && this.Settings.EnabledCategories.Contains(item.Category))
            {
                return "category";
            }

            return this.RarityEnabled(item.Rarity) ? "rarity" : null;
        }

        private bool TryObserveHover()
        {
            var game = Core.States.InGameStateObject;
            var hovered = game.MouseOverEntity;
            if (!hovered.IsValid || hovered.Address == IntPtr.Zero) return false;

            var wrapped = hovered.TryGetComponent<WorldItem>(out var wrapper);
            var address = wrapped ? wrapper!.ItemEntityAddress : hovered.Address;
            if (address == IntPtr.Zero) return false;

            var key = new HoverKey(game.CurrentAreaInstance.AreaHash, hovered.Id, hovered.Address, address);
            if (this.hoveredItem == null || this.hoverKey != key)
            {
                this.pendingClickAtMs = null;
                var item = wrapped ? ItemService.ReadFreshItem(address) : hovered;
                if (item == null || !item.IsValid || !item.TryGetComponent<Base>(out var baseComp))
                {
                    return false;
                }

                this.hoverKey = key;
                this.hoveredItem = item;
                this.info = new HoveredItem
                {
                    InternalName = baseComp.InternalName,
                    DisplayName = string.IsNullOrEmpty(baseComp.BaseItemName) ? baseComp.InternalName : baseComp.BaseItemName,
                    Path = item.Path,
                    Category = ItemClassifier.CategoryOf(item.Path),
                    Rarity = item.TryGetComponent<Mods>(out var mods) ? mods.Rarity : Rarity.Normal,
                };
                if (!string.IsNullOrEmpty(this.info.Category)) this.Settings.KnownCategories.Add(this.info.Category);
            }

            // Only metadata is stable. A wrapper carries the ground position; its inner item does not.
            this.info.Distance = GridDistance(game.CurrentAreaInstance.Player, hovered);
            if (this.Settings.ShowDebugWindow)
            {
                this.info.Stack = this.hoveredItem.TryGetComponent<Stack>(out var stack, false) ? Math.Max(1, stack.Count) : 1;
            }

            return true;
        }

        private static float? GridDistance(Entity player, Entity ground)
        {
            // Entity.DistanceFrom returns zero both for a missing Render and for co-located items.
            if (!player.IsValid || player.Address == IntPtr.Zero ||
                !player.TryGetComponent<Render>(out var playerRender) || !playerRender.IsParentValid(player.Address) ||
                !ground.TryGetComponent<Render>(out var groundRender) || !groundRender.IsParentValid(ground.Address))
            {
                return null;
            }

            var a = playerRender.GridPosition;
            var b = groundRender.GridPosition;
            var distance = new Vector2(a.X - b.X, a.Y - b.Y).Length();
            return float.IsFinite(distance) ? distance : null;
        }

        private void DrawDebugWindow(bool haveItem, in HoveredItem info)
        {
            ImGui.SetNextWindowSize(new Vector2(380, 320), ImGuiCond.FirstUseEver);
            if (ImGui.Begin(
                this.PluginText.Title("window.debug", "PickupHelper Debug", "PHDebugWindow"),
                ref this.Settings.ShowDebugWindow))
            {
                var hovered = Core.States.InGameStateObject.MouseOverEntity;
                ImGui.Text($"MouseOverEntity valid: {hovered.IsValid}");
                if (hovered.IsValid)
                {
                    ImGui.Text($"Hovered entity path: {hovered.Path}");
                }

                ImGui.Text($"Large panel open: {Core.States.InGameStateObject.GameUi.IsAnyLargePanelOpen}");

                ImGui.Separator();
                if (!haveItem)
                {
                    ImGui.Text("No ground item under cursor.");
                }
                else
                {
                    ImGui.Text($"Display: {info.DisplayName}");
                    ImGui.Text($"Internal: {info.InternalName}");
                    ImGui.Text($"Path: {info.Path}");
                    ImGui.Text($"Category: {info.Category}");
                    ImGui.Text($"Rarity: {info.Rarity}");
                    ImGui.Text($"Stack: {info.Stack}");
                    ImGui.Text($"Distance: {info.Distance?.ToString("0.0") ?? "unknown"}");
                    ImGui.Text($"Filter match: {this.filter ?? "none"}");
                    ImGui.Text($"Pickup: {this.status}");
                    ImGui.Separator();
                    ImGui.TextDisabled(this.PluginText.F(
                        "debug.press_to_add", "Press {0} to add to whitelist", this.Settings.AddHoveredKey));
                }
            }

            ImGui.End();
        }

        private struct HoveredItem
        {
            public string InternalName;
            public string DisplayName;
            public string Path;
            public string Category;
            public Rarity Rarity;
            public int Stack;
            public float? Distance;
        }
    }
}
