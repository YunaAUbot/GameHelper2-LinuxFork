// <copyright file="WorldDrawingCore.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace WorldDrawing
{
    using System.IO;
    using GameHelper.Plugin;
    using ImGuiNET;
    using Newtonsoft.Json;


    /// <summary>
    /// <see cref="WorldDrawingCore"/> plugin.
    /// </summary>
    public sealed class WorldDrawingCore : PCore<WorldDrawingSettings>, IDiagnosticProvider
    {
        private bool loadedConfiguration;

        /// <inheritdoc/>
        public object GetDiagnostics() => new
        {
            status = "not-implemented",
            rendering = false,
            configurationLoaded = this.loadedConfiguration,
        };

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        /// <inheritdoc/>
        public override void DrawSettings()
        {
            ImGui.TextDisabled(this.PluginText.T("status.not_implemented", "WorldDrawing is not implemented. Enabling it does not draw anything."));
        }

        /// <inheritdoc/>
        public override void DrawUI()
        {
        }

        /// <inheritdoc/>
        public override void OnDisable()
        {
        }

        /// <inheritdoc/>
        public override void OnEnable(bool isGameOpened)
        {
            this.loadedConfiguration = false;
            if (File.Exists(this.SettingPathname))
            {
                var content = File.ReadAllText(this.SettingPathname);
                var settings = JsonConvert.DeserializeObject<WorldDrawingSettings>(content);
                this.loadedConfiguration = settings != null;
                this.Settings = settings ?? new WorldDrawingSettings();
            }
        }

        /// <inheritdoc/>
        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname) ?? string.Empty);
            var settingsData = JsonConvert.SerializeObject(this.Settings, Formatting.Indented);
            File.WriteAllText(this.SettingPathname, settingsData);
        }

    }
}
