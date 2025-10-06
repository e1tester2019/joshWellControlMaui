using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class TripSettings : ObservableObject
{
	[ObservableProperty] private double startMD_m;
	[ObservableProperty] private double endMD_m;
	[ObservableProperty] private double step_m;
	[ObservableProperty] private double baseMudDensity_kgpm3;
	[ObservableProperty] private double desiredOverKillDensity_kgpm3;
	[ObservableProperty] private double initialSABP_kPa;
	[ObservableProperty] private double crackFloatsPressure_kPa;
	[ObservableProperty] private double porePressurePlusOverKill_kgpm3;
	[ObservableProperty] private bool holdSABPConstant = true;
	[ObservableProperty] private bool usePredictedPillDrop = true;
	[ObservableProperty] private double userPitGainFromSlug = 0.0;
}