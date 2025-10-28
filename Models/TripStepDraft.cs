using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public partial class TripStepDraft : ObservableObject
{
	// ─── Editable inputs ─────────────────────────────────────
	[ObservableProperty] private int index;
	[ObservableProperty] private double pull_m = 100;
	[ObservableProperty] private double holdSABP_kPa;
	[ObservableProperty] private double? topFill_m3;
	[ObservableProperty] private double? topFillRho_kgpm3;

	// ─── Smart suggestions (engine-calculated defaults) ──────
	[ObservableProperty] private double suggest_TopFill_m3;
	[ObservableProperty] private double suggest_TopFillRho_kgpm3;
	[ObservableProperty] private double suggest_Pull_m;
	[ObservableProperty] private double suggest_SABP_kPa;

	// ─── Preview (forecasted, non-destructive) ───────────────
	[ObservableProperty] private bool   prev_FloatClosed;
	[ObservableProperty] private string prev_FloatIntent = "-";
	[ObservableProperty] private double prev_ExpectedPitGain_m3;
	[ObservableProperty] private double prev_ESD_TD_kgpm3;
	[ObservableProperty] private double prev_DPBit_kPa;
	[ObservableProperty] private double prev_SABP_kPa;
	[ObservableProperty] private double prev_BitMD_m;
	[ObservableProperty] private bool   isPreviewed;

	// ─── Commit (after locking / applied to engine) ───────────
	[ObservableProperty] private bool isLocked;
	[ObservableProperty] private double? commit_PitGain_m3;
	[ObservableProperty] private double? commit_Tanks_m3;
}