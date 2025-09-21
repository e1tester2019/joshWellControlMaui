using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class DrillStringSection : ObservableObject
{
	[ObservableProperty] private Tubular tubular = new();
	[ObservableProperty] private double fromMD_m;
	[ObservableProperty] private double toMD_m;

	public double Length_m => ToMD_m - FromMD_m;

	public DrillStringSection()
	{
		// Recompute Length_m when Tubular or MDs change
		PropertyChanged += (_, e) =>
		{
			if (e.PropertyName is nameof(FromMD_m) or nameof(ToMD_m))
				OnPropertyChanged(nameof(Length_m));
		};

		// Also listen for Tubular length changes
		Tubular.PropertyChanged += (_, e) =>
		{
			if (e.PropertyName == nameof(Tubular.Length_m))
				OnPropertyChanged(nameof(Length_m));
		};
	}
}