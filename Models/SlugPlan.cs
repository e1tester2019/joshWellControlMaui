using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class SlugPlan : ObservableObject
{
	[ObservableProperty] private double density_kgpm3;
	[ObservableProperty] private double totalVolume_m3;
	[ObservableProperty] private double placeAtMD_m;
	[ObservableProperty] private double placeAtTVD_m;
	[ObservableProperty] private double killWellPressure_kPa;
	[ObservableProperty] private double killAnnularPressure_kPa;
	[ObservableProperty] private double killPipePressure_kPa;
	[ObservableProperty] private double mudWeightDiff_kgpm3;
	[ObservableProperty] private double pipeKillMudWeightDiff_kgpm3;
	[ObservableProperty] private double desiredSlugDelta_kgpm3 = 250;

}