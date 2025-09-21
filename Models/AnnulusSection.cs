using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class AnnulusSection : ObservableObject
{
	[ObservableProperty] private string name;
	[ObservableProperty] private double fromMD_m;
	[ObservableProperty] private double toMD_m;
	[ObservableProperty] private double holeOrCasingOD_mm;
	[ObservableProperty] private double length_m;
	public AnnulusSection()
	{
		PropertyChanged += (_, e) =>
		{
			if (e.PropertyName is nameof(FromMD_m) or nameof(ToMD_m))
				OnPropertyChanged(nameof(Length_m));
		};
	}
}