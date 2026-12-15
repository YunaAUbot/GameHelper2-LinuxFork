// <copyright file="LoadedFiles.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.RemoteObjects
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Threading.Tasks;
    using Coroutine;
    using CoroutineEvents;
    using GameOffsets.Objects;
    using GameOffsets.Natives;
    using ImGuiNET;
    using Utils;

    /// <summary>
    ///     Gathers the files loaded in the game for the current area.
    /// </summary>
    public class LoadedFiles : RemoteObjectBase
    {
        private bool areaAlreadyDone;
        private int subscribers;
        private int failedReads;
        private int areaGeneration;
        private bool visualizationRequested;
        private const int BucketBytesLimit = 50_000_000;
        private const int BatchSize = 256;
        private const int SliceBudgetMilliseconds = 2;
        private bool pending = true;
        /// <summary>Whether the current cached scan finished, including a partial result.</summary>
        public bool Ready { get; private set; }

        /// <summary>Count of failed reads and invalid batches in the cached scan.</summary>
        public int FailedReads => this.failedReads;

        /// <summary>Area hash of the cached scan, which may be retained when visiting a town or hideout.</summary>
        public string ScannedArea => this.areaHashCache;

        /// <summary>Publication time of the cached scan, or null until one completes.</summary>
        public DateTimeOffset? ScannedAtUtc { get; private set; }

        public IDisposable Subscribe()
        {
            // Registration and scan publication both run on the host frame thread.
            this.subscribers++;
            this.pending = true;
            return new Subscription(this);
        }

        private sealed class Subscription(LoadedFiles owner) : IDisposable
        {
            private bool disposed;
            public void Dispose()
            {
                if (this.disposed) return;
                this.disposed = true;
                owner.subscribers--;
            }
        }

        private IEnumerator<Wait> InvalidateArea()
        {
            while (true)
            {
                yield return new Wait(RemoteEvents.AreaChanged);
                this.areaGeneration++;
                this.pending = true;
            }
        }
        private string areaHashCache = string.Empty;
        private string filename = string.Empty;
        private string searchText = string.Empty;
        private string[] searchTextSplit = Array.Empty<string>();

        /// <summary>
        ///     Initializes a new instance of the <see cref="LoadedFiles" /> class.
        /// </summary>
        /// <param name="address">address of the remote memory object.</param>
        internal LoadedFiles(IntPtr address)
            : base(address)
        {
            Core.CoroutinesRegistrar.Add(CoroutineHandler.Start(
                this.OnAreaChange(), "[LoadedFiles] Gather Preload Data", int.MaxValue - 1));
            Core.CoroutinesRegistrar.Add(CoroutineHandler.Start(
                this.InvalidateArea(), "[LoadedFiles] Track area changes", int.MaxValue - 1));
        }

        /// <summary>
        ///     Gets the pathname of the files.
        /// </summary>
        public ConcurrentDictionary<string, int> PathNames { get; }

            = new();

        /// <summary>
        ///     Converts the <see cref="LoadedFiles" /> class data to ImGui.
        /// </summary>
        internal override void ToImGui()
        {
            base.ToImGui();
            this.visualizationRequested = true;
            ImGui.Text(this.Ready ? $"Failed preload reads: {this.failedReads}" : "Preload scan pending.");
            ImGui.Text($"Total Loaded Files in current area: {this.PathNames.Count}");
            ImGui.TextWrapped("NOTE: The Overlay caches the preloads when you enter a new map. " +
                              "This cache is only cleared & updated when you enter a new Map. Going to town or " +
                              "hideout isn't considered a new Map. So basically you can find important preloads " +
                              "even after you have completed the whole map/gone to town/hideouts and " +
                              "entered the same Map again.");

            ImGui.Text("File Name: ");
            ImGui.SameLine();
            ImGui.InputText("##filename", ref this.filename, 100);
            ImGui.SameLine();
            if (this.Ready && !this.areaAlreadyDone)
            {
                if (ImGui.Button("Save"))
                {
                    var dir_name = "preload_dumps";
                    Directory.CreateDirectory(dir_name);
                    var dataToWrite = this.PathNames.Keys.ToList();
                    dataToWrite.Sort();
                    File.WriteAllText(
                        Path.Join(dir_name, this.filename),
                        string.Join("\n", dataToWrite));
                    this.areaAlreadyDone = true;
                }
            }
            else
            {
                ImGuiHelper.DrawDisabledButton("Save");
            }

            ImGui.Text("Search:    ");
            ImGui.SameLine();
            if (ImGui.InputText("##LoadedFiles", ref this.searchText, 50))
            {
                this.searchTextSplit = this.searchText.ToLower().Split(",", StringSplitOptions.RemoveEmptyEntries);
            }

            ImGui.Text("NOTE: Search is Case-Insensitive. Use commas (,) to narrow down the resulting files.");
            if (!string.IsNullOrEmpty(this.searchText))
            {
                if (ImGui.BeginChild("Result##loadedfiles", Vector2.Zero, ImGuiChildFlags.Borders))
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0, 0, 0, 0));
                    foreach (var kv in this.PathNames)
                    {
                        var containsAll = true;
                        for (var i = 0; i < this.searchTextSplit.Length; i++)
                        {
                            if (!kv.Key.ToLower().Contains(this.searchTextSplit[i]))
                            {
                                containsAll = false;
                            }
                        }

                        if (containsAll)
                        {
                            if (ImGui.SmallButton($"AreaId: {kv.Value} Path: {kv.Key}"))
                            {
                                ImGui.SetClipboardText(kv.Key);
                            }
                        }
                    }

                    ImGui.PopStyleColor();
                    ImGui.EndChild();
                }
            }
        }

        /// <inheritdoc />
        protected override void CleanUpData()
        {
            this.PathNames.Clear();
            this.Ready = false;
            this.ScannedAtUtc = null;
            this.failedReads = 0;
            this.areaGeneration++;
            this.pending = true;
            this.areaHashCache = string.Empty;
            this.areaAlreadyDone = false;
            this.filename = string.Empty;
        }

        /// <summary>
        ///     this function is overrided to do nothing because it's done @ AreaChange event.
        /// </summary>
        /// <param name="hasAddressChanged">ignore me.</param>
        protected override void UpdateData(bool hasAddressChanged) { }

        private LoadedFilesRootObject[] GetAllPointers()
        {
            var totalFiles = LoadedFilesRootObject.TotalCount;
            var reader = Core.Process.Handle;
            return reader.TryReadMemory<IntPtr>(this.Address, out var root)
                ? reader.ReadMemoryArray<LoadedFilesRootObject>(root, totalFiles)
                : Array.Empty<LoadedFilesRootObject>();
        }

        private static bool TryGetCount(StdBucket bucket, int elementSize, out int count)
        {
            count = 0;
            var vector = bucket.Data;
            if (vector.First == vector.Last) return true;
            if (bucket.Capacity <= 0 ||
                !SafeMemoryHandle.IsValidAddress(vector.First) ||
                !SafeMemoryHandle.IsValidAddress(vector.Last) ||
                vector.End.ToInt64() < vector.Last.ToInt64())
                return false;

            var size = vector.Last.ToInt64() - vector.First.ToInt64();
            if (size <= 0 || size > BucketBytesLimit || size % elementSize != 0) return false;
            count = (int)size / elementSize;
            return true;
        }

        private void ScanBatch(SafeMemoryHandle reader, IntPtr start, int count, int areaChange, ParallelOptions parallel)
        {
            var pointers = reader.ReadMemoryArray<FilesPointerStructure>(start, count);
            if (pointers.Length != count)
            {
                this.failedReads++;
                return;
            }

            if (pointers.Length < 32)
            {
                foreach (var pointer in pointers)
                    this.AddFileIfLoadedInCurrentArea(reader, pointer.FilesPointer, areaChange);
            }
            else
            {
                Parallel.ForEach(pointers, parallel, pointer =>
                    this.AddFileIfLoadedInCurrentArea(reader, pointer.FilesPointer, areaChange));
            }
        }

        private void AddFileIfLoadedInCurrentArea(SafeMemoryHandle reader, IntPtr address, int areaChange)
        {
            if (address == IntPtr.Zero) return;
            if (!reader.TryReadMemory<FileInfoValueStruct>(address, out var information))
            {
                System.Threading.Interlocked.Increment(ref this.failedReads);
                return;
            }
            if (information.AreaChangeCount > FileInfoValueStruct.IGNORE_FIRST_X_AREAS &&
                information.AreaChangeCount == areaChange)
            {
                var name = reader.ReadStdWString(information.Name);
                var suffix = name.IndexOf('@');
                if (suffix >= 0) name = name[..suffix];
                if (name.Length != 0)
                    this.PathNames.TryAdd(name, areaChange);
                else
                    System.Threading.Interlocked.Increment(ref this.failedReads);
            }
        }

        private IEnumerator<Wait> OnAreaChange()
        {
            while (true)
            {
                yield return new Wait(GameHelperEvents.PostPerFrameDataUpdate);
                var inspect = this.visualizationRequested;
                this.visualizationRequested = false;
                if (!this.pending || this.Address == IntPtr.Zero ||
                    (this.subscribers == 0 && (!inspect || !Core.GHSettings.ShowDataVisualization)))
                {
                    continue;
                }

                this.pending = false;
                LoadedFilesRootObject[] filesRootObjs;
                SafeMemoryHandle reader;
                try
                {
                    var areaHash = Core.States.InGameStateObject.CurrentAreaInstance.AreaHash;
                    var iH = Core.States.InGameStateObject.CurrentWorldInstance.AreaDetails.IsHideout;
                    var iT = Core.States.InGameStateObject.CurrentWorldInstance.AreaDetails.IsTown;
                    var name = Core.States.AreaLoading.CurrentAreaName;
                    if ((iH && Core.GHSettings.SkipPreloadedFilesInHideout) || iT ||
                        (this.Ready && areaHash == this.areaHashCache))
                    {
                        continue;
                    }

                    this.CleanUpData();
                    this.pending = false;
                    this.filename = $"{name}_{areaHash}.txt";
                    this.areaAlreadyDone = false;
                    this.areaHashCache = areaHash;

                    filesRootObjs = this.GetAllPointers();
                    reader = Core.Process.Handle;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[LoadedFiles.OnAreaChange.setup] {ex}");
                    continue;
                }

                var generation = this.areaGeneration;
                var areaChange = Core.AreaChangeCounter.Value;
                var parallel = new ParallelOptions { MaxDegreeOfParallelism = Core.GHSettings.EntityReaderMaxDegreeOfParallelism };
                var elementSize = System.Runtime.InteropServices.Marshal.SizeOf<FilesPointerStructure>();
                if (filesRootObjs.Length != LoadedFilesRootObject.TotalCount)
                    this.failedReads++;
                var sliceStarted = Stopwatch.GetTimestamp();
                foreach (var root in filesRootObjs)
                {
                    var bucket = root.LoadedFiles;
                    if (!TryGetCount(bucket, elementSize, out var count))
                    {
                        this.failedReads++;
                        continue;
                    }
                    for (var i = 0; i < count; i += BatchSize)
                    {
                        this.ScanBatch(reader, bucket.Data.First + i * elementSize,
                            Math.Min(BatchSize, count - i), areaChange, parallel);
                        if (Stopwatch.GetElapsedTime(sliceStarted).TotalMilliseconds < SliceBudgetMilliseconds)
                            continue;
                        yield return new Wait(0d);
                        if (generation != this.areaGeneration) break;
                        sliceStarted = Stopwatch.GetTimestamp();
                    }
                    if (generation != this.areaGeneration) break;
                }

                if (generation != this.areaGeneration) continue;
                this.Ready = true;
                this.ScannedAtUtc = DateTimeOffset.UtcNow;
                if (this.failedReads > 0)
                    Console.WriteLine($"[LoadedFiles] Partial scan of {this.areaHashCache}: {this.failedReads} failed reads.");
                try
                {
                    CoroutineHandler.RaiseEvent(HybridEvents.PreloadsUpdated);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[LoadedFiles.OnAreaChange.raise] {ex}");
                }
            }
        }
    }
}