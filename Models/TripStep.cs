using System.Collections.Generic;
using JoshWellControl.Services;

namespace JoshWellControl.Models;

public sealed class TripStep
{
	public double OldBitMD_m { get; init; }
	public double BitMD_m { get; init; }
	public double BitTVD_m { get; init; }
	public double ESDatBit_kgpm3 { get; init; }
	public double ESDatShoe_kgpm3 { get; init; }
	public double ShoeTVD_m { get; init; }
	public double SABP_kPa { get; init; }
	public double SABP_kPa_Raw { get; init; }
	public double StepLength_m { get; init; }
	
	public double SwabDropToBit_kPa { get; init; }
	public double SABP_Dynamic_kPa { get; init; }
	
	public double SlugTopMD_m { get; init; }
	public double SlugBottomMD_m { get; init; }
	public double BackfillRemaining_m3 { get; init; }
	
	public double BottomTVD_m { get; init; }
	public double ESDatBottom_kgpm3 { get; set; }
	public double ESDatTD_kgpm3 { get; set; }      // <-- NEW
	public double BaseMud_kgpm3 { get; init; }
	public double NeedBeforeFill_m3 { get; init; }
	public double UsedKill_m3 { get; init; }
	public double UsedBase_m3 { get; init; }
	public bool BasePhase { get; init; }
	public bool BasePhaseBeforeSwitch { get; init; }
	public bool BasePhaseAfterResume { get; init; }
	public double SwitchMD_m { get; init; }
	public double? SwitchBackMD_m { get; init; }
	
	// NEW: rich details for the row
	public IReadOnlyList<DebugKV> Details { get; init; } = [];
	public IReadOnlyList<LayerRow> Layers { get; init; } = [];
	public List<LayerRow> LayersPocket { get; init; }
	public List<LayerRow> LayersAnnulus { get; init; }
	public List<LayerRow> LayersString { get; init; }
	public NumericalTripModelService.LayerTotals TotalsPocket { get; set; }
	public NumericalTripModelService.LayerTotals TotalsAnnulus { get; set; }
	public NumericalTripModelService.LayerTotals TotalsString { get; set; }
	
}
