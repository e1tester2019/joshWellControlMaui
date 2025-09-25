using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class BackfillPlan :ObservableObject
{
	[ObservableProperty] private double fixedVolume_m3;
	[ObservableProperty] private double backfillDensity_kgpm3; // for the fixed-volume phase
	[ObservableProperty] private bool switchToBaseAfterFixed = true;
}