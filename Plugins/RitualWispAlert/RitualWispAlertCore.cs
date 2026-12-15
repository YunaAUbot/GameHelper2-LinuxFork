// <copyright file="RitualWispAlertCore.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace RitualWispAlert
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using GameHelper;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using GameOffsets.Objects.States.InGameState;
    using ImGuiNET;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>Draws the effective range around active Ritual wisps.</summary>
    public sealed class RitualWispAlertCore : PCore<RitualWispAlertSettings>, IDiagnosticProvider
    {
        private readonly List<EntityNodeKey> candidates = new();
        private string? candidateArea;
        private long nextScanMs;
        private int visibleWisps;
        private int drawnSegments;
        private int? nearestDistance;
        private string status = "not-drawn";

        /// <inheritdoc/>
        public object GetDiagnostics() => new
        {
            status = this.status,
            candidates = this.candidates.Count,
            liveWisps = this.visibleWisps,
            nearestGridDistance = this.nearestDistance,
            drawnSegments = this.drawnSegments,
        };

        private const string WispMetadataPath = "Metadata/Monsters/LeagueRitual/RitualWispDaemon";
        private const int CircleSegments = 36;
        private const float GridUnitsPerMeter = 10f;
        private const float WorldUnitsPerGridUnit = 250f / 23f;

        private static readonly Vector2[] CircleDirections = CreateCircleDirections();

        private string SettingsPath => Path.Join(this.DllDirectory, "config", "settings.txt");

        /// <inheritdoc/>
        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingsPath))
            {
                try
                {
                    this.Settings = JsonConvert.DeserializeObject<RitualWispAlertSettings>(File.ReadAllText(this.SettingsPath))
                        ?? new RitualWispAlertSettings();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RitualWispAlert] Failed to load settings: {ex.Message}");
                    this.Settings = new RitualWispAlertSettings();
                }

                return;
            }

            if (this.TryMigrateRitualHelperSettings())
            {
                this.SaveSettings();
            }
        }

        private bool TryMigrateRitualHelperSettings()
        {
            var pluginsDirectory = Directory.GetParent(this.DllDirectory)?.FullName;
            if (pluginsDirectory == null) return false;

            var legacyPath = Path.Join(pluginsDirectory, "RitualHelper", "config", "settings.txt");
            if (!File.Exists(legacyPath)) return false;

            try
            {
                var legacy = JObject.Parse(File.ReadAllText(legacyPath));
                this.Settings.EnableOverlay = legacy.Value<bool?>("DrawWispCircle") ?? this.Settings.EnableOverlay;
                this.Settings.HideWhenGameUnfocusedOrPaused = legacy.Value<bool?>("HideWispCircleInBackgroundOrPaused") ?? this.Settings.HideWhenGameUnfocusedOrPaused;
                this.Settings.RadiusMeters = legacy.Value<float?>("WispCircleRadiusMeters") ?? this.Settings.RadiusMeters;
                this.Settings.Thickness = legacy.Value<float?>("WispCircleThickness") ?? this.Settings.Thickness;
                this.Settings.InsideColor = legacy["WispCircleColorInside"]?.ToObject<Vector4>() ?? this.Settings.InsideColor;
                this.Settings.OutsideColor = legacy["WispCircleColorOutside"]?.ToObject<Vector4>() ?? this.Settings.OutsideColor;
                this.Settings.OffsetX = legacy.Value<float?>("WispCircleOffsetX") ?? this.Settings.OffsetX;
                this.Settings.OffsetY = legacy.Value<float?>("WispCircleOffsetY") ?? this.Settings.OffsetY;
                this.Settings.OffsetZ = legacy.Value<float?>("WispCircleOffsetZ") ?? this.Settings.OffsetZ;
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RitualWispAlert] Failed to migrate RitualHelper settings: {ex.Message}");
                return false;
            }
        }

        /// <inheritdoc/>
        public override void OnDisable()
        {
            this.ResetCandidates();
        }

        private void ResetCandidates()
        {
            this.candidates.Clear();
            this.candidateArea = null;
            this.nextScanMs = 0;
        }

        /// <inheritdoc/>
        public override void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(this.SettingsPath) ?? string.Empty);
                File.WriteAllText(this.SettingsPath, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RitualWispAlert] Failed to save settings: {ex.Message}");
            }
        }

        /// <inheritdoc/>
        public override void DrawSettings()
        {
            ImGui.Checkbox(this.PluginText.Label("settings.enable_overlay", "Draw Ritual wisp range circle", "RitualWispEnableOverlay"), ref this.Settings.EnableOverlay);
            ImGui.Checkbox(this.PluginText.Label("settings.hide_unfocused_or_paused", "Hide while the game is unfocused or paused", "RitualWispHideUnfocused"), ref this.Settings.HideWhenGameUnfocusedOrPaused);
            ImGui.DragFloat(this.PluginText.Label("settings.radius", "Circle radius (metres)", "RitualWispRadius"), ref this.Settings.RadiusMeters, 0.1f, 0.5f, 10f, "%.1f m");
            ImGui.DragFloat(this.PluginText.Label("settings.thickness", "Circle thickness", "RitualWispThickness"), ref this.Settings.Thickness, 0.1f, 0.5f, 10f, "%.1f px");
            ImGui.ColorEdit4(this.PluginText.Label("settings.inside_color", "Color while inside range", "RitualWispInsideColor"), ref this.Settings.InsideColor);
            ImGui.ColorEdit4(this.PluginText.Label("settings.outside_color", "Color while outside range", "RitualWispOutsideColor"), ref this.Settings.OutsideColor);
            ImGui.DragFloat(this.PluginText.Label("settings.offset_x", "Center X offset", "RitualWispOffsetX"), ref this.Settings.OffsetX, 0.5f, -500f, 500f, "%.1f");
            ImGui.DragFloat(this.PluginText.Label("settings.offset_y", "Center Y offset", "RitualWispOffsetY"), ref this.Settings.OffsetY, 0.5f, -500f, 500f, "%.1f");
            ImGui.DragFloat(this.PluginText.Label("settings.offset_z", "Height offset", "RitualWispOffsetZ"), ref this.Settings.OffsetZ, 0.5f, -500f, 500f, "%.1f");
        }

        /// <inheritdoc/>
        public override void DrawUI()
        {
            this.visibleWisps = this.drawnSegments = 0;
            this.nearestDistance = null;
            var state = Core.States.GameCurrentState;
            if (!this.Settings.EnableOverlay || state is not (GameStateTypes.InGameState or GameStateTypes.EscapeState))
            {
                this.ResetCandidates();
                this.status = this.Settings.EnableOverlay ? "outside-game" : "overlay-disabled";
                return;
            }

            if (this.Settings.HideWhenGameUnfocusedOrPaused &&
                (!Core.Process.Foreground || state != GameStateTypes.InGameState))
            {
                this.status = "background-or-paused";
                return;
            }

            var inGameState = Core.States.InGameStateObject;
            var area = inGameState.CurrentAreaInstance;
            var player = area.Player;
            if (!player.IsValid || !player.TryGetComponent<Render>(out _))
            {
                this.status = "player-unavailable";
                return;
            }

            var now = Environment.TickCount64;
            if (this.candidateArea != area.AreaHash || now >= this.nextScanMs)
            {
                this.candidates.Clear();
                this.candidateArea = area.AreaHash;
                this.nextScanMs = now + 100;
                foreach (var pair in area.AwakeEntities)
                {
                    if (pair.Value.IsValid && pair.Value.Path.Contains(WispMetadataPath, StringComparison.OrdinalIgnoreCase))
                    {
                        this.candidates.Add(pair.Key);
                    }
                }
            }

            this.status = "tracking";
            if (this.candidates.Count == 0) return;

            var drawList = ImGui.GetBackgroundDrawList();
            var radiusGrid = this.Settings.RadiusMeters * GridUnitsPerMeter;
            foreach (var key in this.candidates)
            {
                if (!area.AwakeEntities.TryGetValue(key, out var entity) || !entity.IsValid ||
                    !entity.Path.Contains(WispMetadataPath, StringComparison.OrdinalIgnoreCase) ||
                    !entity.TryGetComponent<Render>(out var render)) continue;

                this.visibleWisps++;
                var distance = player.DistanceFrom(entity);
                if (this.nearestDistance == null || distance < this.nearestDistance)
                {
                    this.nearestDistance = distance;
                }

                var circleColor = distance <= radiusGrid ? this.Settings.InsideColor : this.Settings.OutsideColor;
                var worldPosition = render.WorldPosition;
                var center = new Vector2(worldPosition.X + this.Settings.OffsetX, worldPosition.Y + this.Settings.OffsetY);
                this.drawnSegments += DrawCircle(
                    drawList,
                    inGameState.CurrentWorldInstance,
                    center,
                    render.TerrainHeight + this.Settings.OffsetZ,
                    radiusGrid * WorldUnitsPerGridUnit,
                    ImGuiHelper.Color(circleColor),
                    this.Settings.Thickness);
            }
        }

        private static Vector2[] CreateCircleDirections()
        {
            var directions = new Vector2[CircleSegments];
            for (var index = 0; index < directions.Length; index++)
            {
                var angle = index * 2f * MathF.PI / CircleSegments;
                directions[index] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            }

            return directions;
        }

        private static int DrawCircle(
            ImDrawListPtr drawList,
            WorldData worldInstance,
            Vector2 center,
            float terrainHeight,
            float radius,
            uint color,
            float thickness)
        {
            var window = Core.Process.WindowArea;
            var drawn = 0;
            var firstValid = worldInstance.TryWorldToScreen(center + radius * CircleDirections[0], terrainHeight, out var first);
            var previousValid = firstValid;
            var start = first;
            for (var index = 1; index <= CircleSegments; index++)
            {
                var end = first;
                var valid = index == CircleSegments
                    ? firstValid
                    : worldInstance.TryWorldToScreen(center + radius * CircleDirections[index], terrainHeight, out end);
                // Only join adjacent projected vertices, never bridge a gap behind the camera.
                if (previousValid && valid &&
                    MathF.Max(start.X, end.X) >= -thickness && MathF.Min(start.X, end.X) <= window.Width + thickness &&
                    MathF.Max(start.Y, end.Y) >= -thickness && MathF.Min(start.Y, end.Y) <= window.Height + thickness &&
                    Vector2.DistanceSquared(start, end) < 500f * 500f)
                {
                    drawList.AddLine(start, end, color, thickness);
                    drawn++;
                }

                previousValid = valid;
                start = end;
            }

            return drawn;
        }
    }
}
