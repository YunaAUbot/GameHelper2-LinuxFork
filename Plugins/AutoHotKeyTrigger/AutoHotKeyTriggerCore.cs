// <copyright file="AutoHotKeyTriggerCore.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace AutoHotKeyTrigger
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using ClickableTransparentOverlay.Win32;
    using Coroutine;
    using GameHelper;
    using GameHelper.CoroutineEvents;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteEnums.Entity;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;
    using AutoHotKeyTrigger.ProfileManager;
    using AutoHotKeyTrigger.ProfileManager.DynamicConditions;

    /// <summary>
    ///     <see cref="AutoHotKeyTrigger" /> plugin.
    /// </summary>
    public sealed class AutoHotKeyTriggerCore : PCore<AutoHotKeyTriggerSettings>, IDiagnosticProvider
    {
        private string ruleStatus = "not-drawn";
        private int enabledRules;
        private int coolingDown;
        private int triggered;
        private int? lastConditionIndex;
        private int? lastRuleIndex;
        private long? lastContextMs;
        private Action<string>? ruleLogger;

        /// <inheritdoc />
        public object GetDiagnostics() => new
        {
            status = this.ruleStatus,
            enabledRules = this.enabledRules,
            coolingDown = this.coolingDown,
            triggered = this.triggered,
            lastRuleIndex = this.lastRuleIndex,
            lastConditionIndex = this.lastConditionIndex,
            contextAgeMs = Environment.TickCount64 - this.lastContextMs,
            markerScanEnabled = this.Settings.ScanUniqueInvulnMarkers,
            trackedUniques = this.Settings.ScanUniqueInvulnMarkers ? this.lastInvulnReport.Count : 0,
            autoQuitEnabled = this.Settings.EnableAutoQuit,
        };

        private readonly List<(string name, Profile value)> clonesToAdd = new();
        private readonly Vector4 impTextColor = new(255, 255, 0, 255);
        private readonly Vector2 size = new(624, 380);
        private readonly List<string> keyPressInfo = new();
        private bool keyPressInfoAdded = false;
        private bool isDebugWindowHovered = false;
        private DateTime lastInvulnScan = DateTime.MinValue;
        private readonly Dictionary<uint, string> lastInvulnReport = new();
        private readonly HashSet<uint> seenInvulnEntities = new();
        private readonly List<string> invulnMarkers = new();
        private ActiveCoroutine? onAreaChange;
        private string debugMessage = string.Empty;
        private string newProfileName = string.Empty;
        private bool stopShowingAutoQuitWarning = false;

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        /// <inheritdoc />
        public override void DrawSettings()
        {
            AhkText.Current = this.PluginText;
            ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X);
            ImGui.TextColored(this.impTextColor, this.PluginText.T("warning.settings_file", "Do not trust Settings.txt files for Auto Hokey Trigger from sources you have not personally verified. " +
                              "They may contain malicious content that can compromise your computer. " +
                              "Using profiles with incorrectly configured rules may also lead to you being kicked from the server, " +
                              "or your account being banned as a result of preforming to many actions repeatedly.")) ;
            ImGui.NewLine();
            ImGui.TextColored(this.impTextColor, this.PluginText.T("warning.flask_rules", "Again, all profiles/rules created to use a specified flask(s) should have at a minimum " +
                              "the FLASK_EFFECT and an appropriate number of FLASK_CHARGES defined as part of the use condition of a given profile rule. " +
                              "Failing to to include these two conditions as part of a rule will likely result in Auto Hotkey Trigger spamming the flask(s), " + 
                              "resulting in a possible kick or ban from the game servers because of sending to many actions to the server. " +
                              "You have been warrned, use common sense when creating profiles/rulse with this tool."));
            ImGui.PopTextWrapPos();
            if (ImGui.CollapsingHeader(this.PluginText.Title("section.common_config", "Common Config", "AhkCommonConfig")))
            {
                ImGui.Checkbox(this.PluginText.Label("settings.debug_mode", "Debug Mode", "AhkDebugMode"), ref this.Settings.DebugMode);
                ImGui.SameLine();
                ImGui.Checkbox(this.PluginText.Label("settings.run_in_hideout", "Trigger rules or execute Autoquit in Hideout", "AhkRunInHideout"), ref this.Settings.ShouldRunInHideout);
                ImGuiHelper.ToolTip(this.PluginText.T("settings.debug_mode.tooltip", "The debug mode may prove to be a helpful tool in troubleshooting Auto HotKey Trigger profile rules that are not preforming as expected. " +
                                    "It can also be used to verify if AutoHotKeyTrigger is spamming the profile rule action or not based on the included conditions of a given profile rule. " +
                                    "It is highly suggested to create and test all new profiles/rules with the debug mode turned on to insure that all rules are preforming as expected."));
                ImGuiHelper.NonContinuousEnumComboBox(this.PluginText.Label("settings.dump_status_effects", "Dump Player Status Effects", "AhkDumpStatusEffects"),
                    ref this.Settings.DumpStatusEffectOnMe);
                ImGuiHelper.ToolTip(this.PluginText.T("settings.dump_status_effects.tooltip", "This hotkey will dump the current active player's buff(s), debuff(s) into a text file in the GameHelper -> Plugins -> " +
                                    $"AutoHotKeyTrigger folder. Use this hotkey if the AutoHotKeyTrigger plugin fails to detect for example: " +
                                    $"bleeds, corrupting blood, poison, freeze, ignites or other de(buffs) currently active on the character."));
                ImGui.Checkbox(this.PluginText.Label("settings.scan_invuln_markers", "Scan nearby Unique monsters for invuln markers (1/sec)", "AhkScanInvulnMarkers"),
                    ref this.Settings.ScanUniqueInvulnMarkers);
                ImGuiHelper.ToolTip(this.PluginText.T("settings.scan_invuln_markers.tooltip", "Discovery tool. Once per second, logs any nearby Unique/boss monster whose Stats or Buffs " +
                                    "contain an entry that could mean it's currently invulnerable (names containing cannot_be_damaged, " +
                                    "invulnerable, cannot_die, immune, untargetable, etc.). It only logs when a monster's marker set CHANGES, " +
                                    "so the damageable<->invulnerable transition is easy to spot. Output goes to the AHK Debug Window " +
                                    "(enable Debug Mode to see it live) and is appended to unique_invuln_markers.txt in the plugin folder."));
                ImGuiHelper.IEnumerableComboBox(this.PluginText.Label("settings.profile", "Profile", "AhkProfile"), this.Settings.Profiles.Keys, ref this.Settings.CurrentProfile);
                if (ImGui.Button(this.PluginText.Label("button.default_profile", "Add/Reset and Activate League Start Default Profile", "AhkDefaultProfile")))
                {
                    this.CreateDefaultProfile();
                }
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("section.add_profile", "Add New Profile", "AhkAddProfile")))
            {
                ImGui.InputText(this.PluginText.Label("settings.name", "Name", "AhkNewProfileName"), ref this.newProfileName, 100);
                ImGui.SameLine();
                if (ImGui.Button(this.PluginText.Label("button.add", "Add", "AhkAddProfileButton")))
                {
                    if (!string.IsNullOrEmpty(this.newProfileName))
                    {
                        this.Settings.Profiles.Add(this.newProfileName, new Profile());
                        this.newProfileName = string.Empty;
                    }
                }
            }

            // separate update to allow settings to draw correctly,
            // does not really hurt performance and only called
            // when the settings window is open
            DynamicCondition.UpdateState();
            if (ImGui.CollapsingHeader(this.PluginText.Title("section.existing_profiles", "Existing Profiles", "AhkExistingProfiles")))
            {
                foreach (var (key, profile) in this.Settings.Profiles)
                {
                    var isOpened = ImGui.TreeNode($"{key} (?)");
                    ImGuiHelper.ToolTip(this.PluginText.T("profiles.tooltip", "Rules (tabs) can be moved via drag and drop. They can be cloned by right click."));
                    if (isOpened)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton(this.PluginText.Label("button.delete_profile", "Delete Profile", $"AhkDeleteProfile_{key}")))
                        {
                            this.Settings.Profiles.Remove(key);
                            if (this.Settings.CurrentProfile == key)
                            {
                                this.Settings.CurrentProfile = string.Empty;
                            }
                        }

                        ImGui.SameLine();
                        if (ImGui.SmallButton(this.PluginText.Label("button.clone_profile", "Clone Profile", $"AhkCloneProfile_{key}")))
                        {
                            this.clonesToAdd.Add(($"{key}1", new(profile)));

                        }

                        profile.DrawSettings(key, this.Settings.Profiles);
                        ImGui.TreePop();
                    }
                }

                this.clonesToAdd.RemoveAll(k => this.Settings.Profiles.TryAdd(k.name, k.value) || true); // remove even if add fails.
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("section.auto_quit", "Auto Quit", "AhkAutoQuit")))
            {
                ImGui.PushItemWidth(ImGui.GetContentRegionAvail().X / 6);
                ImGui.Checkbox(this.PluginText.Label("settings.enable_autoquit", "Enable AutoQuit", "AhkEnableAutoQuit"), ref this.Settings.EnableAutoQuit);
                this.Settings.AutoQuitCondition.Display(true);
                ImGui.Separator();
                ImGui.Checkbox(this.PluginText.Label("settings.enable_autoquit_hotkey", "Enable AutoQuit Manual Hotkey", "AhkEnableAutoQuitHotkey"), ref this.Settings.EnableAutoQuitKey);
                ImGui.Text(this.PluginText.T("settings.autoquit_hotkey", "Hotkey to manually quit game connection: "));
                ImGui.SameLine();
                ImGuiHelper.NonContinuousEnumComboBox("##Manual Quit HotKey", ref this.Settings.AutoQuitKey);
                ImGui.PopItemWidth();
            }
        }

        /// <inheritdoc />
        public override void DrawUI()
        {
            AhkText.Current = this.PluginText;
            if (this.Settings.ScanUniqueInvulnMarkers)
            {
                this.ScanUniqueInvulnMarkers();
            }

            if (this.Settings.DebugMode)
            {
                ImGui.SetNextWindowSize(size, ImGuiCond.FirstUseEver);
                if (ImGui.Begin(this.PluginText.Title("window.debug", "AHK Debug Window", "AhkDebugWindow"), ref this.Settings.DebugMode,
                    this.isDebugWindowHovered ? ImGuiWindowFlags.MenuBar : ImGuiWindowFlags.None))
                {
                    this.isDebugWindowHovered =  ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
                    if (ImGui.BeginMenuBar())
                    {
                        if (ImGui.Button(this.PluginText.Label("button.clear_history", "Clear History", "AhkClearHistory")))
                        {
                            this.keyPressInfo.Clear();
                        }

                        ImGui.EndMenuBar();
                    }

                    for (var i = 0; i < this.keyPressInfo.Count; i++)
                    {
                        ImGui.Text($"{i}-{this.keyPressInfo[i]}");
                    }

                    if (this.keyPressInfoAdded)
                    {
                        ImGui.SetScrollHereY();
                        this.keyPressInfoAdded = false;
                    }

                    if (!string.IsNullOrEmpty(this.debugMessage))
                    {
                        ImGui.Separator();
                        ImGui.TextWrapped(this.PluginText.F("debug.issues", "Issues: {0}", this.debugMessage));
                    }
                }

                ImGui.End();
            }

            this.enabledRules = this.coolingDown = this.triggered = 0;
            this.lastRuleIndex = this.lastConditionIndex = null;
            Profile? profile = null;
            if (!string.IsNullOrEmpty(this.Settings.CurrentProfile) &&
                this.Settings.Profiles.TryGetValue(this.Settings.CurrentProfile, out profile))
            {
                foreach (var rule in profile.Rules)
                {
                    if (rule.Enabled) this.enabledRules++;
                }
            }

            var manualQuit = this.Settings.EnableAutoQuitKey && Utils.IsKeyPressedAndNotTimeout(this.Settings.AutoQuitKey, 200);
            var dump = Utils.IsKeyPressedAndNotTimeout(this.Settings.DumpStatusEffectOnMe, 200);
            var needsGuards = this.enabledRules != 0 || this.Settings.EnableAutoQuit || manualQuit || dump;
            var canExecute = needsGuards && this.ShouldExecutePlugin();

            // A warning in town or hideout needs current state even when execution is blocked.
            // In an enabled hideout, evaluate the condition only once for both consumers.
            var warn = this.Settings.EnableAutoQuit && !this.stopShowingAutoQuitWarning &&
                Core.States.GameCurrentState == GameStateTypes.InGameState &&
                (Core.States.InGameStateObject.CurrentWorldInstance.AreaDetails.IsTown ||
                 Core.States.InGameStateObject.CurrentWorldInstance.AreaDetails.IsHideout);
            var evaluateQuit = this.Settings.EnableAutoQuit && (canExecute || warn);
            var runRules = canExecute && this.enabledRules != 0;
            if (runRules && Core.GHSettings.EnableControllerMode)
            {
                runRules = this.Block("controller", "Controller mode enabled. This plugin doesn't support controllers.");
            }
            else if (runRules && Core.States.InGameStateObject.GameUi.ChatParent.IsChatActive)
            {
                runRules = this.Block("chat", "Chat window is active, so can not drink flasks or trigger skills.");
            }

            if (evaluateQuit || runRules)
            {
                DynamicCondition.UpdateState();
                this.lastContextMs = Environment.TickCount64;
            }

            var autoQuit = evaluateQuit && this.Settings.AutoQuitCondition.Evaluate();
            if (this.Settings.EnableAutoQuit) this.AutoQuitWarningUi(warn && autoQuit);
            if (canExecute && (autoQuit || manualQuit))
            {
                MiscHelper.KillTCPConnectionForProcess(Core.Process.Pid);
            }

            if (canExecute && dump &&
                Core.States.InGameStateObject.CurrentAreaInstance.Player.TryGetComponent<Buffs>(out var buff))
            {
                var data = new System.Text.StringBuilder().AppendLine("===========================================");
                foreach (var statusEffect in buff.StatusEffects)
                {
                    data.AppendLine($"{statusEffect.Key} {statusEffect.Value}");
                }

                File.AppendAllText(Path.Join(this.DllDirectory, "player_status_effect.txt"), data.AppendLine().ToString());
            }

            if (needsGuards && !canExecute) return;
            if (profile == null)
            {
                this.Block("no-profile", "No valid profile selected.");
                return;
            }

            if (this.enabledRules == 0)
            {
                this.Block("idle", "No rules enabled.");
                return;
            }

            if (!runRules) return;
            this.ruleStatus = "evaluating";
            this.ruleLogger ??= this.DebugLog;
            for (var index = 0; index < profile.Rules.Count; index++)
            {
                var rule = profile.Rules[index];
                if (!rule.Enabled) continue;
                rule.Execute(this.ruleLogger);
                if (rule.CoolingDown) this.coolingDown++;
                if (rule.Triggered) this.triggered++;
                if (rule.LastConditionIndex.HasValue)
                {
                    this.lastRuleIndex = index;
                    this.lastConditionIndex = rule.LastConditionIndex;
                }
            }
        }

        /// <summary>
        ///     Discovery helper: once per second, scans nearby Unique/boss monsters and logs any
        ///     Stats/Buffs entry that could indicate the monster is currently invulnerable. Logs
        ///     only when a given monster's marker set changes, so the damageable/invulnerable
        ///     transition is easy to spot. Use the output to identify the real "cannot be damaged"
        ///     signal, then wire it into a proper DynamicCondition.
        /// </summary>
        private void ScanUniqueInvulnMarkers()
        {
            var now = DateTime.Now;
            if ((now - this.lastInvulnScan).TotalSeconds < 1)
            {
                return;
            }

            this.lastInvulnScan = now;
            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                return;
            }

            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            this.seenInvulnEntities.Clear();
            var markers = this.invulnMarkers;
            foreach (var pair in area.AwakeEntities)
            {
                var entity = pair.Value;
                if (entity.EntityType != EntityTypes.Monster)
                {
                    continue;
                }

                if (!entity.TryGetComponent<ObjectMagicProperties>(out var omp) ||
                    omp.Rarity != Rarity.Unique)
                {
                    continue;
                }

                this.seenInvulnEntities.Add(entity.Id);
                markers.Clear();
                if (entity.TryGetComponent<Stats>(out var stats))
                {
                    CollectInvulnStats(stats.StatsChangedByBuffAndActions, "stat", markers);
                    CollectInvulnStats(stats.StatsChangedByItems, "item-stat", markers);
                }

                if (entity.TryGetComponent<Buffs>(out var buffs))
                {
                    foreach (var name in buffs.StatusEffects.Keys)
                    {
                        var lower = name.ToLowerInvariant();
                        if (lower.Contains("invuln") || lower.Contains("immun") ||
                            lower.Contains("cannot") || lower.Contains("untarget") ||
                            lower.Contains("phase") || lower.Contains("damage_taken"))
                        {
                            markers.Add($"buff:{name}");
                        }
                    }
                }

                var report = markers.Count == 0 ? "no-invuln-markers" : string.Join(", ", markers);
                if (this.lastInvulnReport.TryGetValue(entity.Id, out var prev) && prev == report)
                {
                    continue;
                }

                this.lastInvulnReport[entity.Id] = report;
                var line = $"UNIQUE [{entity.Id}] {entity.Path} | state={entity.EntityState} | {report}";
                this.DebugLog(line);
                try
                {
                    File.AppendAllText(
                        Path.Join(this.DllDirectory, "unique_invuln_markers.txt"),
                        $"{now:HH:mm:ss} {line}{Environment.NewLine}");
                }
                catch (IOException)
                {
                    // best-effort logging; ignore transient file-access issues.
                }
            }

            // Dictionary.Remove does not invalidate its enumerators on .NET.
            foreach (var id in this.lastInvulnReport.Keys)
            {
                if (!this.seenInvulnEntities.Contains(id))
                {
                    this.lastInvulnReport.Remove(id);
                }
            }

            markers.Clear();
        }

        private static void CollectInvulnStats(Dictionary<GameStats, int> stats, string prefix, List<string> markers)
        {
            if (stats == null)
            {
                return;
            }

            foreach (var kv in stats)
            {
                if (kv.Value == 0)
                {
                    continue;
                }

                var name = kv.Key.ToString();
                if (name.Contains("cannot_be_damaged") || name.Contains("invulnerable") ||
                    name.Contains("cannot_die") || name.Contains("immun"))
                {
                    markers.Add($"{prefix}:{name}={kv.Value}");
                }
            }
        }

        private void DebugLog(string logText)
        {
            if (this.Settings.DebugMode)
            {
                this.keyPressInfo.Add($"{DateTime.Now.TimeOfDay}: {logText}");
            }

            this.keyPressInfoAdded = true;
        }

        /// <inheritdoc />
        public override void OnDisable()
        {
            this.onAreaChange?.Cancel();
            this.onAreaChange = null;
        }

        /// <inheritdoc />
        public override void OnEnable(bool isGameOpened)
        {
            var jsonData2 = File.ReadAllText(this.DllDirectory + @"/StatusEffectGroup.json");
            JsonDataHelper.StatusEffectGroups = JsonConvert.DeserializeObject<
                Dictionary<string, List<string>>>(jsonData2)
                ?? new Dictionary<string, List<string>>();

            if (File.Exists(this.SettingPathname))
            {
                var content = File.ReadAllText(this.SettingPathname);
                this.Settings = JsonConvert.DeserializeObject<AutoHotKeyTriggerSettings>(
                    content,
                    new JsonSerializerSettings
                    {
                        TypeNameHandling = TypeNameHandling.Auto
                    }) ?? new AutoHotKeyTriggerSettings();
            }
            else
            {
                this.CreateDefaultProfile();
            }

            this.onAreaChange = CoroutineHandler.Start(this.EnableAutoQuitWarningUiOnAreaChange());
        }

        /// <inheritdoc />
        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname) ?? string.Empty);
            var settingsData = JsonConvert.SerializeObject(this.Settings,
                Formatting.Indented,
                new JsonSerializerSettings
                {
                    TypeNameHandling = TypeNameHandling.Auto
                });
            File.WriteAllText(this.SettingPathname, settingsData);
        }

        private bool Block(string reason, string message)
        {
            this.ruleStatus = reason;
            this.debugMessage = message;
            return false;
        }

        private bool ShouldExecutePlugin()
        {
            var cgs = Core.States.GameCurrentState;
            if (cgs != GameStateTypes.InGameState)
            {
                return this.Block("outside-game", cgs == GameStateTypes.EscapeState
                    ? this.PluginText.T("debug.pause_menu", "The pause menu is open.")
                    : "Current game state isn't InGameState.");
            }

            if (!Core.Process.Foreground)
            {
                return this.Block("background", "Game is not in the foreground.");
            }

            var areaDetails = Core.States.InGameStateObject.CurrentWorldInstance.AreaDetails;
            if (areaDetails.IsTown)
            {
                return this.Block("town", "Player is in town.");
            }

            if (!this.Settings.ShouldRunInHideout && areaDetails.IsHideout)
            {
                return this.Block("hideout", "Player is in hideout & hideout execution is turned off.");
            }

            if (Core.States.InGameStateObject.CurrentAreaInstance.Player.TryGetComponent<Life>(out var lifeComp))
            {
                if (lifeComp.Health.Current <= 0)
                {
                    return this.Block("dead", "Player is dead.");
                }
            }
            else
            {
                return this.Block("missing-life", "Can not find player Life component.");
            }

            if (Core.States.InGameStateObject.CurrentAreaInstance.Player.TryGetComponent<Buffs>(out var buffComp))
            {
                if (buffComp.StatusEffects.ContainsKey("grace_period"))
                {
                    return this.Block("grace-period", "Player has Grace Period.");
                }
            }
            else
            {
                return this.Block("missing-buffs", "Can not find player PlayerBuffs component.");
            }

            if (!Core.States.InGameStateObject.CurrentAreaInstance.Player.TryGetComponent<Actor>(out var _))
            {
                return this.Block("missing-actor", "Can not find player Actor component.");
            }

            this.debugMessage = string.Empty;
            return true;
        }

        /// <summary>
        ///     Creates a default profile that is only valid for flasks on newly created character.
        /// </summary>
        private void CreateDefaultProfile()
        {
            Profile profile = new();
            foreach (var rule in Rule.CreateDefaultRules())
            {
                profile.Rules.Add(rule);
            }

            this.Settings.Profiles["LeagueStartDefaultProfile"] = profile;
            this.Settings.CurrentProfile = "LeagueStartDefaultProfile";
            this.Settings.Profiles["ProfileMidGame"] = new();
            this.Settings.Profiles["ProfileEndGame"] = new();
        }

        private void AutoQuitWarningUi(bool open)
        {
            if (open)
            {
                ImGui.OpenPopup("AutoQuitWarningUi");
            }

            if (ImGui.BeginPopup("AutoQuitWarningUi"))
            {
                var warningMsg = this.PluginText.T("warning.autoquit_true", "The current condition you have put for AutoQuit is yielding true.\n" +
                    "This mean you will automatically logout as soon as you leave town/hideout.\n" +
                    "Please update your AutoQuit condition and/or disable it and/or fix your exile state.");
                ImGui.Text(warningMsg);
                if (ImGui.Button(this.PluginText.Label("button.i_understand", "I understand", "AhkAutoQuitUnderstand"), new Vector2(ImGui.CalcTextSize(warningMsg).X, 50f)))
                {
                    this.stopShowingAutoQuitWarning = true;
                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndPopup();
            }
        }

        private IEnumerator<Wait> EnableAutoQuitWarningUiOnAreaChange()
        {
            while (true)
            {
                yield return new Wait(RemoteEvents.AreaChanged);
                this.stopShowingAutoQuitWarning = false;
            }
        }
    }
}
