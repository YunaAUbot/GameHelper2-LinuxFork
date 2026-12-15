using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Diagnostics;
using System.Text.RegularExpressions;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.Plugin.Price;
using GameHelper.RemoteEnums;
using GameHelper.RemoteObjects.Components;
using GameHelper.RemoteObjects.States.InGameStateObjects;
using GameHelper.RemoteObjects.UiElement;
using EntityNodeKey = GameOffsets.Objects.States.InGameState.EntityNodeKey;
using GameOffsets.Objects.UiElement;
using ImGuiNET;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LootValue;

public sealed class LootValueCore : PCore<LootValueSettings>, IDiagnosticProvider
{
	private readonly struct LootLabel(uint entityId, Render render, string text, uint color, bool highlight)
	{
		public uint EntityId { get; } = entityId;

		public Render Render { get; } = render;

		public string Text { get; } = text;

		public uint Color { get; } = color;

		public bool Highlight { get; } = highlight;
	}

	private readonly struct SlotInfo(nint itemAddress, Vector2 position, Vector2 size, string valueText, ScrollBinding scroll)
	{
		public nint ItemAddress { get; } = itemAddress;

		public Vector2 Position { get; } = position;

		public Vector2 Size { get; } = size;

		public string ValueText { get; } = valueText;

		public ScrollBinding Scroll { get; } = scroll;
	}

	private readonly struct ExchangePriceLabel(Vector2 position, string text, uint color, bool highlight)
	{
		public Vector2 Position { get; } = position;

		public string Text { get; } = text;

		public uint Color { get; } = color;

		public bool Highlight { get; } = highlight;
	}

	private readonly struct SlotElementCandidate(nint elementAddress, nint parentAddress, ScrollBinding scroll, nint itemAddress)
	{
		public nint ElementAddress { get; } = elementAddress;

		public nint ParentAddress { get; } = parentAddress;

		public ScrollBinding Scroll { get; } = scroll;

		public nint ItemAddress { get; } = itemAddress;
	}

	private readonly record struct SlotTraversalNode(nint Address, nint ParentAddress, ScrollBinding Scroll);

	private sealed class SlotCandidateWork
	{
		public SlotElementCandidate Candidate { get; }

		public Vector2 Position { get; }

		public Vector2 Size { get; }

		public Item? Item { get; set; }

		public SlotCandidateWork(SlotElementCandidate candidate, Vector2 position, Vector2 size)
		{
			Candidate = candidate;
			Position = position;
			Size = size;
		}
	}

	private sealed class SlotScanContext
	{
		public Vector2 PanelPosition { get; }

		public Vector2 PanelSize { get; }

		public LootValuePricingPass Pricing { get; private set; }

		public void RestartPricing(LootValuePricingPass pricing)
		{
			Pricing = pricing;
			Report.ResetPricing();
		}

		public SlotScanReport Report { get; }

		public HashSet<nint> Visited { get; } = new HashSet<nint>();

		public HashSet<nint> UniquePointers { get; } = new HashSet<nint>();

		public SlotScanContext(nint address, Vector2 position, Vector2 size, LootValuePricingPass pricing)
		{
			PanelPosition = position;
			PanelSize = size;
			Pricing = pricing;
			Report = new SlotScanReport(address);
		}
	}

	private readonly struct ScrollBinding(nint holderAddress, nint thumbAddress, float contentHeight, float scanOffsetY, float clipTop, float clipBottom)
	{
		public bool IsActive
		{
			get
			{
				if (HolderAddress != IntPtr.Zero)
				{
					return ThumbAddress != IntPtr.Zero;
				}
				return false;
			}
		}

		public nint HolderAddress { get; } = holderAddress;

		public nint ThumbAddress { get; } = thumbAddress;

		public float ContentHeight { get; } = contentHeight;

		public float ScanOffsetY { get; } = scanOffsetY;

		public float ClipTop { get; } = clipTop;

		public float ClipBottom { get; } = clipBottom;
	}

	private readonly struct ScrollFrameState
	{
		public static ScrollFrameState None { get; } = new ScrollFrameState(IntPtr.Zero, 0f, float.NegativeInfinity, float.PositiveInfinity, ScrollProbeStatus.NotApplicable);

		public nint HolderAddress { get; }

		public float OffsetDeltaY { get; }

		public float ClipTop { get; }

		public float ClipBottom { get; }

		public ScrollProbeStatus Status { get; }

		public static ScrollFrameState Unavailable(nint holderAddress)
		{
			return new ScrollFrameState(holderAddress, 0f, float.PositiveInfinity, float.NegativeInfinity, ScrollProbeStatus.Unavailable);
		}

		public ScrollFrameState(nint holderAddress, float offsetDeltaY, float clipTop, float clipBottom, ScrollProbeStatus status = ScrollProbeStatus.Succeeded)
		{
			HolderAddress = holderAddress;
			OffsetDeltaY = offsetDeltaY;
			ClipTop = clipTop;
			ClipBottom = clipBottom;
			Status = status;
		}
	}

	private sealed class SlotScanReport
	{
		public const int MaxSamples = 8;

		private readonly HashSet<nint> sampledPointers = new HashSet<nint>();

		public nint PanelAddress { get; }

		public int VisitedElements { get; set; }

		public int NonZeroPointers { get; set; }

		public int UniquePointers { get; set; }

		public int ScrollContainers { get; set; }

		public float ScrollOffsetY { get; set; }

		public int ValidItems { get; set; }

		public PriceDecisions Prices { get; private set; } = new();

		public int NotVisible { get; set; }

		public int VisibleSlots { get; set; }

		public ScrollProbeStatus ScrollStatus { get; set; }

		public void ResetPricing()
		{
			Prices = new();
			NotVisible = ValidItems = VisibleSlots = RejectedCandidates = 0;
			sampledPointers.Clear();
			RejectedSamples.Clear();
		}

		public object Diagnostics() => new
		{
			Open = PanelAddress != 0, VisitedElements, NonZeroPointers, UniquePointers, ValidItems,
			RejectedCandidates, NotVisible, Prices = Prices.Snapshot(), VisibleSlots, ScrollContainers, ScrollStatus = ScrollStatus.ToString(),
		};

		public int RejectedCandidates { get; private set; }

		public List<string> RejectedSamples { get; } = new List<string>();

		public SlotScanReport(nint panelAddress)
		{
			PanelAddress = panelAddress;
		}

		public void AddRejected(nint elementAddress, nint itemAddress, string reason)
		{
			RejectedCandidates++;
			if (RejectedSamples.Count < 8 && sampledPointers.Add(itemAddress))
			{
				RejectedSamples.Add($"ui=0x{((IntPtr)elementAddress).ToInt64():X}  candidate=0x{((IntPtr)itemAddress).ToInt64():X}  {reason}");
			}
		}
	}

	private readonly record struct TagQuery(nint Address, string Label, string Name, int Stack);

	private readonly struct TagChip(nint elementAddress, string label, string text, uint color, bool highlight)
	{
		public nint ElementAddress { get; } = elementAddress;

		public string Label { get; } = label;

		public string Text { get; } = text;

		public uint Color { get; } = color;

		public bool Highlight { get; } = highlight;
	}

	private readonly struct Tracked(Vector2 pos, Vector2 vel)
	{
		public Vector2 Pos { get; } = pos;

		public Vector2 Vel { get; } = vel;
	}

	private const int UiElementItemAddressOffset = ItemService.DefaultSlotOffset;


	private static readonly int[] CurrencyExchangeRootPath = new int[3] { 114, 20, 6 };

	private readonly record struct GroundLayout(nint Root, nint Left, nint Right, bool Tags, bool World, bool Diagnostics);
	private readonly record struct PriceOptions(int Currency, float Minimum, float UniqueMinimum);
	private readonly record struct GroundOptions(float Highlight, Vector4 HighlightColor, Vector4 TextColor, bool Reveal);

	private sealed class GroundReport
	{
		public int Entities;
		public int WorldPaths;
		public int ItemPaths;
		public int WorldItems;
		public int ValidItems;
		public int UiVisited;
		public int NotVisible;
		public int UnmatchedLabels;
		public int Frames;
		public long Started = Stopwatch.GetTimestamp();
		public double DurationMs;
		public PriceDecisions Items = new();
		public PriceDecisions Tags = new();

		public object Diagnostics() => new
		{
			Entities, WorldItems, ValidItems, UiVisited, NotVisible, UnmatchedLabels, Frames, DurationMs, Items = Items.Snapshot(), Tags = Tags.Snapshot(),
		};
	}

	private List<LootLabel> cachedLabels = new();
	private List<LootLabel> pendingLabels = new();
	private readonly Dictionary<uint, Tracked> trackWorld = new();
	private readonly HashSet<uint> liveWorld = new();
	private readonly HashSet<nint> liveTags = new();
	private readonly HashSet<nint> tagVisited = new();
	private readonly List<string> diagSamples = new();
	private readonly List<string> pendingSamples = new();
	private string diagSummary = string.Empty;
	private GroundLayout groundLayout;
	private PriceOptions priceOptions;
	private GroundOptions groundOptions;
	private LootValuePricingPass currentPricing;
	private LootValuePricingPass groundPricing;
	private string? areaHash;
	private nint areaAddress;
	private nint uiAddress;
	private GroundReport? groundWork;
	private GroundReport? groundReport;
	private IEnumerator<KeyValuePair<EntityNodeKey, Entity>>? groundEntities;
	private IncrementalPanelScan<nint, TagQuery, TagQuery, TagChip>? tagScan;
	private const int EntityBudget = 256;
	private const int WorldItemBudget = 12;
	private const int TagTraversalBudget = 128;
	private const int TagPricingBudget = 12;
	private DateTime groundCompletedUtc;
	private int drawnTags;
	private bool paused;

	private const int SlotTraversalBudgetPerFrame = 64;

	private const int SlotRectangleBudgetPerFrame = 8;

	private const int SlotValidationBudgetPerFrame = 8;

	private const int SlotPricingBudgetPerFrame = 8;

	private static readonly int ScrollRectangleProbeBudgetPerFrame = ScrollProbePolicy.RequiredBudget(64, 3, 3, 2);

	private const int MaxSlotTraversalElements = 5000;

	private IReadOnlyList<TagChip> cachedTagChips = Array.Empty<TagChip>();
	private readonly Dictionary<nint, Tracked> trackTag = new();
	private DateTime nextTagScanUtc = DateTime.MinValue;
	private DateTime slotCompletedUtc;
	private long slotStarted;
	private double slotDurationMs;
	private int slotFrames;
	private PanelScanBudget lastSlotBudget;
	private PriceDecisions exchangePrices = new();

	private readonly HashSet<string> groundTagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private readonly HashSet<string> groundUniqueTagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private readonly HashSet<string> groundOrdinaryTagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private readonly Dictionary<string, string> groundUniqueLookupTexts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

	private SlotScanReport leftSlotReport = new SlotScanReport(IntPtr.Zero);

	private SlotScanReport rightSlotReport = new SlotScanReport(IntPtr.Zero);

	private SlotScanReport ritualSlotReport = new SlotScanReport(IntPtr.Zero);

	private IReadOnlyList<SlotInfo> cachedLeftSlots = Array.Empty<SlotInfo>();

	private IReadOnlyList<SlotInfo> cachedRightSlots = Array.Empty<SlotInfo>();

	private IReadOnlyList<SlotInfo> cachedRitualSlots = Array.Empty<SlotInfo>();

	private nint cachedLeftPanelAddress;

	private nint cachedRightPanelAddress;

	private nint cachedRitualGridAddress;

	private readonly RitualRewardGridPathPolicy ritualGrid = new();

	private DateTime nextSlotScanUtc = DateTime.MinValue;

	private IncrementalPanelScan<SlotTraversalNode, SlotElementCandidate, SlotCandidateWork, SlotInfo>[]? slotScans;

	private readonly IncrementalPanelScanScheduler<SlotTraversalNode, SlotElementCandidate, SlotCandidateWork, SlotInfo> slotScanScheduler = new IncrementalPanelScanScheduler<SlotTraversalNode, SlotElementCandidate, SlotCandidateWork, SlotInfo>();

	private SlotScanContext? leftSlotScanContext;

	private SlotScanContext? rightSlotScanContext;

	private SlotScanContext? ritualSlotScanContext;

	private ScrollRectangleProbeBudget scrollRectangleProbeBudget;

	private readonly List<ExchangePriceLabel> cachedExchangeLabels = new List<ExchangePriceLabel>();

	private DateTime nextExchangeScanUtc = DateTime.MinValue;

	public override IReadOnlyCollection<string> ConflictsWith => new string[1] { "RitualHelper" };

	public override int ConflictPriority => 100;

	private string SettingPathname => Path.Join(DllDirectory, "config", "settings.txt");

	public override void OnEnable(bool isGameOpened)
	{
		bool flag = true;
		if (File.Exists(SettingPathname))
		{
			try
			{
				string text = File.ReadAllText(SettingPathname);
				flag = JObject.Parse(text)["ShowStashOverlay"] == null;
				Settings = JsonConvert.DeserializeObject<LootValueSettings>(text) ?? new LootValueSettings();
			}
			catch (Exception ex)
			{
				Console.WriteLine("[LootValue] Failed to load settings: " + ex.Message);
				Settings = new LootValueSettings();
			}
		}
		if (flag && TryMigrateStashValueSettings())
		{
			SaveSettings();
		}
	}

	private bool TryMigrateStashValueSettings()
	{
		string text = Directory.GetParent(DllDirectory)?.FullName;
		if (text == null)
		{
			return false;
		}
		string[] array = new string[2] { "StashValueByZx0", "StashValue" };
		foreach (string text2 in array)
		{
			string path = Path.Join(text, text2, "config", "settings.txt");
			if (File.Exists(path))
			{
				try
				{
					JObject jObject = JObject.Parse(File.ReadAllText(path));
					Settings.ShowStashOverlay = jObject.Value<bool?>("ShowOverlay") ?? Settings.ShowStashOverlay;
					Settings.ShowInventoryOverlay = jObject.Value<bool?>("ShowInventoryOverlay") ?? Settings.ShowInventoryOverlay;
					Settings.HideSlotPricesOnHover = jObject.Value<bool?>("HidePriceOnHover") ?? Settings.HideSlotPricesOnHover;
					Settings.ShowSlotDebugInfo = jObject.Value<bool?>("ShowDebugInfo") ?? Settings.ShowSlotDebugInfo;
					Settings.SlotFontScale = jObject.Value<float?>("PriceFontScale") ?? Settings.SlotFontScale;
					Settings.SlotOffsetX = jObject.Value<float?>("PriceOffsetX") ?? Settings.SlotOffsetX;
					Settings.SlotOffsetY = jObject.Value<float?>("PriceOffsetY") ?? Settings.SlotOffsetY;
					return true;
				}
				catch (Exception ex)
				{
					Console.WriteLine("[LootValue] Failed to migrate " + text2 + " settings: " + ex.Message);
				}
			}
		}
		return false;
	}

	public override void OnDisable()
	{
		ResetScans();
		areaHash = null;
		areaAddress = uiAddress = 0;
		currentPricing = default;
	}

	private void ResetScans()
	{
		ClearGround();
		ClearSlotScans();
		cachedExchangeLabels.Clear();
		exchangePrices = new();
		nextExchangeScanUtc = DateTime.MinValue;
	}

	private void ClearGround()
	{
		groundEntities?.Dispose();
		groundEntities = null;
		groundPricing = default;
		groundReport = groundWork = null;
		tagScan?.Clear();
		tagVisited.Clear();
		cachedTagChips = Array.Empty<TagChip>();
		cachedLabels.Clear();
		pendingLabels.Clear();
		trackWorld.Clear();
		trackTag.Clear();
		groundTagNames.Clear();
		groundUniqueTagNames.Clear();
		groundOrdinaryTagNames.Clear();
		groundUniqueLookupTexts.Clear();
		nextTagScanUtc = groundCompletedUtc = DateTime.MinValue;
		drawnTags = 0;
		diagSummary = string.Empty;
		diagSamples.Clear();
		pendingSamples.Clear();
	}

	public object GetDiagnostics()
	{
		var now = DateTime.UtcNow;
		double? Age(DateTime time) => time == DateTime.MinValue ? null : Math.Max(0, (now - time).TotalMilliseconds);
		return new
		{
			paused, currentPricing.Revision, PriceAgeMs = Age(currentPricing.LastFetchUtc?.UtcDateTime ?? DateTime.MinValue),
			Ground = new
			{
				InProgress = groundWork != null, EntityPhase = groundEntities != null, AgeMs = Age(groundCompletedUtc),
				Progress = groundWork?.Diagnostics(), Last = groundReport?.Diagnostics(), drawnTags,
				WorldLabels = cachedLabels.Count, TagLabels = cachedTagChips.Count,
			},
			Slots = new
			{
				InProgress = slotScans?.Any(scan => !scan.IsComplete) ?? false,
				Aborted = slotScans?.Any(scan => scan.IsComplete && !scan.LastRunSucceeded) ?? false,
				AgeMs = Age(slotCompletedUtc), slotDurationMs, slotFrames, LastFrameWork = lastSlotBudget,
				Left = (leftSlotScanContext?.Report ?? leftSlotReport).Diagnostics(),
				Right = (rightSlotScanContext?.Report ?? rightSlotReport).Diagnostics(),
				Ritual = (ritualSlotScanContext?.Report ?? ritualSlotReport).Diagnostics(),
			},
			Exchange = exchangePrices.Snapshot(),
		};
	}

	public override void SaveSettings()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(SettingPathname) ?? string.Empty);
			File.WriteAllText(SettingPathname, JsonConvert.SerializeObject(Settings, Formatting.Indented));
		}
		catch (Exception ex)
		{
			Console.WriteLine("[LootValue] Failed to save settings: " + ex.Message);
		}
	}

	public override void DrawSettings()
	{
		ImGui.Checkbox(base.PluginText.Label("settings.show_overlay", "Show value over ground items", "LootValueShowOverlay"), ref Settings.ShowOverlay);
		ImGui.Checkbox(base.PluginText.Label("settings.anchor_to_loot_tags", "Anchor to loot labels (no overlap when items pile up)", "LootValueAnchorToLootTags"), ref Settings.AnchorToLootTags);
		ImGui.Checkbox(base.PluginText.Label("settings.show_stash_overlay", "Show value over stash items", "LootValueShowStashOverlay"), ref Settings.ShowStashOverlay);
		ImGui.Checkbox(base.PluginText.Label("settings.show_inventory_overlay", "Show value over inventory items", "LootValueShowInventoryOverlay"), ref Settings.ShowInventoryOverlay);
		ImGui.Checkbox(base.PluginText.Label("settings.show_ritual_overlay", "Show value over Ritual rewards", "LootValueShowRitualOverlay"), ref Settings.ShowRitualOverlay);
		ImGui.Checkbox(base.PluginText.Label("settings.show_currency_exchange_overlay", "Show owned-stack values in Currency Exchange", "LootValueShowCurrencyExchangeOverlay"), ref Settings.ShowCurrencyExchangeOverlay);
		ImGui.Checkbox(base.PluginText.Label("settings.hide_when_game_unfocused", "Hide values when game is not focused", "LootValueHideWhenGameUnfocused"), ref Settings.HideWhenGameInBackground);
		ImGui.Checkbox(base.PluginText.Label("settings.hide_slot_prices_on_hover", "Hide item-panel values while hovering an item", "LootValueHideSlotPricesOnHover"), ref Settings.HideSlotPricesOnHover);
		ImGui.Checkbox(base.PluginText.Label("settings.reveal_unidentified_uniques", "Reveal unidentified uniques (by art)", "LootValueRevealUnidentifiedUniques"), ref Settings.RevealUnidentifiedUniques);
		ImGui.Checkbox(base.PluginText.Label("settings.diagnostics_window", "Diagnostics window", "LootValueDiagnosticsWindow"), ref Settings.DiagnosticsMode);
		ImGui.Checkbox(base.PluginText.Label("settings.slot_diagnostics", "Item-panel slot diagnostics", "LootValueSlotDiagnostics"), ref Settings.ShowSlotDebugInfo);
		ImGui.Separator();
		ImGui.Text(base.PluginText.T("section.display", "Display"));
		if (ImGui.RadioButton(base.PluginText.Label("currency.chaos", "Chaos", "LootValueCurrencyChaos"), Settings.DisplayCurrency == 2))
		{
			Settings.DisplayCurrency = 2;
		}
		ImGui.SameLine();
		if (ImGui.RadioButton(base.PluginText.Label("currency.exalted", "Exalted", "LootValueCurrencyExalted"), Settings.DisplayCurrency == 1))
		{
			Settings.DisplayCurrency = 1;
		}
		ImGui.SameLine();
		if (ImGui.RadioButton(base.PluginText.Label("currency.divine", "Divine", "LootValueCurrencyDivine"), Settings.DisplayCurrency == 0))
		{
			Settings.DisplayCurrency = 0;
		}
		ImGui.SliderFloat(base.PluginText.Label("settings.min_value_to_show", "Min ordinary value to show (ex)", "LootValueMinValueToShow"), ref Settings.MinValueEx, 0f, 50f, "%.2f");
		ImGui.SliderFloat(base.PluginText.Label("settings.unique_min_value_to_show", "Min Unique value to show (ex)", "LootValueUniqueMinValueToShow"), ref Settings.UniqueMinValueEx, 0f, 50f, "%.2f");
		ImGui.SliderFloat(base.PluginText.Label("settings.highlight_from", "Highlight from (ex)", "LootValueHighlightFrom"), ref Settings.HighlightMinEx, 0f, 200f, "%.1f");
		ImGui.SliderFloat(base.PluginText.Label("settings.font_size", "Font size", "LootValueFontSize"), ref Settings.FontSize, 8f, 48f, "%.0f");
		ImGui.SliderFloat(base.PluginText.Label("settings.highlight_font_size", "Highlight font size", "LootValueHighlightFontSize"), ref Settings.HighlightFontSize, 8f, 64f, "%.0f");
		ImGui.Checkbox(base.PluginText.Label("settings.highlight_bold", "Highlight bold", "LootValueHighlightBold"), ref Settings.HighlightBold);
		ImGui.SliderFloat(base.PluginText.Label("settings.vertical_offset", "Vertical offset", "LootValueVerticalOffset"), ref Settings.OffsetY, -50f, 50f);
		ImGui.SliderFloat(base.PluginText.Label("settings.slot_font_scale", "Stash/inventory font scale", "LootValueSlotFontScale"), ref Settings.SlotFontScale, 0.5f, 2f, "%.2f");
		ImGui.SliderFloat(base.PluginText.Label("settings.slot_horizontal_offset", "Stash/inventory horizontal offset", "LootValueSlotOffsetX"), ref Settings.SlotOffsetX, -50f, 50f);
		ImGui.SliderFloat(base.PluginText.Label("settings.slot_vertical_offset", "Stash/inventory vertical offset", "LootValueSlotOffsetY"), ref Settings.SlotOffsetY, -50f, 50f);
		ImGui.Checkbox(base.PluginText.Label("settings.smooth_label_motion", "Smooth label motion (velocity tracking)", "LootValueSmoothLabelMotion"), ref Settings.InterpolatePosition);
		if (Settings.InterpolatePosition)
		{
			ImGui.SliderInt(base.PluginText.Label("settings.jitter_filter", "Jitter filter (lower=stronger, no lag)", "LootValueJitterFilter"), ref Settings.InterpolationRate, 1, 1000);
		}
		ImGui.SliderInt(base.PluginText.Label("settings.rescan_interval", "Rescan interval (ms)", "LootValueRescanInterval"), ref Settings.RescanIntervalMs, 16, 1000);
		ImGui.TextDisabled(base.PluginText.T("settings.rescan_interval.tooltip", "Positions redraw every frame; rescan only re-detects items/prices."));
		ImGui.SliderInt(base.PluginText.Label("settings.slot_rescan_interval", "Stash/inventory rescan interval (ms)", "LootValueSlotRescanInterval"), ref Settings.SlotRescanIntervalMs, 100, 2000);
		ImGui.TextDisabled(base.PluginText.T("settings.slot_rescan_interval.tooltip", "Cached slot values draw every frame; panel traversal and pricing run at this interval."));
		ImGui.ColorEdit4(base.PluginText.Label("settings.text_color", "Text color", "LootValueTextColor"), ref Settings.TextColor);
		ImGui.ColorEdit4(base.PluginText.Label("settings.highlight_color", "Highlight color", "LootValueHighlightColor"), ref Settings.HighlightColor);
		if (ImGui.Button(base.PluginText.Label("button.refresh_prices_now", "Refresh prices now", "LootValueRefreshPricesNow")))
		{
			LootValuePricingPass.Capture(() => PriceProviderRegistry.Current).RequestRefreshSafely();
		}
	}

	public override void DrawUI()
	{
		if (Core.States.GameCurrentState != GameStateTypes.InGameState)
		{
			if (areaHash != null) OnDisable();
			paused = true;
			return;
		}

		var state = Core.States.InGameStateObject;
		var area = state.CurrentAreaInstance;
		var ui = state.GameUi;
		paused = Settings.HideWhenGameInBackground && !Core.Process.Foreground;
		if (paused) return;

		var pricing = LootValuePricingPass.Capture(static () => PriceProviderRegistry.Current);
		var options = new PriceOptions(Settings.DisplayCurrency, Settings.MinValueEx, Settings.UniqueMinValueEx);
		if (areaAddress != area.Address || areaHash != area.AreaHash || uiAddress != ui.Address ||
			!pricing.SameIdentity(currentPricing))
		{
			ResetScans();
			areaAddress = area.Address;
			areaHash = area.AreaHash;
			uiAddress = ui.Address;
		}
		else if (!pricing.SameGeneration(currentPricing) || options != priceOptions)
		{
			ClearGround();
			RestartSlotPricing(pricing);
			cachedExchangeLabels.Clear();
			nextExchangeScanUtc = DateTime.MinValue;
		}
		currentPricing = pricing;
		priceOptions = options;

		var layout = new GroundLayout(ui.Address, ui.LeftPanel.Address, ui.RightPanel.Address,
			Settings.ShowOverlay && Settings.AnchorToLootTags, Settings.ShowOverlay && !Settings.AnchorToLootTags,
			Settings.DiagnosticsMode);
		var visual = new GroundOptions(Settings.HighlightMinEx, Settings.HighlightColor, Settings.TextColor, Settings.RevealUnidentifiedUniques);
		if (layout != groundLayout || visual != groundOptions)
		{
			ClearGround();
			groundLayout = layout;
			groundOptions = visual;
			nextExchangeScanUtc = DateTime.MinValue;
		}
		if (Settings.ShowOverlay || Settings.DiagnosticsMode)
		{
			AdvanceGround(pricing, DateTime.UtcNow);
			if (layout.Tags) DrawTagChips();
			if (layout.World) DrawLabels();
			if (Settings.DiagnosticsMode) DrawDiagnosticsWindow();
		}
		if (Settings.ShowStashOverlay || Settings.ShowInventoryOverlay || Settings.ShowRitualOverlay || Settings.ShowSlotDebugInfo)
		{
			DrawItemSlotValues(pricing);
		}
		else
		{
			ClearSlotScans();
		}
		if (Settings.ShowCurrencyExchangeOverlay)
		{
			DrawCurrencyExchangeValues(pricing);
		}
	}

	private void AdvanceGround(LootValuePricingPass pricing, DateTime now)
	{
		if (groundWork == null)
		{
			if (now < nextTagScanUtc) return;
			nextTagScanUtc = now.AddMilliseconds(Settings.ShowOverlay ? Math.Max(16, Settings.RescanIntervalMs) : 500);
			groundWork = new();
			groundPricing = pricing;
			// WorldItem is a component, not necessarily an entity classified as Item.
			// Enumerate incrementally without taking ConcurrentDictionary.Values' full copy.
			groundEntities = Core.States.InGameStateObject.CurrentAreaInstance.AwakeEntities.GetEnumerator();
			groundTagNames.Clear();
			groundUniqueTagNames.Clear();
			groundOrdinaryTagNames.Clear();
			groundUniqueLookupTexts.Clear();
			tagVisited.Clear();
			pendingLabels.Clear();
			pendingSamples.Clear();
		}

		var report = groundWork;
		report.Frames++;
		int reads = WorldItemBudget;
		int entities = EntityBudget;
		while (groundEntities != null)
		{
			if (reads == 0 || entities-- == 0) return;
			if (!groundEntities.MoveNext())
			{
				groundEntities.Dispose();
				groundEntities = null;
				if (groundLayout.Tags && groundLayout.Root != 0 && groundTagNames.Count > 0)
				{
					tagScan ??= new(TraverseTag, PrepareTag, ValidateTag, PriceTag, static tag => tag.Address, 20000);
					tagScan.Restart(groundLayout.Root, groundLayout.Root);
				}
				else tagScan?.Clear();
				break;
			}

			var entity = groundEntities.Current.Value;
			report.Entities++;
			if (groundLayout.Diagnostics)
			{
				if (entity.Path?.Contains("WorldItem", StringComparison.Ordinal) == true) report.WorldPaths++;
				if (entity.Path?.StartsWith("Metadata/Items", StringComparison.Ordinal) == true) report.ItemPaths++;
			}
			if (!entity.TryGetComponent<WorldItem>(out var world) || world.ItemEntityAddress == 0) continue;
			report.WorldItems++;
			reads--;
			var item = ItemService.ReadFreshItem(world.ItemEntityAddress);
			if (item == null) continue;
			report.ValidItems++;
			if (groundLayout.Tags) AddGroundTagNames(groundPricing, item);
			if (groundLayout.World || groundLayout.Diagnostics) PriceGroundItem(report, entity, item);
		}

		if (tagScan is { IsComplete: false })
		{
			var budget = new PanelScanBudget(TagTraversalBudget, TagPricingBudget, TagPricingBudget, TagPricingBudget);
			tagScan.Advance(ref budget);
			if (!tagScan.IsComplete) return;
		}
		if (!groundPricing.IsCurrent())
		{
			ClearGround();
			return;
		}

		cachedTagChips = tagScan?.Snapshot ?? Array.Empty<TagChip>();
		(cachedLabels, pendingLabels) = (pendingLabels, cachedLabels);
		if (trackWorld.Count != 0)
		{
			liveWorld.Clear();
			foreach (var label in cachedLabels) liveWorld.Add(label.EntityId);
			foreach (var key in trackWorld.Keys) if (!liveWorld.Contains(key)) trackWorld.Remove(key);
		}
		if (trackTag.Count != 0)
		{
			liveTags.Clear();
			foreach (var chip in cachedTagChips) liveTags.Add(chip.ElementAddress);
			foreach (var key in trackTag.Keys) if (!liveTags.Contains(key)) trackTag.Remove(key);
		}

		report.DurationMs = Stopwatch.GetElapsedTime(report.Started).TotalMilliseconds;
		groundCompletedUtc = DateTime.UtcNow;
		groundReport = report;
		groundWork = null;
		if (groundLayout.Diagnostics) PublishDiagnostics(report);
	}

	private void PriceGroundItem(GroundReport report, Entity entity, Item item)
	{
		var rarity = item.TryGetComponent<Mods>(out var mods) ? mods.Rarity : Rarity.Normal;
		bool priced = TryPriceItem(groundPricing, item, report.Items, out var valueEx, out var label);
		if (priced)
		{
			if (valueEx < LootValuePricingPolicy.MinimumValueEx(rarity == Rarity.Unique, Settings.MinValueEx, Settings.UniqueMinValueEx))
				report.Items.BelowThreshold++;
			else if (groundLayout.World && entity.TryGetComponent<Render>(out var render))
			{
				bool highlight = valueEx >= Settings.HighlightMinEx;
				uint color = ImGui.ColorConvertFloat4ToU32(highlight ? Settings.HighlightColor : Settings.TextColor);
				pendingLabels.Add(new LootLabel(entity.Id, render, label, color, highlight));
			}
		}

		if (!groundLayout.Diagnostics || pendingSamples.Count >= 20) return;
		string name = item.TryGetComponent<Base>(out var data) ? data.BaseItemName : string.Empty;
		string art = item.TryGetComponent<RenderItem>(out var image) ? ExtractArtBasename(image.ResourcePath) : string.Empty;
		var result = priced ? $"{label} ({valueEx:0.##} ex)" : PluginText.T("diagnostics.no_price", "NO PRICE");
		pendingSamples.Add($"{rarity} {name} [art={art}] -> {result}");
	}

	private void DrawLabels()
	{
		if (cachedLabels.Count == 0)
		{
			return;
		}
		ImDrawListPtr backgroundDrawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		float fontSize = ImGui.GetFontSize();
		WorldData currentWorldInstance = Core.States.InGameStateObject.CurrentWorldInstance;
		foreach (LootLabel cachedLabel in cachedLabels)
		{
			Vector2 vector = currentWorldInstance.WorldToScreen(cachedLabel.Render.WorldPosition, cachedLabel.Render.TerrainHeight);
			if (!(vector == Vector2.Zero))
			{
				if (Settings.InterpolatePosition)
				{
					vector = Track(trackWorld, cachedLabel.EntityId, vector, Settings.InterpolationRate);
				}
				float labelSize = cachedLabel.Highlight ? Settings.HighlightFontSize : Settings.FontSize;
				float textWidth = ImGui.CalcTextSize(cachedLabel.Text).X * (labelSize / fontSize);
				Vector2 pos = new Vector2(vector.X - textWidth / 2f, vector.Y + Settings.OffsetY);
				DrawValueLabel(backgroundDrawList, font, labelSize, textWidth, pos, cachedLabel.Text, cachedLabel.Color, cachedLabel.Highlight);
			}
		}
	}

	private void DrawValueLabel(ImDrawListPtr fg, ImFontPtr font, float fontSize, float textWidth, Vector2 pos, string text, uint color, bool highlight)
	{
		fg.AddRectFilled(p_max: pos + new Vector2(textWidth + 3f, fontSize + 1f), p_min: pos - new Vector2(3f, 1f), col: 2952790016u, rounding: 3f);
		fg.AddText(font, fontSize, pos + new Vector2(1f, 1f), 3422552064u, text);
		fg.AddText(font, fontSize, pos, color, text);
		if (highlight && Settings.HighlightBold)
		{
			fg.AddText(font, fontSize, pos + new Vector2(1f, 0f), color, text);
		}
	}

	private static string FirstLine(nint address)
	{
		var text = UiElementBase.ReadLabelText(address);
		int newline = text.IndexOf('\n');
		return (newline < 0 ? text : text[..newline]).Trim();
	}

	private PanelTraversalStep<nint, TagQuery> TraverseTag(nint address)
	{
		if (address == 0 || address == groundLayout.Left || address == groundLayout.Right || !tagVisited.Add(address))
			return new(Array.Empty<nint>());
		groundWork!.UiVisited++;
		if (!ItemService.TryReadElement(address, out var element) ||
			address != groundLayout.Root && !UiElementBaseFuncs.IsVisibleChecker(element.Flags))
		{
			groundWork.NotVisible++;
			return new(Array.Empty<nint>());
		}
		var children = ItemService.ReadChildren(element);
		var label = FirstLine(address);
		if (label.Length < 3) return new(children);
		string name = label;
		int stack = 1;
		if (char.IsDigit(label[0]))
		{
			var match = Regex.Match(label, @"^(\d+)\s*x\s+(.+)$", RegexOptions.IgnoreCase);
			if (match.Success)
			{
				int.TryParse(match.Groups[1].Value, out stack);
				name = match.Groups[2].Value.Trim();
			}
		}
		if (name.Length < 3 || !groundTagNames.Contains(name))
		{
			groundWork.UnmatchedLabels++;
			return new(children);
		}
		return new(children, new TagQuery(address, label, name, Math.Max(1, stack)));
	}

	private PanelCandidateResult<TagQuery> PrepareTag(TagQuery tag)
	{
		if (groundUniqueLookupTexts.TryGetValue(tag.Name, out var text) && string.IsNullOrWhiteSpace(text))
		{
			groundWork!.Tags.AmbiguousName++;
			return PanelCandidateResult<TagQuery>.Rejected();
		}
		return PanelCandidateResult<TagQuery>.Accepted(tag);
	}

	private bool ValidateTag(TagQuery tag)
	{
		if (FirstLine(tag.Address) == tag.Label) return true;
		groundWork!.NotVisible++;
		return false;
	}

	private PanelCandidateResult<TagChip> PriceTag(TagQuery tag)
	{
		var lookup = groundUniqueLookupTexts.TryGetValue(tag.Name, out var text) ? text : tag.Label;
		var query = CreateQuery(tag.Name, Array.Empty<string>(), string.Empty, string.Empty, lookup);
		var decisions = groundWork!.Tags;
		if (!groundPricing.TryPrice(query, tag.Stack, Settings.DisplayCurrency, out var price, decisions))
			return PanelCandidateResult<TagChip>.Rejected();
		double ex = (double)price.ExaltedValue;
		bool unique = groundUniqueTagNames.Contains(tag.Name);
		if (ex < LootValuePricingPolicy.MinimumValueEx(unique, Settings.MinValueEx, Settings.UniqueMinValueEx))
		{
			decisions.BelowThreshold++;
			return PanelCandidateResult<TagChip>.Rejected();
		}
		bool highlight = ex >= Settings.HighlightMinEx;
		uint color = ImGui.ColorConvertFloat4ToU32(highlight ? Settings.HighlightColor : Settings.TextColor);
		return PanelCandidateResult<TagChip>.Accepted(new TagChip(tag.Address, tag.Label, price.Text, color, highlight));
	}

	private void DrawTagChips()
	{
		drawnTags = 0;
		if (cachedTagChips.Count == 0) return;
		var draw = ImGui.GetBackgroundDrawList();
		var font = ImGui.GetFont();
		float fontSize = ImGui.GetFontSize();
		foreach (var chip in cachedTagChips)
		{
			if (!PluginUiElementReflection.TryGetAbsoluteRect(chip.ElementAddress, out var position, out var size) ||
				position == Vector2.Zero || FirstLine(chip.ElementAddress) != chip.Label) continue;
			float labelSize = chip.Highlight ? Settings.HighlightFontSize : Settings.FontSize;
			var pos = new Vector2(position.X + size.X + 6f, position.Y + (size.Y - labelSize) / 2f);
			if (Settings.InterpolatePosition) pos = Track(trackTag, chip.ElementAddress, pos, Settings.InterpolationRate);
			float width = ImGui.CalcTextSize(chip.Text).X * (labelSize / fontSize);
			DrawValueLabel(draw, font, labelSize, width, pos, chip.Text, chip.Color, chip.Highlight);
			drawnTags++;
		}
	}

	private void AddGroundTagNames(LootValuePricingPass pricing, Item item)
	{
			string text = ((!item.TryGetComponent<Base>(out Base component2)) ? string.Empty : (component2.BaseItemName?.Trim() ?? string.Empty));
			bool flag = item.TryGetComponent<Mods>(out Mods component3) && component3.Rarity == Rarity.Unique;
			if (!string.IsNullOrWhiteSpace(text))
			{
				groundTagNames.Add(text);
				if (!flag)
				{
					groundOrdinaryTagNames.Add(text);
					if (groundUniqueLookupTexts.ContainsKey(text))
					{
						groundUniqueLookupTexts[text] = string.Empty;
					}
					groundUniqueTagNames.Remove(text);
				}
				else if (!groundOrdinaryTagNames.Contains(text))
				{
					groundUniqueTagNames.Add(text);
				}
			}
			if (!flag || !item.TryGetComponent<RenderItem>(out RenderItem component4))
			{
				if (string.IsNullOrWhiteSpace(text)) groundWork!.Tags.UnknownName++;
				return;
			}
			foreach (string item2 in ArtKeyVariants(ExtractArtBasename(component4.ResourcePath)))
			{
				if (!pricing.TryResolveDisplayName(item2, out string displayName) || pricing.IsGenericLookupName(displayName))
				{
					continue;
				}
				string text2 = displayName.Trim();
				groundTagNames.Add(text2);
				groundUniqueLookupTexts.TryGetValue(text2, out string value);
				string value2 = LootValuePricingPolicy.MergeGroundUniqueLookupText(value, text2, text);
				groundUniqueLookupTexts[text2] = value2;
				if (string.IsNullOrWhiteSpace(value2))
				{
					groundUniqueTagNames.Remove(text2);
				}
				else
				{
					groundUniqueTagNames.Add(text2);
				}
				if (!string.IsNullOrWhiteSpace(text))
				{
					groundUniqueLookupTexts.TryGetValue(text, out string value3);
					string value4 = (groundOrdinaryTagNames.Contains(text) ? string.Empty : LootValuePricingPolicy.MergeGroundUniqueLookupText(value3, text2, text));
					groundUniqueLookupTexts[text] = value4;
					if (string.IsNullOrWhiteSpace(value4))
					{
						groundUniqueTagNames.Remove(text);
					}
					else
					{
						groundUniqueTagNames.Add(text);
					}
				}
			}
	}

	private void DrawCurrencyExchangeValues(LootValuePricingPass pricing)
	{
		DateTime utcNow = DateTime.UtcNow;
		if (utcNow >= nextExchangeScanUtc)
		{
			nextExchangeScanUtc = utcNow.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 100, 2000));
			ScanCurrencyExchange(pricing);
		}
		if (cachedExchangeLabels.Count == 0)
		{
			return;
		}
		ImDrawListPtr backgroundDrawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		float fontSize = ImGui.GetFontSize();
		foreach (ExchangePriceLabel cachedExchangeLabel in cachedExchangeLabels)
		{
			float labelSize = cachedExchangeLabel.Highlight ? Settings.HighlightFontSize : Settings.FontSize;
			float textWidth = ImGui.CalcTextSize(cachedExchangeLabel.Text).X * (labelSize / fontSize);
			DrawValueLabel(backgroundDrawList, font, labelSize, textWidth, cachedExchangeLabel.Position, cachedExchangeLabel.Text, cachedExchangeLabel.Color, cachedExchangeLabel.Highlight);
		}
	}

	private void ScanCurrencyExchange(LootValuePricingPass pricing)
	{
		cachedExchangeLabels.Clear();
		exchangePrices = new();
		nint num = ResolveUiPath(Core.States.InGameStateObject.GameUi.Address, CurrencyExchangeRootPath);
		if (num == IntPtr.Zero || !TryGetVisibleChildren(num, out nint[] children) || children.Length <= 1)
		{
			return;
		}
		nint address = children[1];
		if (!TryGetVisibleChildren(address, out nint[] children2) || !PluginUiElementReflection.TryGetAbsoluteRect(num, out var position, out var size))
		{
			return;
		}
		Vector2 vector = position + size;
		nint[] array = children2;
		foreach (nint address2 in array)
		{
			if (!TryGetVisibleChildren(address2, out nint[] children3))
			{
				continue;
			}
			nint[] array2 = children3;
			foreach (nint address3 in array2)
			{
				if (!TryGetVisibleChildren(address3, out nint[] children4))
				{
					continue;
				}
				for (int k = 1; k < children4.Length; k++)
				{
					nint address4 = children4[k];
					if (!TryGetVisibleChildren(address4, out nint[] children5) || children5.Length <= 1)
					{
						continue;
					}
					nint element = children5[0];
					nint address5 = children5[1];
					if (!TryGetVisibleChildren(address5, out nint[] children6) || children6.Length == 0)
					{
						continue;
					}
					string text = UiElementBase.ReadLabelText(element).Split('\n')[0].Trim();
					string text2 = UiElementBase.ReadLabelText(children6[0]);
					if (text.Length >= 2 && TryParseOwnedAmount(text2, out var amount) && amount > 0 && TryPriceNamedStack(pricing, text, amount, out string text3, out uint color, out bool highlight) && PluginUiElementReflection.TryGetAbsoluteRect(address5, out var position2, out var size2))
					{
						Vector2 vector2 = position2 + size2 * 0.5f;
						if (!(vector2.X < position.X) && !(vector2.X > vector.X) && !(vector2.Y < position.Y) && !(vector2.Y > vector.Y))
						{
							float num2 = (highlight ? Settings.HighlightFontSize : Settings.FontSize);
							Vector2 position3 = new Vector2(position2.X + Settings.SlotOffsetX, position2.Y + size2.Y - num2 + Settings.SlotOffsetY);
							cachedExchangeLabels.Add(new ExchangePriceLabel(position3, text3, color, highlight));
						}
					}
				}
			}
		}
	}

	private static bool TryGetVisibleChildren(nint address, out nint[] children)
	{
		return TryGetChildren(address, requireVisible: true, out children);
	}

	private static bool TryGetChildren(nint address, bool requireVisible, out nint[] children)
	{
		children = Array.Empty<nint>();
		if (address == IntPtr.Zero || !ItemService.TryReadElement(address, out var element) ||
			(requireVisible && !UiElementBaseFuncs.IsVisibleChecker(element.Flags))) return false;
		children = ItemService.ReadChildren(element);
		return true;
	}

	private nint ResolveUiPath(nint root, IReadOnlyList<int> path)
	{
		nint num = root;
		foreach (int item in path)
		{
			if (!TryGetChildren(num, requireVisible: false, out nint[] children) || item < 0 || item >= children.Length)
			{
				return IntPtr.Zero;
			}
			num = children[item];
		}
		return num;
	}

	private static bool TryParseOwnedAmount(string text, out long amount)
	{
		amount = 0L;
		if (string.IsNullOrWhiteSpace(text))
		{
			return false;
		}
		string text2 = Regex.Replace(text, "[^0-9]", string.Empty);
		if (text2.Length > 0)
		{
			return long.TryParse(text2, NumberStyles.None, CultureInfo.InvariantCulture, out amount);
		}
		return false;
	}

	private bool TryPriceNamedStack(LootValuePricingPass pricing, string itemName, long amount, out string text, out uint color, out bool highlight)
	{
		text = string.Empty;
		color = 0u;
		highlight = false;
		PriceQuery query = CreateQuery(itemName, Array.Empty<string>(), string.Empty, string.Empty, itemName);
		if (!pricing.TryPrice(query, amount, Settings.DisplayCurrency, out var result, exchangePrices))
		{
			return false;
		}
		double num = (double)result.ExaltedValue;
		if (num < (double)Settings.MinValueEx)
		{
			exchangePrices.BelowThreshold++;
			return false;
		}
		text = result.Text;
		highlight = num >= (double)Settings.HighlightMinEx;
		color = ImGui.ColorConvertFloat4ToU32(highlight ? Settings.HighlightColor : Settings.TextColor);
		return true;
	}

	private void DrawItemSlotValues(LootValuePricingPass pricing)
	{
		ImportantUiElements gameUi = Core.States.InGameStateObject.GameUi;
		if (gameUi.Address != IntPtr.Zero)
		{
			scrollRectangleProbeBudget = new ScrollRectangleProbeBudget(ScrollRectangleProbeBudgetPerFrame);
			bool num = Settings.ShowStashOverlay || Settings.ShowSlotDebugInfo;
			bool flag = Settings.ShowInventoryOverlay || Settings.ShowSlotDebugInfo;
			bool flag2 = Settings.ShowRitualOverlay || Settings.ShowSlotDebugInfo;
			nint num2 = ((num && gameUi.LeftPanel.IsVisible) ? gameUi.LeftPanel.Address : IntPtr.Zero);
			nint num3 = ((flag && gameUi.RightPanel.IsVisible) ? gameUi.RightPanel.Address : IntPtr.Zero);
			nint num4 = (flag2 ? ResolveVisibleRitualRewardGrid(gameUi.Address) : IntPtr.Zero);
			if (num2 == 0 && num3 == 0 && num4 == 0)
			{
				ClearSlotScans();
				if (Settings.ShowSlotDebugInfo) DrawSlotDiagnosticsWindow();
				return;
			}
			if (num2 != cachedLeftPanelAddress || num3 != cachedRightPanelAddress || num4 != cachedRitualGridAddress)
			{
				cachedLeftPanelAddress = num2;
				cachedRightPanelAddress = num3;
				cachedRitualGridAddress = num4;
				nextSlotScanUtc = DateTime.MinValue;
				RestartSlotScans(gameUi, num2, num3, num4, pricing);
			}
			DateTime utcNow = DateTime.UtcNow;
			var scans = GetSlotScans();
			if (utcNow >= nextSlotScanUtc && nextSlotScanUtc != DateTime.MinValue)
				RestartSlotScans(gameUi, num2, num3, num4, pricing);
			lastSlotBudget = default;
			if (nextSlotScanUtc == DateTime.MinValue)
			{
				slotFrames++;
				var budget = new PanelScanBudget(SlotTraversalBudgetPerFrame, SlotRectangleBudgetPerFrame,
					SlotValidationBudgetPerFrame, SlotPricingBudgetPerFrame);
				slotScanScheduler.Advance(scans, ref budget);
				lastSlotBudget = new(SlotTraversalBudgetPerFrame - budget.Traversal, SlotRectangleBudgetPerFrame - budget.Rectangles,
					SlotValidationBudgetPerFrame - budget.Validations, SlotPricingBudgetPerFrame - budget.Pricing);
				if (!pricing.IsCurrent())
				{
					ClearSlotScans();
					return;
				}
			}
			cachedLeftSlots = scans[0].Snapshot;
			cachedRightSlots = scans[1].Snapshot;
			cachedRitualSlots = scans[2].Snapshot;
			if (nextSlotScanUtc == DateTime.MinValue && scans.All(scan => scan.IsComplete))
			{
				slotDurationMs = Stopwatch.GetElapsedTime(slotStarted).TotalMilliseconds;
				if (scans.All(scan => scan.LastRunSucceeded)) slotCompletedUtc = utcNow;
				leftSlotReport = leftSlotScanContext?.Report ?? new SlotScanReport(IntPtr.Zero);
				rightSlotReport = rightSlotScanContext?.Report ?? new SlotScanReport(IntPtr.Zero);
				ritualSlotReport = ritualSlotScanContext?.Report ?? new SlotScanReport(IntPtr.Zero);
				nextSlotScanUtc = utcNow.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 100, 2000));
			}
			ScrollFrameState scrollFrameState = GetScrollFrameState(cachedLeftSlots);
			ScrollFrameState scrollFrameState2 = GetScrollFrameState(cachedRightSlots);
			ScrollFrameState scrollFrameState3 = GetScrollFrameState(cachedRitualSlots);
			bool hidePrices = Settings.HideSlotPricesOnHover && (IsAnySlotHovered(cachedLeftSlots, scrollFrameState) || IsAnySlotHovered(cachedRightSlots, scrollFrameState2) || IsAnySlotHovered(cachedRitualSlots, scrollFrameState3));
			DrawItemSlots(cachedLeftSlots, Settings.ShowStashOverlay, hidePrices, scrollFrameState, leftSlotReport);
			DrawItemSlots(cachedRightSlots, Settings.ShowInventoryOverlay, hidePrices, scrollFrameState2, rightSlotReport);
			DrawItemSlots(cachedRitualSlots, Settings.ShowRitualOverlay, hidePrices, scrollFrameState3, ritualSlotReport);
			if (Settings.ShowSlotDebugInfo)
			{
				DrawSlotDiagnosticsWindow();
			}
		}
	}

	private IncrementalPanelScan<SlotTraversalNode, SlotElementCandidate, SlotCandidateWork, SlotInfo>[] GetSlotScans() =>
		slotScans ??= new[]
		{
			CreateSlotScanner(() => leftSlotScanContext),
			CreateSlotScanner(() => rightSlotScanContext),
			CreateSlotScanner(() => ritualSlotScanContext),
		};

	private void ClearSlotScans()
	{
		if (slotScans == null ||
			(nextSlotScanUtc == DateTime.MinValue &&
			 cachedLeftPanelAddress == IntPtr.Zero && cachedRightPanelAddress == IntPtr.Zero && cachedRitualGridAddress == IntPtr.Zero))
		{
			return;
		}

		foreach (var scan in slotScans)
		{
			scan.Clear();
		}
		cachedLeftSlots = Array.Empty<SlotInfo>();
		cachedRightSlots = Array.Empty<SlotInfo>();
		cachedRitualSlots = Array.Empty<SlotInfo>();
		cachedLeftPanelAddress = (cachedRightPanelAddress = (cachedRitualGridAddress = IntPtr.Zero));
		leftSlotScanContext = (rightSlotScanContext = (ritualSlotScanContext = null));
		leftSlotReport = new(0);
		rightSlotReport = new(0);
		ritualSlotReport = new(0);
		nextSlotScanUtc = slotCompletedUtc = DateTime.MinValue;
		slotDurationMs = slotFrames = 0;
		lastSlotBudget = default;
	}

	private void RestartSlotPricing(LootValuePricingPass pricing)
	{
		if (slotScans == null || leftSlotScanContext == null && rightSlotScanContext == null && ritualSlotScanContext == null)
			return;
		foreach (var scan in slotScans) scan.RestartPricing();
		leftSlotScanContext?.RestartPricing(pricing);
		rightSlotScanContext?.RestartPricing(pricing);
		ritualSlotScanContext?.RestartPricing(pricing);
		slotFrames = 0;
		slotStarted = Stopwatch.GetTimestamp();
		slotCompletedUtc = nextSlotScanUtc = DateTime.MinValue;
	}

	private void RestartSlotScans(ImportantUiElements gameUi, nint left, nint right, nint ritual, LootValuePricingPass pricing)
	{
		slotFrames = 0;
		slotStarted = Stopwatch.GetTimestamp();
		var scans = GetSlotScans();
		RestartSlotScan(scans[0], ref leftSlotScanContext, left, gameUi.LeftPanel.Position, gameUi.LeftPanel.Size, pricing);
		RestartSlotScan(scans[1], ref rightSlotScanContext, right, gameUi.RightPanel.Position, gameUi.RightPanel.Size, pricing);
		if (ritual != IntPtr.Zero && PluginUiElementReflection.TryGetAbsoluteRect(ritual, out var position, out var size))
		{
			RestartSlotScan(scans[2], ref ritualSlotScanContext, ritual, position, size, pricing);
		}
		else
		{
			RestartSlotScan(scans[2], ref ritualSlotScanContext, IntPtr.Zero, default(Vector2), default(Vector2), pricing);
		}
		nextSlotScanUtc = DateTime.MinValue;
	}

	private void RestartSlotScan(IncrementalPanelScan<SlotTraversalNode, SlotElementCandidate, SlotCandidateWork, SlotInfo> scan, ref SlotScanContext? context, nint address, Vector2 position, Vector2 size, LootValuePricingPass pricing)
	{
		if (address == IntPtr.Zero)
		{
			context = null;
			scan.Clear();
		}
		else
		{
			context = new SlotScanContext(address, position, size, pricing);
			scan.Restart(address, new SlotTraversalNode(address, IntPtr.Zero, default(ScrollBinding)));
		}
	}

	private IncrementalPanelScan<SlotTraversalNode, SlotElementCandidate, SlotCandidateWork, SlotInfo> CreateSlotScanner(Func<SlotScanContext?> context)
	{
		return new(node => TraverseSlotNode(context(), node), candidate => InspectSlotCandidate(context(), candidate),
			work => ValidateSlotCandidate(context(), work), work => PriceSlotCandidate(context(), work),
			static candidate => candidate.ItemAddress, MaxSlotTraversalElements);
	}

	private static bool TryReadRitualPanel(nint address, out nint grid)
	{
		grid = 0;
		if (!ItemService.TryReadElement(address, out var panel) ||
			!RitualRewardGridPathPolicy.MatchesFrame(panel.UnscaledSize.X, panel.UnscaledSize.Y)) return false;
		if (!UiElementBaseFuncs.IsVisibleChecker(panel.Flags)) return true;

		var children = ItemService.ReadChildren(panel);
		if (children.Length <= RitualRewardGridPathPolicy.GridIndex) return false;
		grid = children[RitualRewardGridPathPolicy.GridIndex];
		return true;
	}

	private nint ResolveVisibleRitualRewardGrid(nint gameUiAddress)
	{
		if (!TryGetChildren(gameUiAddress, requireVisible: false, out var panels)) return 0;
		return ritualGrid.Resolve(panels, cachedRitualGridAddress, TryReadRitualPanel, TryGetVisibleChildren, static slot =>
		{
			var item = ItemService.ReadSlotCandidate(slot);
			return item != 0 && PluginUiElementReflection.TryValidateItemAddress(item, out _, out _);
		});
	}

	private PanelTraversalStep<SlotTraversalNode, SlotElementCandidate> TraverseSlotNode(SlotScanContext? context, SlotTraversalNode node)
	{
		if (context == null || node.Address == IntPtr.Zero || !context.Visited.Add(node.Address))
		{
			return new PanelTraversalStep<SlotTraversalNode, SlotElementCandidate>(Array.Empty<SlotTraversalNode>());
		}
		context.Report.VisitedElements++;
		if (!ItemService.TryReadElement(node.Address, out var element) || !UiElementBaseFuncs.IsVisibleChecker(element.Flags))
		{
			context.Report.NotVisible++;
			return new(Array.Empty<SlotTraversalNode>());
		}
		nint[] array = ItemService.ReadChildren(element);
		bool isRitualGrid = context.Report.PanelAddress == cachedRitualGridAddress && cachedRitualGridAddress != IntPtr.Zero;
		nint scrollItemsAddress = IntPtr.Zero;
		ScrollBinding localScroll = default(ScrollBinding);
		ScrollProbeStatus scrollProbeStatus = isRitualGrid ? ScrollProbeStatus.NotApplicable :
			TryGetScrollContainer(array, out scrollItemsAddress, out localScroll);
		if (scrollProbeStatus == ScrollProbeStatus.Unavailable)
		{
			context.Visited.Remove(node.Address);
			context.Report.VisitedElements--;
			return PanelTraversalStep<SlotTraversalNode, SlotElementCandidate>.Deferred();
		}
		bool hasScroll = scrollProbeStatus == ScrollProbeStatus.Succeeded;
		if (hasScroll)
		{
			context.Report.ScrollContainers++;
			context.Report.ScrollOffsetY = localScroll.ScanOffsetY;
		}
		int count = Math.Min(array.Length, MaxSlotTraversalElements);
		var children = count == 0 ? Array.Empty<SlotTraversalNode>() : new SlotTraversalNode[count];
		for (int i = 0; i < count; i++)
			children[i] = new(array[i], node.Address, hasScroll && array[i] == scrollItemsAddress ? localScroll : node.Scroll);
		nint num = ItemService.ReadSlotCandidate(node.Address);
		if (num == IntPtr.Zero)
		{
			return new PanelTraversalStep<SlotTraversalNode, SlotElementCandidate>(children);
		}
		context.Report.NonZeroPointers++;
		if (context.UniquePointers.Add(num))
		{
			context.Report.UniquePointers++;
		}
		return new PanelTraversalStep<SlotTraversalNode, SlotElementCandidate>(children, new SlotElementCandidate(node.Address, node.ParentAddress, node.Scroll, num));
	}

	private PanelCandidateResult<SlotCandidateWork> InspectSlotCandidate(SlotScanContext? context, SlotElementCandidate candidate)
	{
		if (context == null || !TryGetSlotRect(candidate, out var position, out var size))
		{
			if (context != null) context.Report.NotVisible++;
			return PanelCandidateResult<SlotCandidateWork>.Rejected();
		}
		Vector2 vector = position + size * 0.5f;
		Vector2 vector2 = context.PanelPosition + context.PanelSize;
		if (vector.X < context.PanelPosition.X || vector.X > vector2.X || (!candidate.Scroll.IsActive && (vector.Y < context.PanelPosition.Y || vector.Y > vector2.Y)))
		{
			context.Report.NotVisible++;
			return PanelCandidateResult<SlotCandidateWork>.Rejected();
		}
		return PanelCandidateResult<SlotCandidateWork>.Accepted(new SlotCandidateWork(candidate, position, size));
	}

	private bool ValidateSlotCandidate(SlotScanContext? context, SlotCandidateWork work)
	{
		if (context == null)
		{
			return false;
		}
		if (ItemService.ReadSlotCandidate(work.Candidate.ElementAddress) != work.Candidate.ItemAddress)
		{
			context.Report.AddRejected(work.Candidate.ElementAddress, work.Candidate.ItemAddress, "slot changed during scan");
			return false;
		}
		if (!ItemService.TryReadSlotItem(work.Candidate.ItemAddress, out var item, out var failureReason))
		{
			context.Report.AddRejected(work.Candidate.ElementAddress, work.Candidate.ItemAddress, failureReason);
			return false;
		}
		work.Item = item;
		context.Report.ValidItems++;
		return true;
	}

	private PanelCandidateResult<SlotInfo> PriceSlotCandidate(SlotScanContext? context, SlotCandidateWork work)
	{
		if (context == null || work.Item == null || !TryPriceItem(context.Pricing, work.Item, context.Report.Prices, out double valueEx, out string label, includeUniqueName: false))
		{
			return PanelCandidateResult<SlotInfo>.Rejected();
		}
		bool isUnique = work.Item.TryGetComponent<Mods>(out Mods component) && component.Rarity == Rarity.Unique;
		if (valueEx < (double)LootValuePricingPolicy.MinimumValueEx(isUnique, Settings.MinValueEx, Settings.UniqueMinValueEx))
		{
			context.Report.Prices.BelowThreshold++;
			return PanelCandidateResult<SlotInfo>.Rejected();
		}
		return PanelCandidateResult<SlotInfo>.Accepted(new SlotInfo(work.Candidate.ItemAddress, work.Position, work.Size, label, work.Candidate.Scroll));
	}

	private ScrollProbeStatus TryGetScrollContainer(nint[] children, out nint itemsAddress, out ScrollBinding scroll)
	{
		itemsAddress = IntPtr.Zero;
		scroll = default(ScrollBinding);
		if (children.Length <= 2 || children[1] == IntPtr.Zero || children[2] == IntPtr.Zero)
		{
			return ScrollProbeStatus.NotApplicable;
		}
		nint num = children[1];
		nint num2 = children[2];
		if (!TryGetVisibleChildren(num2, out var array) || array.Length == 0 || array[0] == IntPtr.Zero)
		{
			return ScrollProbeStatus.NotApplicable;
		}
		nint num3 = array[0];
		if (scrollRectangleProbeBudget.TryReserve(3) == ScrollProbeStatus.Unavailable)
		{
			return ScrollProbeStatus.Unavailable;
		}
        var status = ScrollContainerGeometry.Probe(ReadScrollRectangle, num, num2, num3, out var geometry);
        if (status != ScrollProbeStatus.Succeeded) return status;
        itemsAddress = num;
        scroll = new ScrollBinding(num2, num3, geometry.ContentHeight, geometry.OffsetY, geometry.ClipTop, geometry.ClipBottom);
        return ScrollProbeStatus.Succeeded;
    }

    private static ScrollRect? ReadScrollRectangle(nint address) =>
        PluginUiElementReflection.TryGetAbsoluteRect(address, out var position, out var size)
            ? new ScrollRect(position, size) : null;

	private static bool TryGetSlotRect(SlotElementCandidate candidate, out Vector2 position, out Vector2 size)
	{
		if (!PluginUiElementReflection.TryGetAbsoluteRect(candidate.ElementAddress, out position, out size))
		{
			return false;
		}
		if (candidate.ParentAddress != IntPtr.Zero && PluginUiElementReflection.TryGetAbsoluteRect(candidate.ParentAddress, out var position2, out var size2) && size2.X >= 20f && size2.Y >= 20f && ((size2.X <= 160f && size2.Y <= 256f) || (size2.X <= 256f && size2.Y <= 160f)))
		{
			position = position2;
			size = size2;
		}
		position.Y -= candidate.Scroll.ScanOffsetY;
		return true;
	}

	private static bool IsAnySlotHovered(IReadOnlyList<SlotInfo> slots, ScrollFrameState scroll)
	{
		Vector2 mousePos = ImGui.GetIO().MousePos;
		foreach (SlotInfo slot in slots)
		{
			if (ScrollProbePolicy.CanUseLivePosition(slot.Scroll.IsActive, scroll.Status))
			{
				Vector2 liveSlotPosition = GetLiveSlotPosition(slot, scroll);
				float num = liveSlotPosition.Y + slot.Size.Y * 0.5f;
				if (!(num < scroll.ClipTop) && !(num > scroll.ClipBottom) && mousePos.X >= liveSlotPosition.X && mousePos.X <= liveSlotPosition.X + slot.Size.X && mousePos.Y >= liveSlotPosition.Y && mousePos.Y <= liveSlotPosition.Y + slot.Size.Y)
				{
					return true;
				}
			}
		}
		return false;
	}

	private ScrollFrameState GetScrollFrameState(IReadOnlyList<SlotInfo> slots)
	{
		foreach (SlotInfo slot in slots)
		{
			ScrollBinding scroll = slot.Scroll;
			if (scroll.IsActive)
			{
				if (scrollRectangleProbeBudget.TryReserve(2) == ScrollProbeStatus.Unavailable)
				{
					return ScrollFrameState.Unavailable(scroll.HolderAddress);
				}
				if (!PluginUiElementReflection.TryGetAbsoluteRect(scroll.HolderAddress, out var position, out var size) || !PluginUiElementReflection.TryGetAbsoluteRect(scroll.ThumbAddress, out var position2, out var size2))
				{
					return ScrollFrameState.Unavailable(scroll.HolderAddress);
				}
				float num = size.Y - size2.Y;
				float num2 = scroll.ContentHeight - size.Y;
				if (num <= 0f || num2 <= 0f)
				{
					return new ScrollFrameState(scroll.HolderAddress, 0f, position.Y, position.Y + size.Y);
				}
				float num3 = Math.Clamp((position2.Y - position.Y) / num, 0f, 1f) * num2;
				return new ScrollFrameState(scroll.HolderAddress, num3 - scroll.ScanOffsetY, position.Y, position.Y + size.Y);
			}
		}
		return ScrollFrameState.None;
	}

	private static Vector2 GetLiveSlotPosition(SlotInfo slot, ScrollFrameState scroll)
	{
		if (!slot.Scroll.IsActive || slot.Scroll.HolderAddress != scroll.HolderAddress)
		{
			return slot.Position;
		}
		return slot.Position - new Vector2(0f, scroll.OffsetDeltaY);
	}

	private void DrawSlotDiagnosticsWindow()
	{
		ImGui.SetNextWindowSize(new Vector2(720f, 420f), ImGuiCond.FirstUseEver);
		if (ImGui.Begin(base.PluginText.Title("diagnostics.slots.window_title", "LootValue Slot Diagnostics", "LootValueSlotDiagnostics"), ref Settings.ShowSlotDebugInfo))
		{
			DrawSlotScanReport(base.PluginText.T("diagnostics.slots.left_panel", "Left panel (stash)"), leftSlotReport);
			ImGui.Separator();
			DrawSlotScanReport(base.PluginText.T("diagnostics.slots.right_panel", "Right panel (inventory)"), rightSlotReport);
			ImGui.Separator();
			DrawSlotScanReport(base.PluginText.T("diagnostics.slots.ritual_rewards", "Ritual rewards"), ritualSlotReport);
		}
		ImGui.End();
	}

	private void DrawSlotScanReport(string label, SlotScanReport report)
	{
		ImGui.TextUnformatted($"{label}: 0x{((IntPtr)report.PanelAddress).ToInt64():X}");
		ImGui.TextUnformatted(base.PluginText.F("diagnostics.slots.summary", "UI elements={0}  non-zero +0x{1:X}={2}  unique pointers={3}  valid items={4}  priced={5}  visible={6}  scroll views={7}  scroll Y={8:0.0}", report.VisitedElements, UiElementItemAddressOffset, report.NonZeroPointers, report.UniquePointers, report.ValidItems, report.Prices.Priced, report.VisibleSlots, report.ScrollContainers, report.ScrollOffsetY));
		ImGui.TextUnformatted(base.PluginText.F("diagnostics.slots.rejected", "Rejected candidates={0} (showing up to {1})", report.RejectedCandidates, 8));
		foreach (string rejectedSample in report.RejectedSamples)
		{
			ImGui.TextUnformatted(rejectedSample);
		}
	}

	private void DrawItemSlots(IReadOnlyList<SlotInfo> slots, bool drawPrices, bool hidePrices, ScrollFrameState scroll, SlotScanReport report)
	{
		report.VisibleSlots = 0;
		report.ScrollStatus = scroll.Status;
		if (slots.Count == 0 || (!Settings.ShowSlotDebugInfo && (!drawPrices || hidePrices)))
		{
			return;
		}

		ImDrawListPtr backgroundDrawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		float num = ImGui.GetFontSize() * Settings.SlotFontScale;
		uint col = ImGui.ColorConvertFloat4ToU32(Settings.TextColor);
		foreach (SlotInfo slot in slots)
		{
			if (!ScrollProbePolicy.CanUseLivePosition(slot.Scroll.IsActive, scroll.Status))
			{
				continue;
			}
			Vector2 liveSlotPosition = GetLiveSlotPosition(slot, scroll);
			float num2 = liveSlotPosition.Y + slot.Size.Y * 0.5f;
			if (!(num2 < scroll.ClipTop) && !(num2 > scroll.ClipBottom))
			{
				if (Settings.ShowSlotDebugInfo)
				{
					backgroundDrawList.AddRect(liveSlotPosition, liveSlotPosition + slot.Size, 4294902015u, 0f, ImDrawFlags.None, 2f);
					backgroundDrawList.AddText(font, num, liveSlotPosition, uint.MaxValue, $"E: {((IntPtr)slot.ItemAddress).ToInt64():X}");
				}
				if (drawPrices && !hidePrices)
				{
					report.VisibleSlots++;
					float num3 = ImGui.CalcTextSize(slot.ValueText).X * Settings.SlotFontScale;
					Vector2 vector = new Vector2(liveSlotPosition.X + Settings.SlotOffsetX, liveSlotPosition.Y + slot.Size.Y - num + Settings.SlotOffsetY);
					backgroundDrawList.AddRectFilled(vector - new Vector2(3f, 1f), vector + new Vector2(num3 + 3f, num + 1f), 2952790016u, 3f);
					backgroundDrawList.AddText(font, num, vector + new Vector2(1f, 1f), 3422552064u, slot.ValueText);
					backgroundDrawList.AddText(font, num, vector, col, slot.ValueText);
				}
			}
		}
	}

	private static Vector2 Track<TKey>(Dictionary<TKey, Tracked> dict, TKey key, Vector2 measure, int rate) where TKey : notnull
	{
		float num = Math.Clamp((float)rate / 1000f, 0.01f, 1f);
		float num2 = num * num / (2f - num);
		if (dict.TryGetValue(key, out var value))
		{
			Vector2 vector = value.Pos + value.Vel;
			Vector2 vector2 = measure - vector;
			if (vector2.LengthSquared() <= 22500f)
			{
				Vector2 vector3 = vector + vector2 * num;
				Vector2 vel = value.Vel + vector2 * num2;
				dict[key] = new Tracked(vector3, vel);
				return vector3;
			}
		}
		dict[key] = new Tracked(measure, Vector2.Zero);
		return measure;
	}

	private void PublishDiagnostics(GroundReport report)
	{
		diagSamples.Clear();
		diagSamples.AddRange(pendingSamples);
		var provider = groundPricing.TryGetStatus(out var status) ?
			$"provider={status.ProviderName}  source={status.Source}  items={status.ItemCount}  fetching={status.IsFetching}" : "provider unavailable";
		diagSummary = PluginText.F("diagnostics.summary.ingame", "InGame={0}  PanelOpen={1}", true, Core.States.InGameStateObject.GameUi.IsAnyLargePanelOpen)
			+ "\n" + PluginText.F("diagnostics.summary.awake_entities", "AwakeEntities={0}", report.Entities)
			+ "\n" + PluginText.F("diagnostics.summary.paths", "path contains 'WorldItem'={0}    path starts 'Metadata/Items'={1}", report.WorldPaths, report.ItemPaths)
			+ "\n" + PluginText.F("diagnostics.summary.components", "WorldItem component (inner!=0)={0}    inner item read OK={1}", report.WorldItems, report.ValidItems)
			+ "\n" + PluginText.F("diagnostics.summary.pricing", "priced={0}    belowFloor(<{1}ex ordinary / <{2}ex Unique)={3}    would draw={4}",
				report.Items.Priced, Settings.MinValueEx, Settings.UniqueMinValueEx, report.Items.BelowThreshold, report.Items.Priced - report.Items.BelowThreshold)
			+ "\n" + provider;
	}

	private void DrawDiagnosticsWindow()
	{
		ImGui.SetNextWindowSize(new Vector2(580f, 440f), ImGuiCond.FirstUseEver);
		if (ImGui.Begin(base.PluginText.Title("diagnostics.window_title", "LootValue Diagnostics", "LootValueDiagnostics"), ref Settings.DiagnosticsMode))
		{
			ImGui.TextUnformatted(diagSummary);
			ImGui.Separator();
			ImGui.TextUnformatted(base.PluginText.F("diagnostics.samples", "Samples ({0}):", diagSamples.Count));
			foreach (string diagSample in diagSamples)
			{
				ImGui.TextUnformatted(diagSample);
			}
		}
		ImGui.End();
	}

	private bool TryPriceItem(LootValuePricingPass pricing, Item item, PriceDecisions decisions, out double valueEx, out string label, bool includeUniqueName = true)
	{
		valueEx = 0.0;
		label = string.Empty;
		Rarity rarity = Rarity.Normal;
		if (item.TryGetComponent<Mods>(out Mods component))
		{
			rarity = component.Rarity;
		}
		string text = ((!item.TryGetComponent<Base>(out Base component2)) ? string.Empty : (component2.BaseItemName?.Trim() ?? string.Empty));
		string text2 = (item.TryGetComponent<RenderItem>(out RenderItem component3) ? ExtractArtBasename(component3.ResourcePath) : string.Empty);
		string text3 = item.Path ?? string.Empty;
		string internalPathBasename = (text3.Contains('/') ? text3.Substring(text3.LastIndexOf('/') + 1) : text3);
		string text4 = text;
		if (rarity == Rarity.Unique && !string.IsNullOrEmpty(text2))
		{
			foreach (string item2 in ArtKeyVariants(text2))
			{
				if (pricing.TryResolveDisplayName(item2, out string displayName) && !pricing.IsGenericLookupName(displayName))
				{
					text4 = displayName;
					break;
				}
				if (pricing.HasPriceDataForName(item2))
				{
					text4 = item2;
					break;
				}
			}
		}
		if (string.IsNullOrWhiteSpace(text4))
		{
			decisions.UnknownName++;
			return false;
		}
		List<string> modLines = ItemModHelper.GetModLines(item);
		int num = ((!item.TryGetComponent<Stack>(out Stack component4) || component4.Count <= 1) ? 1 : component4.Count);
		string scoutText = LootValuePricingPolicy.BuildProviderLookupText(text4, text, rarity == Rarity.Unique);
		PriceQuery query = CreateQuery(text4, modLines, internalPathBasename, text3, scoutText);
		if (!pricing.TryPrice(query, num, Settings.DisplayCurrency, out var result, decisions))
		{
			return false;
		}
		valueEx = (double)result.ExaltedValue;
		string text5 = result.Text;
		string text6 = ((includeUniqueName && rarity == Rarity.Unique && Settings.RevealUnidentifiedUniques) ? (text4 + " — ") : string.Empty);
		label = text6 + text5;
		return true;
	}

	private static PriceQuery CreateQuery(string itemName, IReadOnlyList<string> explicitMods, string internalPathBasename, string fullItemPath, string scoutText)
	{
		return new PriceQuery(itemName, explicitMods, internalPathBasename, fullItemPath, scoutText);
	}

	private static string ExtractArtBasename(string? artPath)
	{
		if (string.IsNullOrWhiteSpace(artPath))
		{
			return string.Empty;
		}
		int num = artPath.LastIndexOfAny(new char[2] { '/', '\\' });
		string text = ((num >= 0 && num < artPath.Length - 1) ? artPath.Substring(num + 1) : artPath);
		int num2 = text.LastIndexOf('.');
		if (num2 <= 0)
		{
			return text;
		}
		return text.Substring(0, num2);
	}

	private static IEnumerable<string> ArtKeyVariants(string artBasename)
	{
		if (!string.IsNullOrWhiteSpace(artBasename))
		{
			yield return artBasename;
			if (artBasename.StartsWith("The", StringComparison.OrdinalIgnoreCase) && artBasename.Length > 3)
			{
				yield return artBasename.Substring(3);
			}
			else
			{
				yield return "The" + artBasename;
			}
		}
	}
}
