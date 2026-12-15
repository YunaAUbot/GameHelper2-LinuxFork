// <copyright file="HealthBars.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace HealthBars
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using Coroutine;
    using GameHelper;
    using GameHelper.CoroutineEvents;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteEnums.Entity;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;

    /// <summary>
    ///     <see cref="HealthBars" /> plugin.
    /// </summary>
    public sealed class HealthBars : PCore<HealthBarsSettings>, IDiagnosticProvider
    {
        private struct BarCounts
        {
            public int Checked;
            public int Projected;
            public int Culled;
            public int Drawn;

            public readonly object Snapshot() => new { examined = this.Checked, projected = this.Projected, culled = this.Culled, drawn = this.Drawn };
        }

        private BarCounts players, monsters, pointsOfInterest;
        private string status = "not-drawn";

        /// <inheritdoc />
        public object GetDiagnostics() => new
        {
            status = this.status,
            players = this.players.Snapshot(),
            monsters = this.monsters.Snapshot(),
            pointsOfInterest = this.pointsOfInterest.Snapshot(),
        };

        private readonly List<string> textureToValidate = new()
        {
            "full_bar.png",
            "hollow_bar.png"
        };

        private int poiMonsterConfigToDelete = 0;
        private int poiMonsterConfigToAdd = 0;
        private float graduationsThickness = 0f;
        private Vector2 fontSize = Vector2.Zero;

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        private string TexturesPath => Path.Join(this.DllDirectory, "Textures");

        private readonly TextureLoader textures = new();

        private readonly Dictionary<uint, Vector2> bPositions = new();

        private readonly bool nativeGpu = string.Equals(
            Environment.GetEnvironmentVariable("GAMEHELPER2_OVERLAY_BACKEND"),
            "native-gpu",
            StringComparison.OrdinalIgnoreCase);

        private ActiveCoroutine? onAreaChange = null;

        /// <inheritdoc />
        public override void DrawSettings()
        {
            ImGui.Text(this.PluginText.T("settings.turn_off_game_health_bars", "Turn off in game health bars for best result."));
            ImGui.Text(this.PluginText.T("settings.reload_textures_hint", "Enable/Disable plugin to reload textures."));
            ImGui.Text(this.PluginText.F("settings.total_textures_loaded", "Total Textures loaded: {0}", this.textures.TotalTexturesLoaded));
            if (ImGui.CollapsingHeader(this.PluginText.Title("section.common_configuration", "Common Configuration", "HealthBarsCommonConfiguration")))
            {
                if (ImGui.BeginTable("common_config_table", 2))
                {
                    ImGui.TableNextColumn();
                    ImGui.Checkbox(this.PluginText.Label("settings.draw_in_town", "Draw healthbars in town", "HealthBarsDrawInTown"), ref this.Settings.DrawInTown);
                    ImGui.TableNextColumn();
                    ImGui.Checkbox(this.PluginText.Label("settings.draw_in_hideout", "Draw healthbars in hideout", "HealthBarsDrawInHideout"), ref this.Settings.DrawInHideout);
                    ImGui.TableNextColumn();
                    ImGui.Checkbox(this.PluginText.Label("settings.draw_in_background", "Draw healthbars when game is in background", "HealthBarsDrawInBackground"), ref this.Settings.DrawWhenGameInBackground);
                    ImGui.TableNextColumn();
                    ImGui.Checkbox(this.PluginText.Label("settings.interpolate_position", "Interpolate position", "HealthBarsInterpolatePosition"), ref this.Settings.InterpolatePosition);
                    ImGuiHelper.ToolTip(this.PluginText.T("settings.interpolate_position.tooltip", "Enable this if your healthbar is stuttering."));
                    if (this.Settings.InterpolatePosition)
                    {
                        if (ImGui.DragInt(this.PluginText.Label("settings.interpolation_rate", "Interpolation Rate", "HealthBarsInterpolationRate"), ref this.Settings.InterpolationRate, 1f, 1, 1000))
                        {
                            if (this.Settings.InterpolationRate <= 0)
                            {
                                this.Settings.InterpolationRate = 1;
                            }
                            else if (this.Settings.InterpolationRate >= 1000)
                            {
                                this.Settings.InterpolationRate = 1000;
                            }
                        }
                    }

                    ImGui.TableNextColumn();
                    ImGui.Text(this.PluginText.T("settings.rarity_row", "white       magic      rare         unique"));
                    ImGui.DragInt4(this.PluginText.Label("settings.cull_strike_percent", "Cull Strike (%health)", "HealthBarsCullStrikePercent"), ref this.Settings.CullingStrikeRangePerRarity[0], 1, 0, 100);
                    ImGui.TableNextColumn();
                    ImGui.Checkbox(this.PluginText.Label("settings.show_mana_instead_of_es", "Show mana rather than ES on self player", "HealthBarsShowManaInsteadOfES"), ref this.Settings.ShowManaRatherThanESOnSelf);
                    ImGui.EndTable();
                }
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("section.monster_configuration", "Monster Configuration", "HealthBarsMonsterConfiguration")))
            {
                if (ImGui.BeginTabBar("monster_config"))
                {
                    foreach (var item in this.Settings.Monster)
                    {
                        if (ImGui.BeginTabItem(this.PluginText.Title($"tab.monster.{item.Key}", item.Key, $"HealthBarsMonster{item.Key}")))
                        {
                            item.Value.Draw(this.PluginText);
                            ImGui.EndTabItem();
                        }
                    }

                    ImGui.EndTabBar();
                }
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("section.poi_configuration", "POI Configuration", "HealthBarsPoiConfiguration")))
            {
                ImGui.SetNextItemWidth(ImGui.GetFontSize() * 10);
                if(ImGui.InputInt(this.PluginText.Label("settings.group_number", "Group Number", "poimonsterconfig"), ref this.poiMonsterConfigToAdd) && this.poiMonsterConfigToAdd < 0)
                {
                    this.poiMonsterConfigToAdd = 0;
                }

                ImGui.SameLine();
                if (ImGui.Button(this.PluginText.Label("button.add", "Add", "HealthBarsAddPoiGroup")))
                {
                    this.Settings.POIMonster.TryAdd(this.poiMonsterConfigToAdd, new());
                }

                if (ImGui.BeginTabBar("poimonster_config", ImGuiTabBarFlags.AutoSelectNewTabs))
                {
                    foreach (var conf in this.Settings.POIMonster)
                    {
                        var text = conf.Key < 0
                            ? this.PluginText.Title("tab.default", "Default", "HealthBarsPoiDefault")
                            : $"{this.PluginText.F("tab.group", "Group {0}", conf.Key)}###HealthBarsPoiGroup{conf.Key}";
                        var shouldNotDelete = true;
                        if (ImGui.BeginTabItem(text, ref shouldNotDelete, ImGuiTabItemFlags.NoAssumedClosure))
                        {
                            conf.Value.Draw(this.PluginText);
                            ImGui.EndTabItem();
                        }

                        if (conf.Key >= 0 && !shouldNotDelete)
                        {
                            this.poiMonsterConfigToDelete = conf.Key;
                            ImGui.OpenPopup("POIConfigHealthbarDeleteConfirmation");
                        }
                    }

                    this.DrawConfirmationPopup();
                    ImGui.EndTabBar();
                }
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("section.player_configuration", "Player Configuration", "HealthBarsPlayerConfiguration")))
            {
                if (ImGui.BeginTabBar("player_config"))
                {
                    foreach (var item in this.Settings.Player)
                    {
                        if (ImGui.BeginTabItem(this.PluginText.Title($"tab.player.{item.Key}", item.Key, $"HealthBarsPlayer{item.Key}")))
                        {
                            item.Value.Draw(this.PluginText);
                            ImGui.EndTabItem();
                        }
                    }

                    ImGui.EndTabBar();
                }
            }
        }

        /// <inheritdoc />
        public override void DrawUI()
        {
            this.players = this.monsters = this.pointsOfInterest = default;
            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                this.status = "outside-game";
                return;
            }

            if (!this.Settings.DrawWhenGameInBackground && !Core.Process.Foreground)
            {
                this.status = "background";
                return;
            }

            var inGame = Core.States.InGameStateObject;
            var areaDetails = inGame.CurrentWorldInstance.AreaDetails;
            if ((!this.Settings.DrawInTown && areaDetails.IsTown) ||
                (!this.Settings.DrawInHideout && areaDetails.IsHideout) ||
                inGame.GameUi.IsAnyLargePanelOpen)
            {
                this.status = "area-or-panel-hidden";
                return;
            }

            this.status = "visible";
            this.UpdateOncePerDraw();
            foreach (var pair in inGame.CurrentAreaInstance.AwakeEntities)
            {
                var entity = pair.Value;
                if (!entity.IsValid || entity.EntityState is EntityStates.Useless or EntityStates.PinnacleBossHidden)
                {
                    continue;
                }

                if (entity.EntityType == EntityTypes.Player)
                {
                    var self = entity.EntitySubtype != EntitySubtypes.PlayerOther;
                    var group = self ? "self" : entity.EntityState == EntityStates.PlayerLeader ? "leader" : "member";
                    this.DrawHealthbar(entity, this.Settings.Player[group], (int)Rarity.Rare, ref this.players, self);
                }
                else if (entity.EntityType == EntityTypes.Monster)
                {
                    this.DrawMonster(entity);
                }
            }
        }

        private void DrawMonster(Entity entity)
        {
            if (entity.EntitySubtype == EntitySubtypes.POIMonster)
            {
                if (!this.Settings.POIMonster.TryGetValue(entity.EntityCustomGroup, out var config))
                {
                    config = this.Settings.POIMonster[-1];
                }

                var rarity = config.Enable && entity.TryGetComponent<ObjectMagicProperties>(out var properties)
                    ? properties.Rarity : Rarity.Rare;
                this.DrawHealthbar(entity, config, (int)rarity, ref this.pointsOfInterest);
            }
            else if (entity.EntityState == EntityStates.MonsterFriendly)
            {
                this.DrawHealthbar(entity, this.Settings.Monster["friendly"], (int)Rarity.Rare, ref this.monsters);
            }
            else if (entity.TryGetComponent<ObjectMagicProperties>(out var magic))
            {
                var group = magic.Rarity switch
                {
                    Rarity.Normal => "white",
                    Rarity.Magic => "magic",
                    Rarity.Rare => "rare",
                    Rarity.Unique => "unique",
                    _ => null,
                };
                if (group != null)
                {
                    this.DrawHealthbar(entity, this.Settings.Monster[group], (int)magic.Rarity, ref this.monsters);
                }
            }
        }

        /// <inheritdoc />
        public override void OnDisable()
        {
            this.bPositions.Clear();
            this.textures.cleanup(this.TexturesPath);
            this.onAreaChange?.Cancel();
            this.onAreaChange = null;
        }

        /// <inheritdoc />
        public override void OnEnable(bool isGameOpened)
        {
            this.textures.Load(this.TexturesPath);
            if (File.Exists(this.SettingPathname))
            {
                var content = File.ReadAllText(this.SettingPathname);
                this.Settings = JsonConvert.DeserializeObject<HealthBarsSettings>(content) ?? new HealthBarsSettings();
            }

            for (var i = 0; i < this.textureToValidate.Count; i++)
            {
                if (!this.textures.TextureKeys.Contains(this.textureToValidate[i]))
                {
                    throw new Exception($"Missing texture file {this.textureToValidate[i]} in {this.TexturesPath} folder.");
                }
            }

            this.onAreaChange = CoroutineHandler.Start(this.OnAreaChange());
        }

        /// <inheritdoc />
        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname) ?? string.Empty);
            var settingsData = JsonConvert.SerializeObject(this.Settings, Formatting.Indented);
            File.WriteAllText(this.SettingPathname, settingsData);
        }

        private void DrawHealthbar(Entity entity, Config healthbarConfig, int rarity, ref BarCounts counts, bool isSelf = false)
        {
            counts.Checked++;
            if (!healthbarConfig.Enable || !entity.TryGetComponent<Render>(out var rComp))
            {
                return;
            }

            var curPos = rComp.WorldPosition;
            curPos.Z -= rComp.ModelBounds.Z + healthbarConfig.Shift.Y;
            if (!Core.States.InGameStateObject.CurrentWorldInstance.TryWorldToScreen(
                new Vector2(curPos.X, curPos.Y), curPos.Z, out var location))
            {
                if (this.Settings.InterpolatePosition) this.bPositions.Remove(entity.Id);
                return;
            }

            counts.Projected++;
            location.X += healthbarConfig.Shift.X;

            if (this.Settings.InterpolatePosition)
            {
                if (this.bPositions.TryGetValue(entity.Id, out var prevLocation))
                {
                    location = MathHelper.Lerp(prevLocation, location, this.Settings.InterpolationRate / 1000f);
                }

                this.bPositions[entity.Id] = location;
            }

            var start = location - healthbarConfig.HalfOfScale;
            var end = location + healthbarConfig.HalfOfScale;
            var window = Core.Process.WindowArea;
            // Keep bars whose text or graduation marks still intersect the viewport.
            var textHeight = healthbarConfig.ShowText ? this.fontSize.Y : 0f;
            if (start.X > window.Width || MathF.Max(end.X, start.X + 8f * textHeight) < 0 ||
                end.Y < -1f || start.Y - textHeight > window.Height + 1f)
            {
                counts.Culled++;
                return;
            }

            if (!entity.TryGetComponent<Life>(out var hComp))
            {
                return;
            }

            counts.Drawn++;
            var ptr = ImGui.GetBackgroundDrawList();
            ptr.AddRectFilled(start, end, ImGuiHelper.Color(healthbarConfig.BackgroundColor));

            // Ward behaves like Life (only lost once HP hits 1), so fold it into the health
            // bar: a 50 Life / 50 Ward entity reads as a single 100-health pool.
            var hPercent = CombinedHealthPercent(hComp);
            var healthEnd = end - (Vector2.UnitX * healthbarConfig.Scale * (100 - hPercent) / 100f);
            var healthColor = (hPercent > this.Settings.CullingStrikeRangePerRarity[rarity] || !healthbarConfig.ShowCullStrike) ?
                ImGuiHelper.Color(healthbarConfig.HealthbarColor) :
                0xFFFFFFFF;
            if (this.nativeGpu)
            {
                ptr.AddRectFilled(start, healthEnd, healthColor);
            }
            else
            {
                var (hb_ptr, _, _) = this.textures.GetTexture(this.textureToValidate[0]);
                ptr.AddImage(hb_ptr, start, healthEnd, Vector2.Zero, Vector2.One, healthColor);
            }

            if (isSelf && this.Settings.ShowManaRatherThanESOnSelf)
            {
                var manaEnd = end - (Vector2.UnitX * healthbarConfig.Scale * (100 - hComp.Mana.CurrentInPercent()) / 100f);
                if (this.nativeGpu)
                {
                    ptr.AddRectFilled(start, manaEnd, ImGuiHelper.Color(healthbarConfig.ESColor));
                }
                else
                {
                    var (es_ptr, _, _) = this.textures.GetTexture(this.textureToValidate[1]);
                    ptr.AddImage(es_ptr, start, manaEnd, Vector2.Zero, Vector2.One, ImGuiHelper.Color(healthbarConfig.ESColor));
                }
            }
            else
            {
                if (hComp.EnergyShield.Total > 0)
                {
                    var esEnd = end - (Vector2.UnitX * healthbarConfig.Scale * (100 - hComp.EnergyShield.CurrentInPercent()) / 100f);
                    if (this.nativeGpu)
                    {
                        ptr.AddRectFilled(start, esEnd, ImGuiHelper.Color(healthbarConfig.ESColor));
                    }
                    else
                    {
                        var (es_ptr, _, _) = this.textures.GetTexture(this.textureToValidate[1]);
                        ptr.AddImage(es_ptr, start, esEnd, Vector2.Zero, Vector2.One, ImGuiHelper.Color(healthbarConfig.ESColor));
                    }
                }
            }

            var tmp = start - Vector2.UnitY;
            for (var i = 0; i < healthbarConfig.Graduations; i++)
            {
                tmp.X += healthbarConfig.GraduationsLocationStart;
                ptr.AddLine(tmp, tmp + healthbarConfig.GraduationsLocationEnd, 0xFF000000, this.graduationsThickness);
            }

            if (healthbarConfig.ShowText)
            {
                ptr.AddText(start - this.fontSize, ImGuiHelper.Color(healthbarConfig.TextColor),
                    this.healthToHumanReadable(hComp.Health.Current + hComp.Ward.Current + hComp.EnergyShield.Current));
            }
        }

        private void UpdateOncePerDraw()
        {
            var size = ImGui.GetFontSize();
            this.graduationsThickness = size / 9f;
            this.fontSize = new(0f, size);
        }

        private static int CombinedHealthPercent(Life life)
        {
            // Combine Health and Ward into a single pool (mirrors VitalStruct.CurrentInPercent,
            // using Unreserved so reserved Health is excluded just like the plain health bar).
            var total = life.Health.Unreserved + life.Ward.Unreserved;
            if (total <= 0)
            {
                return 0;
            }

            return (int)Math.Round(100d * (life.Health.Current + life.Ward.Current) / total);
        }

        private string healthToHumanReadable(int value)
        {
            if (value >= 100000)
            {
                return $"{(value / 1000000f):0.00}M";

            }
            else if (value >= 100)
            {
                return $"{(value / 1000f):0.00}K";
            }
            else
            {
                return $"{value}";
            }
        }

        private void DrawConfirmationPopup()
        {
            ImGui.SetNextWindowPos(new Vector2(Core.Overlay.Size.Width / 3f, Core.Overlay.Size.Height / 3f));
            if (ImGui.BeginPopup("POIConfigHealthbarDeleteConfirmation"))
            {
                ImGui.Text(this.PluginText.F("popup.delete_poi_config", "Do you want to delete group {0} POI Monster healthbar config?", this.poiMonsterConfigToDelete));
                ImGui.Separator();
                if (ImGui.Button(this.PluginText.Label("button.yes", "Yes", "HealthBarsDeletePoiYes"),
                    new Vector2(ImGui.GetContentRegionAvail().X / 2f, ImGui.GetTextLineHeight() * 2)))
                {
                    _ = this.Settings.POIMonster.Remove(poiMonsterConfigToDelete);
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine();
                if (ImGui.Button(this.PluginText.Label("button.no", "No", "HealthBarsDeletePoiNo"), new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetTextLineHeight() * 2)))
                {
                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndPopup();
            }
        }

        private IEnumerator<Wait> OnAreaChange()
        {
            while (true)
            {
                yield return new Wait(RemoteEvents.AreaChanged);
                this.bPositions.Clear();
            }
        }
    }
}
