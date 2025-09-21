using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed class SlugPlan : ObservableObject
{
	public double Density_kgpm3 { get; set; }
	public double TotalVolume_m3 { get; set; }
	public double PlaceAtMD_m { get; set; } // where you “load” the slug in string
	public double PlaceAtTVD_m { get; set; }
	public double KillWellPressure_kPa { get; set; }
	public double KillAnnularPressure_kPa { get; set; }
	public double KillPipePressure_kPa { get; set; }
	public double MudWeightDiff_kgpm3 { get; set; }
	public double PipeKillMudWeightDiff_kgpm3 { get; set; }
}