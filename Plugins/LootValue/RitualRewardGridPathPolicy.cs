using System;

namespace LootValue;

internal sealed class RitualRewardGridPathPolicy
{
	internal const int GridIndex = 13;
	private const int PanelsPerFrame = 4;
	private int panelIndex = 79;

	internal delegate bool ReadPanel(nint address, out nint grid);
	internal delegate bool VisibleChildren(nint address, out nint[] children);

	// The Favour window moves among the UI roots. Its unscaled frame is the same
	// across resolutions, even when a different panel occupies its previous index.
	internal static bool MatchesFrame(float width, float height) =>
		MathF.Abs(width - 1385f) < 1f && MathF.Abs(height - 1272f) < 1f;

	internal nint Resolve(nint[] panels, nint previousGrid, ReadPanel readPanel, VisibleChildren readVisible, Func<nint, bool> hasItem)
	{
		// Resume discovery next frame on a miss. Keep probing the matched frame
		// while closed so reopening doesn't require a new search.
		for (int i = 0; i < Math.Min(panels.Length, PanelsPerFrame); i++)
		{
			if (panelIndex >= panels.Length) panelIndex = 0;
			var panel = panels[panelIndex];
			if (panel == 0 || !readPanel(panel, out var grid))
			{
				panelIndex++;
				continue;
			}
			if (grid == 0 || !readVisible(grid, out var slots) || slots.Length is < 1 or > 32) return 0;
			if (grid == previousGrid) return grid;
			foreach (var slot in slots)
				if (slot != 0 && hasItem(slot)) return grid;
			return 0;
		}
		return 0;
	}
}
