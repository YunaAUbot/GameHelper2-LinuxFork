// <copyright file="PlayerBuffBarCore.Totems.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace PlayerBuffBar
{
    using System;
    using System.Collections.Generic;
    using System.Text.RegularExpressions;
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameOffsets.Objects.States.InGameState;

    public sealed partial class PlayerBuffBarCore
    {
        private readonly List<BuffDisplayEntry> totemEntries = new();
        private readonly HashSet<uint> deployedIds = new();
        private readonly Dictionary<string, int> totemGroups = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> totemNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> requestedTotemIcons = new(StringComparer.OrdinalIgnoreCase);
        private string? totemArea;

        private void UpdateTotemEntries(Actor actor)
        {
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            var deployed = actor.DeployedEntityRecords;
            if (deployed.Count == 0) return;

            if (this.totemArea != area.AreaHash)
            {
                this.totemArea = area.AreaHash;
                this.totemNames.Clear();
            }

            this.deployedIds.Clear();
            this.totemGroups.Clear();
            for (var i = 0; i < deployed.Count; i++)
            {
                var entityId = (uint)deployed[i].EntityId;
                if (!this.deployedIds.Add(entityId) ||
                    !area.AwakeEntities.TryGetValue(new EntityNodeKey { id = entityId }, out var entity) ||
                    !entity.IsValid || entity.Id != entityId ||
                    !entity.Path.StartsWith("Metadata/Monsters/Totems/", StringComparison.OrdinalIgnoreCase) ||
                    !entity.TryGetComponent<Life>(out var life) || !life.IsAlive)
                {
                    continue;
                }

                var path = entity.Path;
                if (!this.totemNames.TryGetValue(path, out var id))
                {
                    // @ suffixes identify variants/instances, not a separate totem skill.
                    var start = path.LastIndexOf('/') + 1;
                    var suffix = path.IndexOf('@', start);
                    var name = suffix < 0 ? path[start..] : path[start..suffix];
                    id = Regex.Replace(name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant();
                    this.totemNames.Add(path, id);
                }

                this.totemGroups[id] = this.totemGroups.GetValueOrDefault(id) + 1;
            }

            foreach (var (id, count) in this.totemGroups)
            {
                this.totemEntries.Add(new BuffDisplayEntry
                {
                    WatchId = id,
                    IsActive = true,
                    IsTotem = true,
                    Stacks = count,
                    Display = this.Settings.DisplayMode == BuffBarDisplayMode.Icons ? string.Empty : $"{PrettyName(id)} x{count}",
                });

                if (this.Settings.AutoDownloadWikiIcons && this.requestedTotemIcons.Add(id))
                {
                    this.iconLoader.RequestDownloads([id]);
                }
            }

            this.totemEntries.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.WatchId, b.WatchId));
        }
    }
}
