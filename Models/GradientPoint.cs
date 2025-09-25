using CommunityToolkit.Mvvm.ComponentModel;

namespace JoshWellControl.Models;

public sealed partial class GradientPoint : ObservableObject
{
	[ObservableProperty] private double tVD_m;

	[ObservableProperty] private double gradient_kgpm3perm;

}