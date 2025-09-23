using System.Collections.Generic;

namespace JoshWellControl.Models;

public sealed class TripStep
{
	public double BitMD_m { get; init; }
	public double BitTVD_m { get; init; }
	public double ESDatBit_kgpm3 { get; init; }
	public double ESDatShoe_kgpm3 { get; init; }
	public double SABP_kPa { get; init; }
	public double SlugTopMD_m { get; init; }
	public double SlugBottomMD_m { get; init; }
	public double BackfillRemaining_m3 { get; init; }
	
	public double BottomTVD_m { get; set; }
	public double ESDatBottom_kgpm3 { get; set; }
	public double ESDatTD_kgpm3 { get; set; }      // <-- NEW
	
	// NEW: rich details for the row
	public IReadOnlyList<DebugKV> Details { get; init; } = [];
	public IReadOnlyList<LayerRow> Layers { get; init; } = [];

}